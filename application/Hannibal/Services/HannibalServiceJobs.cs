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



    public async Task DeleteFinishedJobsAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Delete finished jobs requested.");
        await _obtainUser();

        /*
         * The latest job of a rule stays: the scheduler derives the rule's next run
         * from it, and would start a rule without it at once.
         */
        await _jobsOf(_currentUser!.Id)
            .Where(j => j.State != Job.JobState.Preparing
                        && j.State != Job.JobState.Ready
                        && j.State != Job.JobState.Executing
                        && !_context.RuleStates.Any(rs => rs.RecentJob.Id == j.Id))
            .ExecuteDeleteAsync(cancellationToken);
    }


    public async Task UpdateJobsOperationAsync(Rule.RuleOperation operation, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Update all jobs operation to {operation} requested.", operation);
        await _obtainUser();

        /*
         * Only those that no agent has yet. The others go on with what they were told, and
         * their end has to be judged by that. The lock, because an agent may be getting one.
         */
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await _lockFoldersInUseAsync(cancellationToken);
        var count = await _jobsOf(_currentUser!.Id)
            .Where(j => j.State == Job.JobState.Preparing || j.State == Job.JobState.Ready)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Operation, operation), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        _logger.LogInformation("Updated {count} jobs to operation {operation}.", count, operation);
    }

    
    internal static string EndpointKey(Endpoint endpoint) => EndpointKey(endpoint.StorageId, endpoint.Path);

    internal static string EndpointKey(int storageId, string path)
    {
        /*
         * People write the same folder as "/data", "data", "data/" or "\data", and the
         * whole storage as "" or "/". The slash at the end keeps "data" and "data2" apart.
         */
        var segments = path.Trim().Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != ".");
        return $"{storageId}:/" + string.Concat(segments.Select(segment => segment + "/"));
    }

    private string _endpointKey(Endpoint endpoint) => EndpointKey(endpoint);

    /// <summary>
    /// Check if two normalized endpoint keys overlap (one is a prefix of the other, or equal).
    /// Both keys must already have trailing slashes from EndpointKey().
    /// </summary>
    internal static bool PathsOverlap(string keyA, string keyB)
    {
        return keyA.StartsWith(keyB, StringComparison.Ordinal) || keyB.StartsWith(keyA, StringComparison.Ordinal);
    }
    

    private Task _lockFoldersInUseAsync(CancellationToken cancellationToken)
        => RuleChain.LockAsync(_context, _currentUser!.Id, cancellationToken);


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

        /*
         * All agents of a user ask at the same moment when they hear about a new job.
         * Each has to see what the one before has taken, or one gets the job that writes
         * to a folder and the next one that reads it.
         */
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await _lockFoldersInUseAsync(cancellationToken);

        // First, or the very first request of a new agent would still get any folder.
        await _rememberComputerAsync(acquireParams, cancellationToken);
        bool hasComputers = await _computersOf(_currentUser!.Id).AnyAsync(cancellationToken);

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
        IncompleteSources? incompleteSources = null;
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

            if (new[] { candidate.SourceEndpoint.Storage, candidate.DestinationEndpoint.Storage }
                    .FirstOrDefault(s => !StorageComputer.MayWork(s, acquireParams.ComputerId, hasComputers)) is { } elsewhere)
            {
                _logger.LogInformation(
                    "Skipping job {jobId} because the folder of storage {storageId} belongs to computer {storageComputer}, not to {computer} of the agent.",
                    candidate.Id, elsewhere.Id, elsewhere.ComputerId ?? "(not chosen)", acquireParams.ComputerId ?? "(unknown)");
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
            
            incompleteSources ??= await IncompleteSources.LoadAsync(_context, _currentUser.Id, cancellationToken);
            if (incompleteSources.WritersBefore(candidate).Count > 0)
            {
                _logger.LogInformation("Skipping job {jobId} because its source is incomplete.", candidate.Id);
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

        await transaction.CommitAsync(cancellationToken);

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
     * Only at most once an hour, because agents ask all the time. The caller holds the
     * lock of the user, so two requests at once do not both add the computer.
     */
    private async Task _rememberComputerAsync(AcquireParams acquireParams, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(acquireParams.ComputerId))
        {
            return;
        }

        var name = acquireParams.ComputerName ?? "";
        var now = DateTime.UtcNow;
        var computer = await _computersOf(_currentUser!.Id)
            .FirstOrDefaultAsync(c => c.Id == acquireParams.ComputerId, cancellationToken);
        if (computer == null)
        {
            computer = new Computer { UserId = _currentUser.Id, Id = acquireParams.ComputerId };
            _context.Computers.Add(computer);
        }
        else if (computer.Name == name && computer.LastSeen > now.AddHours(-1))
        {
            return;
        }

        computer.Name = name;
        computer.LastSeen = now;
        await _context.SaveChangesAsync(cancellationToken);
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
        SortedDictionary<string, EndpointState.AccessState> mapStates = new();

        var myOngoingJobs = await _jobsOf(userId)
            .Where(j => j.State == Job.JobState.Executing)
            .Include(j => j.SourceEndpoint)
            .Include(j => j.DestinationEndpoint)
            .ToListAsync();
        foreach (var job in myOngoingJobs)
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

                // Also if somebody else is reading there: nobody may join while it is written to.
                mapStates[jobDestinationEndpointKey] = EndpointState.AccessState.Writing;
            }
            else
            {
                mapStates.Add(jobDestinationEndpointKey, EndpointState.AccessState.Writing);
            }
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
        _logger.LogInformation(
            "job {jobId} reported back status {jobStatus}, changed: {changed}",
            jobStatus.JobId, jobStatus.State, jobStatus.Changed);

        int result;
        bool hasFinished = false;
        int? ruleId = null;
        Job.JobState? finalState = null;
        IReadOnlyCollection<int> readerIds = [];
        
        await _obtainUser();

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await _lockFoldersInUseAsync(cancellationToken);

        /*
         * Only the owner may report. An agent can repeat a failure when somebody else
         * already has the job, which would then be handed out once more.
         *
         * An agent may also return after its job was failed for being silent, for
         * example from a network outage, with the transfer still running. It then
         * keeps the job, unless a later job of the rule has already been taken:
         * otherwise that one would start beside the running transfer.
         */
        var job = await _jobsOf(_currentUser!.Id)
            .Include(j => j.FromRule)
            .FirstOrDefaultAsync(
                j => j.Id == jobStatus.JobId
                     && (j.State == Job.JobState.Executing && j.Owner == jobStatus.Owner
                         || j.State == Job.JobState.DoneFailure && j.Owner != "" && j.Owner == jobStatus.Owner
                         && !_jobsOf(_currentUser.Id).Any(later => later.FromRuleId == j.FromRuleId && later.Id > j.Id
                                                        && later.State != Job.JobState.Ready)),
                cancellationToken);

        bool hasLostSource = job is { State: Job.JobState.DoneFailure }
                             && (await IncompleteSources.LoadAsync(_context, _currentUser.Id, cancellationToken))
                             .WritersBefore(job).Count > 0;

        if (job is { State: Job.JobState.DoneFailure } && jobStatus.State == Job.JobState.Executing)
        {
            /*
             * Meanwhile another job may have got the folders. Two would then work on
             * them, so this transfer has to stop: the agent does that when it gets -1.
             * So does a Sync if its source has become incomplete.
             */
            var mapStates = await _gatherEndpointAccess(_currentUser.Id);
            if (hasLostSource
                || !_mayUseSourceEndpoint(job.SourceEndpoint, mapStates)
                || !_mayUseDestinationEndpoint(job.DestinationEndpoint, mapStates))
            {
                _logger.LogWarning(
                    "job {jobId} cannot continue, its folders are in use by now or its source is incomplete",
                    jobStatus.JobId);
                job = null;
            }
        }

        if (job != null)
        {
            ruleId = job.FromRule?.Id;
            
            switch (jobStatus.State)
            {
                case Job.JobState.Executing:
                    job.State = Job.JobState.Executing;
                    job.LastReported = DateTime.UtcNow;
                    break;
                
                case Job.JobState.DoneFailure:
                    // Without its source, the next attempt is up to the scheduler, which holds it back.
                    if (jobStatus.Terminal || hasLostSource)
                    {
                        /*
                         * Gate E AC8 (plan-git-repo-storage.md): a tripped
                         * safety guard is a terminal failure for this job -
                         * requeuing it to Ready would have it re-acquired and
                         * re-fail within seconds, forever (the same guard
                         * trips again immediately). So is an rclone run that got
                         * nowhere (BAK-100). Recorded as DoneFailure
                         * and left there; RuleScheduler reacts to the
                         * JobCompletedEvent published below and schedules the
                         * rule's NEXT job per ScheduleCalculator's
                         * LastReported + MinRetryTime path (ScheduleCalculator.cs:56-62),
                         * which is what actually paces the retry.
                         */
                        _logger.LogInformation(
                            "job {jobId} is done, terminally failed - not requeued", jobStatus.JobId);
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
                        // To the end of the queue, or the others would never get their turn.
                        job.StartFrom = DateTime.UtcNow;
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

            if (hasFinished)
            {
                readerIds = await RuleChain.RecordEndAsync(
                    _context, job,
                    isComplete: finalState is Job.JobState.DoneSuccess or Job.JobState.DoneWithErrors,
                    hasChanged: jobStatus.Changed ?? false,
                    DateTime.UtcNow, cancellationToken);
            }

            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            await _hannibalHub.NotifyUserAsync(
                job.UserId, "JobUpdated", job.Id, job.State.ToString());

            result = 0;
        }
        else
        {
            _logger.LogInformation("job {jobId} is not one that {owner} works on", jobStatus.JobId, jobStatus.Owner);
            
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
                    FinalState = finalState.Value,
                    ReaderIds = readerIds
                });
            }
        }

        return new Result
        {
            Status = result
        };
    }
}
