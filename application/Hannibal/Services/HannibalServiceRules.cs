using Hannibal.Models;
using Hannibal.Services.Scheduling;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hannibal.Services;

public partial class HannibalService
{
    /**
     * Gate B (plan-git-repo-storage.md): decide which engine a rule's
     * endpoint pair would need and refuse every rule no engine can run.
     * Must run after both endpoints are loaded WITH their Storage - the
     * technology lives on Storage, not Endpoint. Self-mirror is checked
     * before the "engine not available"/"Sync not enabled" messages so a
     * git+git rule pointing at one repository twice gets the more specific
     * message even though both would otherwise throw.
     *
     * Gate D: worker/WorkerGit's mirror engine exists now, so git+git is no
     * longer rejected wholesale - Copy and Nop are allowed (the engine only
     * ever pushes additively at that gate, plan §5 "Copy never forces and
     * never deletes"). Sync stayed rejected until Gate E shipped the safety
     * guards (zero-ref/shrink/force-push/adopt, plan §5) that make forcing
     * and deleting on the destination safe.
     *
     * Gate E (this flip): the guards are wired into the engine (slice 1) and
     * their per-rule overrides (Rule.AllowAdopt/AllowUnsafeRefChange) flow
     * through to it (slice 2, this change) - so Sync is no longer rejected
     * for git+git. Self-mirror is still rejected here, at rule-creation time,
     * as well as at run time by the engine itself (belt and suspenders,
     * since two Storage rows can point at the same host/account and defeat
     * the endpoint-in-use check, plan §5 "Self-mirror guard").
     */
    private static void _validateRuleEndpoints(
        Endpoint sourceEndpoint, Endpoint destinationEndpoint, Rule.RuleOperation operation)
    {
        var engine = JobEngineClassifier.Classify(sourceEndpoint, destinationEndpoint);

        if (engine == JobEngine.Unsupported)
        {
            throw new ArgumentException(
                $"A rule cannot pair technology '{sourceEndpoint.Storage.Technology}' with " +
                $"'{destinationEndpoint.Storage.Technology}': no engine supports mixed transfers.");
        }

        if (engine == JobEngine.Git)
        {
            var sourceUrl = GitRemoteUrl.Normalize(sourceEndpoint.Storage.Host, sourceEndpoint.Path);
            var destinationUrl = GitRemoteUrl.Normalize(destinationEndpoint.Storage.Host, destinationEndpoint.Path);
            if (string.Equals(sourceUrl, destinationUrl, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Source and destination are the same repository; a rule cannot mirror a repository to itself.");
            }
        }
    }

    public async Task<CreateRuleResult> CreateRuleAsync(
        Rule rule,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        rule.Id = 0;
        rule.UserId = _currentUser!.Id;
        rule.SourceChangedAt = null;
        rule.IncompleteSince = null;

        var sourceEndpoint = await _endpointsOf(_currentUser.Id).Include(e => e.Storage)
            .FirstOrDefaultAsync(e => e.Id == rule.SourceEndpointId, cancellationToken);
        if (null == sourceEndpoint)
        {
            throw new KeyNotFoundException($"No source endpoint found for endpointid {rule.SourceEndpointId}");
        }

        rule.SourceEndpoint = sourceEndpoint;
        rule.SourceEndpointId = sourceEndpoint.Id;

        var destinationEndpoint = await _endpointsOf(_currentUser.Id).Include(e => e.Storage)
            .FirstOrDefaultAsync(e => e.Id == rule.DestinationEndpointId, cancellationToken);
        if (null == destinationEndpoint)
        {
            throw new KeyNotFoundException($"No destination endpoint found for endpointid {rule.DestinationEndpointId}");
        }

        rule.DestinationEndpoint = destinationEndpoint;
        rule.DestinationEndpointId = destinationEndpoint.Id;

        _validateRuleEndpoints(sourceEndpoint, destinationEndpoint, rule.Operation);

        await _context.Rules.AddAsync(rule, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);

        // Notify scheduler about new rule
        await _schedulerEventPublisher.PublishEventAsync(new RuleChangedEvent
        {
            RuleId = rule.Id,
            ChangeType = RuleChangeType.Created
        });

        return new CreateRuleResult() { Id = rule.Id };
    }
    

    public async Task<Rule> UpdateRuleAsync(
        int id,
        Rule updatedRule,
        CancellationToken cancellationToken)
    {
        await _obtainUser();
        
        var rule = await _rulesOf(_currentUser!.Id).FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

        if (rule == null)
        {
            throw new KeyNotFoundException($"No rule found for id {id}");
        }

        var sourceEndpoint = await _endpointsOf(_currentUser.Id).Include(e => e.Storage).FirstOrDefaultAsync(
            e => e.Id == updatedRule.SourceEndpointId, cancellationToken);
        if (null == sourceEndpoint)
        {
            throw new KeyNotFoundException($"No source endpoint found for endpointid {updatedRule.SourceEndpointId}");
        }

        var destinationEndpoint = await _endpointsOf(_currentUser.Id).Include(e => e.Storage).FirstOrDefaultAsync(
            e => e.Id == updatedRule.DestinationEndpointId, cancellationToken);
        if (null == destinationEndpoint)
        {
            throw new KeyNotFoundException($"No destination endpoint found for endpointid {updatedRule.DestinationEndpointId}");
        }

        _validateRuleEndpoints(sourceEndpoint, destinationEndpoint, updatedRule.Operation);

        // Check if scheduling-relevant fields changed BEFORE updating
        bool hasSchedulingChanges =
            rule.SourceEndpointId != updatedRule.SourceEndpointId ||
            rule.DestinationEndpointId != updatedRule.DestinationEndpointId ||
            rule.Operation != updatedRule.Operation ||
            rule.MaxDestinationAge != updatedRule.MaxDestinationAge ||
            rule.MinRetryTime != updatedRule.MinRetryTime ||
            rule.MaxTimeAfterSourceModification != updatedRule.MaxTimeAfterSourceModification ||
            rule.DailyTriggerTime != updatedRule.DailyTriggerTime;

        // Update all properties
        rule.Name = updatedRule.Name;
        rule.Comment = updatedRule.Comment;
        // We do not allow to change the username
        rule.SourceEndpoint = sourceEndpoint;
        rule.SourceEndpointId = sourceEndpoint.Id;
        rule.DestinationEndpoint = destinationEndpoint;
        rule.DestinationEndpointId = destinationEndpoint.Id;
        rule.Operation = updatedRule.Operation;
        rule.MaxDestinationAge = updatedRule.MaxDestinationAge;
        rule.MinRetryTime = updatedRule.MinRetryTime;
        rule.MaxTimeAfterSourceModification = updatedRule.MaxTimeAfterSourceModification;
        rule.DailyTriggerTime = updatedRule.DailyTriggerTime;
        rule.AllowAdopt = updatedRule.AllowAdopt;
        rule.AllowUnsafeRefChange = updatedRule.AllowUnsafeRefChange;

        await _context.SaveChangesAsync(cancellationToken);

        // Only notify scheduler if scheduling-relevant fields changed
        if (hasSchedulingChanges)
        {
            await _schedulerEventPublisher.PublishEventAsync(new RuleChangedEvent
            {
                RuleId = rule.Id,
                ChangeType = RuleChangeType.Updated
            });
        }

        /*
         * There might be a new job available right now.
         */
        await _hannibalHub.NotifyUserAsync(rule.UserId, "NewJobAvailable");

        return rule;
    }
    
    
    public async Task DeleteRuleAsync(
        int id,
        CancellationToken cancellationToken)
    {
        await _obtainUser();

        var rule = await _rulesOf(_currentUser!.Id).FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (rule == null)
        {
            throw new KeyNotFoundException($"No rule found for id {id}");
        }

        _context.Rules.Remove(rule);
        await _context.SaveChangesAsync(cancellationToken);

        // Notify scheduler about deleted rule
        await _schedulerEventPublisher.PublishEventAsync(new RuleChangedEvent
        {
            RuleId = id,
            ChangeType = RuleChangeType.Deleted
        });
    }
    

    public async Task<Rule> GetRuleAsync(int ruleId, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Information requested about rule {ruleId}", ruleId);

        await _obtainUser();

        var rule = await _rulesOf(_currentUser!.Id).FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (null == rule)
        {
            throw new KeyNotFoundException($"No rule found with id {ruleId}.");
        }

        return rule;
    }


    public async Task<IEnumerable<Rule>> GetRulesAsync(
        ResultPage resultPage, RuleFilter filter, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Rule list requested");

        await _obtainUser();

        var list = await _rulesOf(_currentUser!.Id).OrderBy(r => r.Id).ToListAsync(cancellationToken);
        return list;
    }


    public async Task RunRuleAsync(int ruleId, CancellationToken cancellationToken)
    {
        await _obtainUser();

        var rule = await _rulesOf(_currentUser!.Id)
            .Include(r => r.SourceEndpoint.Storage)
            .Include(r => r.DestinationEndpoint.Storage)
            .FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule == null)
        {
            throw new KeyNotFoundException($"No rule found for id {ruleId}");
        }

        // No agent would get the job.
        if (StorageComputer.AreApart(rule.SourceEndpoint.Storage, rule.DestinationEndpoint.Storage))
        {
            throw new InvalidOperationException(
                "Source and destination are folders of two different computers, so no agent can run this rule.");
        }

        var withoutComputer = _storagesWithoutComputer(rule.SourceEndpoint, rule.DestinationEndpoint,
            await _computersOf(_currentUser.Id).AnyAsync(cancellationToken));
        if (withoutComputer.Count > 0)
        {
            throw new InvalidOperationException(
                $"Please choose the computer of {string.Join(" and ", withoutComputer.Select(name => $"“{name}”"))} on the Storages page first.");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await _lockFoldersInUseAsync(cancellationToken);

        /*
         * The scheduler derives the next run from the most recent job. Without a
         * state the rule counts as never run and is due at once, also if the
         * server restarts. Checking and deleting is one statement, because the
         * scheduler may be creating a job for this very rule.
         */
        var states = _ruleStatesOf(_currentUser.Id).Where(rs => rs.RuleId == ruleId);
        await states
            .Where(rs => rs.RecentJob.State != Job.JobState.Preparing
                         && rs.RecentJob.State != Job.JobState.Ready
                         && rs.RecentJob.State != Job.JobState.Executing)
            .ExecuteDeleteAsync(cancellationToken);

        var active = await _jobsOf(_currentUser.Id)
            .Where(j => states.Any(rs => rs.RecentJob.Id == j.Id))
            .Include(j => j.SourceEndpoint)
            .Include(j => j.DestinationEndpoint)
            .FirstOrDefaultAsync(cancellationToken);
        if (active is { State: Job.JobState.Ready }
            && (await IncompleteSources.LoadAsync(_context, _currentUser.Id, cancellationToken))
            .WritersBefore(active).Count > 0)
        {
            // No agent gets it, unless somebody accepts that.
            active.IncompleteSourceAcceptedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await _hannibalHub.NotifyUserAsync(_currentUser.Id, "NewJobAvailable");
            return;
        }

        await transaction.CommitAsync(cancellationToken);
        if (active != null)
        {
            throw new InvalidOperationException("A job of this rule is already waiting or running.");
        }

        await _schedulerEventPublisher.PublishEventAsync(new ManualTriggerEvent { RuleId = ruleId });
    }


    private static List<string> _storagesWithoutComputer(Endpoint source, Endpoint destination, bool hasComputers)
        => new[] { source.Storage, destination.Storage }
            .Where(s => StorageComputer.IsMissing(s, hasComputers))
            .Select(s => s.UriSchema).Distinct().ToList();


    /**
     * Every rule of the user, with when and why it runs next or what it waits for.
     */
    public async Task<IEnumerable<RuleStateDto>> GetRuleStatesAsync(CancellationToken cancellationToken)
    {
        await _obtainUser();

        var rules = await _rulesOf(_currentUser!.Id)
            .Include(r => r.SourceEndpoint.Storage)
            .Include(r => r.DestinationEndpoint.Storage)
            .ToListAsync(cancellationToken);
        bool hasComputers = await _computersOf(_currentUser.Id).AnyAsync(cancellationToken);
        var states = await _ruleStatesOf(_currentUser.Id)
            .Include(rs => rs.RecentJob).ThenInclude(j => j.SourceEndpoint)
            .Include(rs => rs.RecentJob).ThenInclude(j => j.DestinationEndpoint)
            .ToDictionaryAsync(rs => rs.RuleId, cancellationToken);
        var dependencies = new RuleDependencies(rules);
        var incompleteSources = await IncompleteSources.LoadAsync(_context, _currentUser.Id, cancellationToken);
        var calculator = _serviceProvider.GetRequiredService<ScheduleCalculator>();
        var now = DateTime.UtcNow;
        var due = rules
            .Where(r => calculator.IsReadyToExecute(r, states.GetValueOrDefault(r.Id), now))
            .Select(r => r.Id).ToHashSet();

        var list = new List<RuleStateDto>();
        foreach (var rule in rules)
        {
            var state = states.GetValueOrDefault(rule.Id);
            var reason = calculator.GetScheduleReason(rule, state);
            var dto = new RuleStateDto
            {
                RuleId = rule.Id,
                ExpiredAfter = state?.ExpiredAfter,
                RecentJobId = state?.RecentJob.Id,
                Reason = reason,
                NextRun = reason == ScheduleReason.JobInProgress
                    ? null
                    : calculator.CalculateNextExecution(rule, state, now)
            };

            if (state is not { RecentJob.State: Job.JobState.Executing })
            {
                // A job that waits is judged by its own folders, people may have changed the rule since.
                var (source, destination) = state is { RecentJob.State: Job.JobState.Ready }
                    ? (state.RecentJob.SourceEndpoint, state.RecentJob.DestinationEndpoint)
                    : (rule.SourceEndpoint, rule.DestinationEndpoint);
                dto.IsBetweenComputers = StorageComputer.AreApart(source.Storage, destination.Storage);
                dto.StoragesWithoutComputer = _storagesWithoutComputer(source, destination, hasComputers);
            }

            var writers = new HashSet<int>();
            if (state is { RecentJob.State: Job.JobState.Ready })
            {
                // Without somebody's consent, no agent gets this job.
                writers.UnionWith(incompleteSources.WritersBefore(state.RecentJob));
                dto.IsHeldBack = writers.Count > 0;
            }
            else if (reason != ScheduleReason.JobInProgress)
            {
                writers.UnionWith(RuleChain.IncompleteWriters(rule.Id, rule.Operation, rules, dependencies)
                    .Select(r => r.Id));
                dto.IsHeldBack = writers.Count > 0;
                if (!dto.IsHeldBack && due.Contains(rule.Id))
                {
                    writers.UnionWith(await RuleChain.FindActiveWritersAsync(
                        _context, rule.Id, dependencies, now, cancellationToken));
                    // These get their job first, or wait themselves.
                    writers.UnionWith(dependencies.WritersOf(rule.Id)
                        .Where(id => due.Contains(id) && !dependencies.DependsOn(id, rule.Id)));
                }
            }

            dto.WaitsFor = rules.Where(r => writers.Contains(r.Id)).Select(r => r.Name).ToList();
            list.Add(dto);
        }

        return list;
    }
}
