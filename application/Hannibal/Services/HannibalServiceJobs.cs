using Hannibal.Models;
using Hannibal.Services.Scheduling;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hannibal.Services;

public partial class HannibalService
{
    public async Task<Job> GetJobAsync(int jobId, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Information requested about job {jobId}", jobId);

        await _obtainUser();

        var job = await _jobsOf(_currentUser!.Id).FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (null == job)
        {
            throw new KeyNotFoundException($"No job found with id {jobId}.");
        }

        return job;
    }


    public async Task<IEnumerable<Job>> GetJobsAsync(
        ResultPage resultPage, JobFilter filter, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Job list requested");

        await _obtainUser();

        var list = await _jobsOf(_currentUser!.Id)
            .OrderByDescending(j => j.Id)
            .ToListAsync(cancellationToken);
        return list;
    }



    public async Task DeleteJobsAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Delete jobs requested.");
        await _obtainUser();

        var jobsToDelete = await _jobsOf(_currentUser!.Id)
            .Include(j => j.FromRule)
            .ToListAsync(cancellationToken);

        // Collect affected rule IDs before deletion
        var affectedRuleIds = jobsToDelete
            .Where(j => j.FromRule != null)
            .Select(j => j.FromRule!.Id)
            .Distinct()
            .ToList();

        _context.Jobs.RemoveRange(jobsToDelete);
        await _context.SaveChangesAsync(cancellationToken);

        // Notify scheduler about deleted jobs so it can reschedule affected rules
        if (affectedRuleIds.Count > 0)
        {
            await _schedulerEventPublisher.PublishEventAsync(new JobsDeletedEvent
            {
                AffectedRuleIds = affectedRuleIds
            });
        }
    }


    public async Task UpdateJobsOperationAsync(Rule.RuleOperation operation, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Update all jobs operation to {operation} requested.", operation);
        await _obtainUser();

        var jobsToUpdate = await _jobsOf(_currentUser!.Id)
            .ToListAsync(cancellationToken);

        foreach (var job in jobsToUpdate)
        {
            job.Operation = operation;
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated {count} jobs to operation {operation}.", jobsToUpdate.Count, operation);
    }

    
    internal static string EndpointKey(Endpoint endpoint) => EndpointKey(endpoint.StorageId, endpoint.Path);

    internal static string EndpointKey(int storageId, string path)
    {
        // Normalize: trim, ensure trailing slash for consistent prefix matching
        var normalized = path.Trim().TrimEnd('/') + "/";
        return $"{storageId}:{normalized}";
    }

    private string _endpointKey(Endpoint endpoint) => EndpointKey(endpoint);

    /// <summary>
    /// Check if two normalized endpoint keys overlap (one is a prefix of the other, or equal).
    /// Both keys must already have trailing slashes from EndpointKey().
    /// </summary>
    internal static bool PathsOverlap(string keyA, string keyB)
    {
        return keyA.StartsWith(keyB) || keyB.StartsWith(keyA);
    }
    

    /**
     * Acquire the next job to do.
     * We remember
     * - the owner of this job
     * - that the source endpoint of choice is reading
     * - that the target endpoint of choice is writing
     *
     * We take care that
     * - nobody is reading from the target endpoint or their parent
     * - nobody is writing the source endpoint or any endpoints within.
     */
    public async Task<Job> AcquireNextJobAsync(AcquireParams acquireParams, CancellationToken cancellationToken)
    {
        await _obtainUser();
        
        _logger.LogInformation("new job requested by for client with capas {capabilities}", acquireParams.Capabilities);

        var listPossibleJobs = await _jobsOf(_currentUser!.Id)
            .Where(j => j.State == Job.JobState.Ready && j.Owner == "")
            .Include(j => j.SourceEndpoint)
            .Include(j => j.DestinationEndpoint)
            // Gate E slice 2 (plan-git-repo-storage.md): the git engine needs
            // Rule.AllowAdopt/AllowUnsafeRefChange on the acquired job. Loaded
            // explicitly here, exactly like SourceEndpoint/DestinationEndpoint
            // above, rather than left to lazy-loading-proxy-during-JSON-
            // serialization - deterministic and avoids a synchronous lazy
            // load firing mid-response-write.
            .Include(j => j.FromRule)
            .OrderBy(j => j.StartFrom)
            .ToListAsync(cancellationToken);

        Job? job = null;
        var mapStates = await _gatherEndpointAccess(_currentUser.Id);
        string acquireNetworks = "";
        if (acquireParams.Networks != null)
        {
            acquireNetworks = acquireParams.Networks.Trim();
        }
        var agentEngines = AgentCapabilities.Parse(acquireParams.Capabilities);
        bool knowsLocalBasePath = AgentCapabilities.KnowsLocalBasePath(acquireParams.Capabilities);
        foreach (var candidate in listPossibleJobs)
        {
            var jobEngine = JobEngineClassifier.Classify(candidate.SourceEndpoint, candidate.DestinationEndpoint);
            if (!agentEngines.Contains(jobEngine))
            {
                _logger.LogInformation(
                    $"Skipping job {candidate.Id} because it needs engine {jobEngine} which is not among the agent's capabilities \"{acquireParams.Capabilities}\"");
                continue;
            }

            if (!knowsLocalBasePath
                && (LocalStorage.HasBasePath(candidate.SourceEndpoint.Storage)
                    || LocalStorage.HasBasePath(candidate.DestinationEndpoint.Storage)))
            {
                _logger.LogWarning(
                    "Skipping job {jobId} because a local storage of it has a base path, which agent {owner} is too old for. Update the agent.",
                    candidate.Id, acquireParams.Owner);
                continue;
            }

            if (!String.IsNullOrWhiteSpace(candidate.SourceEndpoint.Storage.Networks)
                && acquireNetworks != candidate.SourceEndpoint.Storage.Networks.Trim())
            {
                _logger.LogInformation($"Skipping job {candidate.Id} because source storage is not in network");
                _logger.LogInformation($"{acquireNetworks} != {candidate.SourceEndpoint.Storage.Networks.Trim()}");
                continue;
            }

            if (!String.IsNullOrWhiteSpace(candidate.DestinationEndpoint.Storage.Networks)
                && acquireNetworks != candidate.DestinationEndpoint.Storage.Networks.Trim())
            {
                _logger.LogInformation($"Skipping job {candidate.Id} because destination storage is not in network");
                _logger.LogInformation($"{acquireNetworks} != {candidate.DestinationEndpoint.Storage.Networks.Trim()}");
                continue;
            }
            
            if (!_mayUseSourceEndpoint(candidate.SourceEndpoint, mapStates))
            {
                _logger.LogInformation($"Skipping job {candidate.Id} because source endpoint {candidate.SourceEndpoint.Name} is already in use.");
                continue;
            }
            
            if (!_mayUseDestinationEndpoint(candidate.DestinationEndpoint, mapStates))
            {
                _logger.LogInformation($"Skipping job {candidate.Id} because destination endpoint {candidate.DestinationEndpoint.Name} is already in use.");
                continue;
            }
            
            // Candidate passed every skip-filter above; try to claim it with a
            // single conditional UPDATE ... WHERE instead of read-then-write, so
            // two concurrent acquires racing the same row cannot both win it -
            // whichever request's UPDATE commits first flips Owner/State away
            // from the WHERE clause's Ready/"" match, so the loser's UPDATE
            // matches zero rows instead of silently overwriting the winner.
            var claimed = await _jobsOf(_currentUser.Id)
                .Where(j => j.Id == candidate.Id && j.State == Job.JobState.Ready && j.Owner == "")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Owner, acquireParams.Owner)
                    .SetProperty(j => j.State, Job.JobState.Executing)
                    .SetProperty(j => j.LastReported, DateTime.UtcNow),
                    cancellationToken);

            if (claimed == 1)
            {
                // We won the race for this candidate. ExecuteUpdateAsync bypasses
                // the change tracker, so mirror the claim onto the tracked
                // instance before handing it back - restores earliest-StartFrom-
                // first semantics as a side effect, since we stop at the first
                // eligible candidate instead of scanning to the last one.
                candidate.Owner = acquireParams.Owner;
                candidate.State = Job.JobState.Executing;
                candidate.LastReported = DateTime.UtcNow;
                job = candidate;
                break;
            }

            // claimed == 0: another agent's acquire claimed this job between our
            // read above and this UPDATE. Move on to the next eligible candidate
            // rather than treating the race as a failure.
        }

        if (job != null)
        {
            _logger.LogInformation("owner {owner} acquired job {jobId}.", acquireParams.Owner, job.Id);

            await _hannibalHub.NotifyUserAsync(
                job.UserId, "JobUpdated", job.Id, job.State.ToString());

            return job;
        }
        else
        {
            throw new KeyNotFoundException(
                $"No job found for owner {acquireParams.Owner} with caps {acquireParams.Capabilities}");
        }
    }


    /**
     * Look, how many jobs of one particular user access the given andpoint
     * either reading or writing from a given network.
     *
     * This is assuming any given user would not have an excessive number of jobs running.
     */
    public async Task<SortedDictionary<string, EndpointState.AccessState>> 
        _gatherEndpointAccess(string userId)
    {
        List<Job> listTimedOut = new();
        SortedDictionary<string, EndpointState.AccessState> mapStates = new();

        var now = DateTime.UtcNow;
        var timeout = TimeSpan.FromSeconds(120);

        var myOngoingJobs = await _jobsOf(userId)
            .Where(j => j.State == Job.JobState.Executing)
            .Include(j => j.SourceEndpoint)
            .Include(j => j.DestinationEndpoint)
            .ToListAsync();
        foreach (var job in myOngoingJobs)
        {
            var age = now - job.LastReported;
            if (age > timeout)
            {
                _logger.LogInformation($"Timing out job {job.Tag}");
                listTimedOut.Add(job);
            }
            else
            {
                string jobSourceEndpointKey = _endpointKey(job.SourceEndpoint);
                if (mapStates.TryGetValue(jobSourceEndpointKey, out var sourceState))
                {
                    if (sourceState == EndpointState.AccessState.Writing)
                    {
                        _logger.LogWarning(
                            $"Warning: Endpoint {jobSourceEndpointKey} is in use for both reading and writing.");
                    }
                    else
                    {
                        /*
                         * In use for reading twice or idle.
                         */
                        mapStates[jobSourceEndpointKey] = EndpointState.AccessState.Reading;
                    }
                }
                else
                {
                    mapStates.Add(jobSourceEndpointKey, EndpointState.AccessState.Reading);
                }
            

                string jobDestinationEndpointKey = _endpointKey(job.DestinationEndpoint);
                if (mapStates.TryGetValue(jobDestinationEndpointKey, out var destState))
                {
                    if (destState != EndpointState.AccessState.Idle)
                    {
                        _logger.LogWarning($"Warning: Endpoint {jobDestinationEndpointKey} is in use for both {destState.ToString()}.");
                    }
                    else
                    {
                        /*
                         * That's ok.
                         */
                        mapStates[jobDestinationEndpointKey] = EndpointState.AccessState.Writing;
                    }
                }
                else
                {
                    mapStates.Add(jobDestinationEndpointKey, EndpointState.AccessState.Writing);
                }
            }
        }

        if (listTimedOut.Count > 0)
        {
            foreach (var job in listTimedOut)
            {
                job.State = Job.JobState.DoneFailure;
            }
            await _context.SaveChangesAsync();
        }

        return mapStates;
    }


    
    /**
     * Check, if the given endpoint may be used as a source.
     *
     * Any number of jobs may use the endpoint for reading.
     * However, it must not be in use for writing.
     */
    private bool _mayUseSourceEndpoint(
        Endpoint endpoint,
        SortedDictionary<string, EndpointState.AccessState> mapStates)
    {
        string endpointKey = _endpointKey(endpoint);
        foreach (var kvp in mapStates)
        {
            bool isWriting = kvp.Value == EndpointState.AccessState.Writing;
            if (isWriting)
            {
                bool isShared = PathsOverlap(endpointKey, kvp.Key);
                if (isShared)
                {
                    _logger.LogInformation($"Cannot use source endpoint {endpointKey} because it already is in use.");
                    return false;
                }
            }
        }

        return true;
    }
    
    
    /**
     * Check, if the given endpoint may be used as a destination.
     * Destination may only have one user.
     *
     * No other job must use it as a destination for writing ot
     * got reading.
     */
    private bool _mayUseDestinationEndpoint(
        Endpoint endpoint,
        SortedDictionary<string, EndpointState.AccessState> mapStates)
    {
        string endpointKey = _endpointKey(endpoint);
        foreach (var kvp in mapStates)
        {
            bool isShared = PathsOverlap(endpointKey, kvp.Key);
            if (isShared)
            {
                _logger.LogInformation($"Cannot use destination endpoint {endpointKey} because it already is in use.");
                return false;
            }
        }

        return true;
    }
    
    
    public async Task<Result> ReportJobAsync(JobStatus jobStatus, CancellationToken cancellationToken)
    {
        _logger.LogInformation("job {jobId} reported back status {jobStatus}", jobStatus.JobId, jobStatus.State);

        int result;
        bool hasFinished = false;
        int? ruleId = null;
        Job.JobState? finalState = null;
        
        await _obtainUser();

        var job = await _jobsOf(_currentUser!.Id)
            .Include(j => j.FromRule)
            .FirstOrDefaultAsync(
                j => j.State == Job.JobState.Executing && j.Id == jobStatus.JobId, cancellationToken);
        if (job != null)
        {
            ruleId = job.FromRule?.Id;
            
            switch (jobStatus.State)
            {
                case Job.JobState.Executing:
                    job.LastReported = DateTime.UtcNow;
                    break;
                
                case Job.JobState.DoneFailure:
                    if (jobStatus.Terminal)
                    {
                        /*
                         * Gate E AC8 (plan-git-repo-storage.md): a tripped
                         * safety guard is a terminal failure for this job -
                         * requeuing it to Ready would have it re-acquired and
                         * re-fail within seconds, forever (the same guard
                         * trips again immediately). Recorded as DoneFailure
                         * and left there; RuleScheduler reacts to the
                         * JobCompletedEvent published below and schedules the
                         * rule's NEXT job per ScheduleCalculator's
                         * LastReported + MinRetryTime path (ScheduleCalculator.cs:56-62),
                         * which is what actually paces the retry.
                         */
                        _logger.LogInformation(
                            "job {jobId} is done, terminally failed (guard tripped or paths refused) - not requeued", jobStatus.JobId);
                        job.State = Job.JobState.DoneFailure;
                        job.Owner = "";
                    }
                    else
                    {
                        _logger.LogInformation("job {jobId} is not done", jobStatus.JobId);
                        /*
                         * Job failed. Can be executed once again. We do not remember the
                         * previous failure of the job.
                         */
                        // TXWTODO: Include something like number of retries? To not jam the pipeline with an erranous job?
                        job.State = Job.JobState.Ready;
                        job.Owner = "";
                    }
                    hasFinished = true;
                    finalState = Job.JobState.DoneFailure;
                    break;
                
                case Job.JobState.DoneSuccess:
                    _logger.LogInformation("job {jobId} is done", jobStatus.JobId);
                    job.State = Job.JobState.DoneSuccess;
                    job.Owner = "";
                    hasFinished = true;
                    finalState = Job.JobState.DoneSuccess;
                    break;

                case Job.JobState.DoneWithErrors:
                    _logger.LogInformation("job {jobId} is done with errors", jobStatus.JobId);
                    job.State = Job.JobState.DoneWithErrors;
                    job.Owner = "";
                    hasFinished = true;
                    finalState = Job.JobState.DoneWithErrors;
                    break;

                case Job.JobState.Cancelled:
                    _logger.LogInformation("job {jobId} was cancelled", jobStatus.JobId);
                    job.State = Job.JobState.Cancelled;
                    job.Owner = "";
                    hasFinished = true;
                    finalState = Job.JobState.Cancelled;
                    break;
            }
            
            await _context.SaveChangesAsync(cancellationToken);

            await _hannibalHub.NotifyUserAsync(
                job.UserId, "JobUpdated", job.Id, job.State.ToString());

            result = 0;
        }
        else
        {
            _logger.LogInformation("job {jobId} not found", jobStatus.JobId);
            
            /*
             * We consider it to be non-fatal to receive status reports for non-existing jobs.
             * This may happen due to restarts.
             * However, this is an error we reflect.
             */
            result = -1;
        }

        if (hasFinished)
        {
            /*
             * Inform the user's workers there might be a new job available right now.
             */
            await _hannibalHub.NotifyUserAsync(_currentUser.Id, "NewJobAvailable");
            
            // Notify scheduler about job completion so it can reschedule the rule
            if (ruleId.HasValue && finalState.HasValue)
            {
                await _schedulerEventPublisher.PublishEventAsync(new JobCompletedEvent
                {
                    JobId = jobStatus.JobId,
                    RuleId = ruleId.Value,
                    FinalState = finalState.Value
                });
            }
        }

        return new Result
        {
            Status = result
        };
    }
}
