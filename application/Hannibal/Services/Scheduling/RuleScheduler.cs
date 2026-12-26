using System.Threading.Channels;
using Hannibal.Data;
using Hannibal.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hannibal.Services.Scheduling;

/// <summary>
/// Event-driven rule scheduler.
///
/// Rules can build on each other: if Rule C reads from a path that overlaps Rule A's
/// destination, C gets no job while A has one, for a day at most. That is for the order
/// only. AcquireNextJobAsync makes sure that nobody reads what is being written.
/// </summary>
public class RuleScheduler : BackgroundService, ISchedulerEventPublisher
{
    private readonly ILogger<RuleScheduler> _logger;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IHubContext<HannibalHub> _hannibalHub;
    private readonly ScheduleCalculator _calculator;
    private readonly TimeProvider _timeProvider;

    // Priority queue: rules sorted by next execution time
    private readonly PriorityQueue<int, DateTime> _scheduleQueue = new();

    // Fast lookup: ruleId -> scheduled rule
    private readonly Dictionary<int, ScheduledRule> _scheduledRules = new();

    // Dependency graph: ruleId -> rules that write to its source
    private readonly Dictionary<int, HashSet<int>> _prerequisites = new();

    // Reverse dependency graph: ruleId -> rules that read from its destination
    private readonly Dictionary<int, HashSet<int>> _dependents = new();

    // Event channel for external events
    private readonly Channel<SchedulerEvent> _eventChannel = Channel.CreateUnbounded<SchedulerEvent>();

    // Wakeup signal for interrupting wait
    private readonly SemaphoreSlim _wakeupSignal = new(0, 1);

    // Lock for thread-safe queue operations
    private readonly object _queueLock = new();

    // Configuration
    private bool _enableJobCreation = false;  // Start disabled, enable via config

    // How long a rule or its job may hold up the rules that read what it writes
    private static readonly TimeSpan MaxPrecedence = TimeSpan.FromDays(1);

    // Short delay for deferred rules (re-check after 30 seconds)
    private static readonly TimeSpan DependencyDeferralDelay = TimeSpan.FromSeconds(30);

    // How long an agent may be silent before its job counts as failed
    private static readonly TimeSpan SilentJobTimeout = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan SilentJobCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// ISchedulerEventPublisher.IsAvailable - always true for active scheduler
    /// </summary>
    public bool IsAvailable => true;

    public RuleScheduler(
        ILogger<RuleScheduler> logger,
        IServiceScopeFactory serviceScopeFactory,
        IHubContext<HannibalHub> hannibalHub,
        ScheduleCalculator calculator,
        TimeProvider timeProvider)
    {
        _logger = logger;
        _serviceScopeFactory = serviceScopeFactory;
        _hannibalHub = hannibalHub;
        _calculator = calculator;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Publish an event to the scheduler
    /// </summary>
    public async Task PublishEventAsync(SchedulerEvent evt)
    {
        await _eventChannel.Writer.WriteAsync(evt);

        // Wake up the scheduler to process the event
        try
        {
            _wakeupSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signaled, that's fine
        }
    }

    /// <summary>
    /// Enable or disable job creation (for gradual rollout)
    /// </summary>
    public void SetJobCreationEnabled(bool enabled)
    {
        _enableJobCreation = enabled;
        _logger.LogInformation("RuleScheduler job creation {Status}",
            enabled ? "ENABLED" : "DISABLED");
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("RuleScheduler starting (job creation DISABLED by default)");

        var startedAt = _timeProvider.GetUtcNow().UtcDateTime;

        // Initial load of all rules
        await InitializeScheduleAsync(cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // Get next scheduled time
                DateTime? nextExecuteTime;
                lock (_queueLock)
                {
                    nextExecuteTime = _scheduleQueue.TryPeek(out _, out var executeAt)
                        ? executeAt
                        : null;
                }

                // Wait until: (a) next scheduled time OR (b) external event
                if (nextExecuteTime.HasValue)
                {
                    var delay = nextExecuteTime.Value - _timeProvider.GetUtcNow().UtcDateTime;
                    if (delay > TimeSpan.Zero)
                    {
                        // Nothing tells us that an agent has gone silent, so look regularly.
                        var actualDelay = delay > SilentJobCheckInterval ? SilentJobCheckInterval : delay;

                        _logger.LogDebug("Waiting {Delay} until next scheduled rule at {Time}",
                            actualDelay, nextExecuteTime.Value);

                        // Wait with timeout for next scheduled time
                        await _wakeupSignal.WaitAsync(actualDelay, cancellationToken);
                    }
                }
                else
                {
                    _logger.LogDebug("No scheduled rules, waiting for events");
                    await _wakeupSignal.WaitAsync(SilentJobCheckInterval, cancellationToken);
                }

                // Process rules that are ready
                await ProcessReadyRulesAsync(cancellationToken);

                await FailSilentJobsAsync(startedAt, cancellationToken);

                // Process pending events
                await ProcessPendingEventsAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in scheduler main loop");
                await Task.Delay(1000, cancellationToken); // Brief pause before retry
            }
        }

        _logger.LogInformation("RuleScheduler stopped");
    }

    /// <summary>
    /// Load all rules and build initial schedule
    /// </summary>
    private async Task InitializeScheduleAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Initializing rule schedule");

        using var scope = _serviceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<HannibalContext>();

        var rules = await context.Rules
            .Include(r => r.SourceEndpoint)
            .Include(r => r.DestinationEndpoint)
            .ToListAsync(cancellationToken);
        var ruleStates = await context.RuleStates
            .Include(rs => rs.RecentJob)
            .ToListAsync(cancellationToken);

        var stateDict = ruleStates
            .Where(rs => rs.Rule != null)
            .ToDictionary(rs => rs.Rule!.Id, rs => rs);

        // Build the dependency graph from endpoint overlap
        BuildDependencyGraph(rules);

        lock (_queueLock)
        {
            foreach (var rule in rules)
            {
                stateDict.TryGetValue(rule.Id, out var state);
                var nextTime = _calculator.CalculateNextExecution(rule, state, _timeProvider.GetUtcNow().UtcDateTime);
                var reason = _calculator.GetScheduleReason(rule, state);

                ScheduleRule(rule.Id, nextTime, reason);
            }
        }

        _logger.LogInformation("Initialized schedule with {Count} rules", rules.Count);
    }

    /// <summary>
    /// Build the dependency graph by detecting endpoint path overlaps between rules.
    /// Rule X depends on Rule Y if X's source endpoint overlaps Y's destination endpoint.
    /// </summary>
    internal void BuildDependencyGraph(List<Rule> rules)
    {
        var sources = rules.Where(r => r.SourceEndpoint != null)
            .Select(r => (r.Id, Key: HannibalService.EndpointKey(r.SourceEndpoint))).ToList();
        var destinations = rules.Where(r => r.DestinationEndpoint != null)
            .Select(r => (r.Id, Key: HannibalService.EndpointKey(r.DestinationEndpoint))).ToList();

        lock (_queueLock)
        {
            var before = new Dictionary<int, HashSet<int>>(_prerequisites);
            _prerequisites.Clear();
            _dependents.Clear();

            foreach (var rule in rules)
            {
                _prerequisites[rule.Id] = new HashSet<int>();
                _dependents[rule.Id] = new HashSet<int>();
            }

            // O(n^2) comparison of all rule pairs - fine for tens/hundreds of rules
            foreach (var reader in sources)
            {
                foreach (var writer in destinations)
                {
                    if (reader.Id != writer.Id && HannibalService.PathsOverlap(reader.Key, writer.Key))
                    {
                        _prerequisites[reader.Id].Add(writer.Id);
                        _dependents[writer.Id].Add(reader.Id);
                    }
                }
            }

            foreach (var rule in rules)
            {
                var prereqs = _prerequisites[rule.Id];
                if (!prereqs.SetEquals(before.GetValueOrDefault(rule.Id, new HashSet<int>())))
                {
                    _logger.LogInformation(
                        "Dependency: Rule {RuleId} ({RuleName}) depends on rules [{Prerequisites}]",
                        rule.Id, rule.Name, string.Join(", ", prereqs));
                }
            }
        }
    }

    /// <summary>
    /// Is there a way from one rule to the other, along the rules that write to its source?
    /// Two rules that depend on each other are part of a cycle.
    /// </summary>
    private bool DependsOn(int ruleId, int otherId)
    {
        lock (_queueLock)
        {
            var seen = new HashSet<int>();
            var toVisit = new Stack<int>();
            toVisit.Push(ruleId);
            while (toVisit.TryPop(out var id))
            {
                foreach (var writer in _prerequisites.GetValueOrDefault(id, new HashSet<int>()))
                {
                    if (writer == otherId)
                    {
                        return true;
                    }

                    if (seen.Add(writer))
                    {
                        toVisit.Push(writer);
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Puts rules that are due together in the order in which they get their jobs: whoever
    /// writes to a folder comes before those who read it. In a cycle one of them has to be
    /// first, whatever the order.
    /// </summary>
    private List<ScheduledRule> WritersFirst(List<ScheduledRule> dueRules)
    {
        var due = dueRules.ToDictionary(r => r.RuleId);
        var ordered = new List<ScheduledRule>();
        var seen = new HashSet<int>();

        void Add(ScheduledRule rule)
        {
            if (!seen.Add(rule.RuleId))
            {
                return;
            }

            foreach (var writerId in _prerequisites.GetValueOrDefault(rule.RuleId, new HashSet<int>()))
            {
                if (due.TryGetValue(writerId, out var writer))
                {
                    Add(writer);
                }
            }

            ordered.Add(rule);
        }

        lock (_queueLock)
        {
            dueRules.ForEach(Add);
        }

        return ordered;
    }

    /// <summary>
    /// Which rules does this one have to wait for, because they write to its source?
    /// None, if somebody asked for it or if it has waited for long enough. Then agents
    /// still get its job only when nobody writes to its source any more.
    /// </summary>
    private async Task<List<int>> FindBlockingRulesAsync(
        ScheduledRule due, HannibalContext context, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        int[] writers;
        lock (_queueLock)
        {
            writers = _prerequisites.GetValueOrDefault(due.RuleId, new HashSet<int>()).ToArray();
        }

        if (writers.Length == 0
            || due.Reason == ScheduleReason.ManualTrigger
            || now - due.WaitingSince >= MaxPrecedence)
        {
            return new List<int>();
        }

        /*
         * From the database and not from our own record: a failed job may be waiting
         * for its next attempt, and an agent may have taken up a silent one again.
         * EndBy, because a job may wait for a computer that is switched off for weeks,
         * or fail again and again.
         */
        var blocking = await context.Jobs
            .Where(j => writers.Contains(j.FromRuleId) && j.EndBy > now
                        && (j.State == Job.JobState.Preparing || j.State == Job.JobState.Ready
                                                              || j.State == Job.JobState.Executing))
            .Select(j => j.FromRuleId)
            .Distinct()
            .ToListAsync(cancellationToken);

        /*
         * A failed run may have left the folder incomplete, or the one before it. A silent
         * agent's job has failed as well, but still has an owner. That one does not count:
         * its computer may be switched off for weeks. Neither do rules in a cycle with this
         * one: if both have failed, none of them would try again.
         */
        var writersOutsideCycle = writers.Where(id => !DependsOn(id, due.RuleId)).ToArray();
        blocking.AddRange(await context.RuleStates
            .Where(rs => writersOutsideCycle.Contains(rs.RuleId) && rs.RecentJob.EndBy > now
                         && rs.RecentJob.State == Job.JobState.DoneFailure && rs.RecentJob.Owner == "")
            .Select(rs => rs.RuleId)
            .ToListAsync(cancellationToken));

        /*
         * A writer that is due, but has to wait for its own writer, has no job yet.
         * Those in a cycle with this rule do not count: they would wait for each other.
         */
        lock (_queueLock)
        {
            blocking.AddRange(writers.Where(id =>
                _scheduledRules.TryGetValue(id, out var writer) && writer.WaitingSince != null
                                                                && !DependsOn(id, due.RuleId)));
        }

        return blocking;
    }

    /// <summary>
    /// Schedule a rule for execution (thread-safe)
    /// </summary>
    private void ScheduleRule(int ruleId, DateTime executeAt, ScheduleReason reason, DateTime? waitingSince = null)
    {
        lock (_queueLock)
        {
            // Remove existing schedule if present
            if (_scheduledRules.TryGetValue(ruleId, out var existing))
            {
                // Can't remove from PriorityQueue easily, so we'll filter during dequeue
                _logger.LogDebug("Rescheduling rule {RuleId} from {OldTime} to {NewTime}",
                    ruleId, existing.NextExecuteTime, executeAt);

                if (existing.Reason == ScheduleReason.ManualTrigger)
                {
                    // Somebody asked for it. Another event must not turn it into an ordinary run.
                    reason = ScheduleReason.ManualTrigger;
                }
            }

            var scheduled = new ScheduledRule
            {
                RuleId = ruleId,
                NextExecuteTime = executeAt,
                Reason = reason,
                WaitingSince = waitingSince
            };

            _scheduledRules[ruleId] = scheduled;
            _scheduleQueue.Enqueue(ruleId, executeAt);

            _logger.LogDebug("Scheduled rule {RuleId} for {Time} (reason: {Reason})",
                ruleId, executeAt, reason);
        }
    }

    /// <summary>
    /// Process all rules that are ready to execute
    /// </summary>
    private async Task ProcessReadyRulesAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        lock (_queueLock)
        {
            if (!_scheduleQueue.TryPeek(out _, out var earliest) || earliest > now)
            {
                return;
            }
        }

        /*
         * Endpoints change in several ways, an import among them, so look every time.
         * This comes before the rules leave the queue: if the database cannot be
         * reached, they are still there for the next attempt.
         */
        await RecomputeDependencyGraphAsync(cancellationToken);

        var readyRules = new List<ScheduledRule>();

        // Collect all ready rules
        lock (_queueLock)
        {
            while (_scheduleQueue.TryPeek(out var ruleId, out var executeAt))
            {
                if (executeAt > now)
                    break; // Queue is sorted, rest aren't ready

                // Dequeue this rule
                _scheduleQueue.Dequeue();

                // Check if this is the current schedule (not a stale entry)
                if (_scheduledRules.TryGetValue(ruleId, out var scheduled) &&
                    scheduled.NextExecuteTime == executeAt)
                {
                    readyRules.Add(scheduled);
                    _scheduledRules.Remove(ruleId); // Will be rescheduled after job creation
                }
            }
        }

        if (readyRules.Count > 0)
        {
            _logger.LogInformation("Processing {Count} ready rules", readyRules.Count);

            foreach (var ready in WritersFirst(readyRules))
            {
                await ProcessRuleAsync(ready, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Process a single rule - create job and reschedule
    /// </summary>
    private async Task ProcessRuleAsync(ScheduledRule due, CancellationToken cancellationToken)
    {
        var ruleId = due.RuleId;
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<HannibalContext>();

            var rule = await context.Rules
                .Include(r => r.SourceEndpoint)
                .Include(r => r.DestinationEndpoint)
                .FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
            if (rule == null)
            {
                _logger.LogWarning("Rule {RuleId} not found, removing from schedule", ruleId);
                return;
            }

            var state = await context.RuleStates
                .Include(rs => rs.RecentJob)
                .FirstOrDefaultAsync(rs => rs.Rule!.Id == ruleId, cancellationToken);

            // Verify rule is still ready (double-check)
            if (!_calculator.IsReadyToExecute(rule, state, _timeProvider.GetUtcNow().UtcDateTime))
            {
                _logger.LogDebug("Rule {RuleId} no longer ready, rescheduling", ruleId);
                var nextTime = _calculator.CalculateNextExecution(rule, state, _timeProvider.GetUtcNow().UtcDateTime);
                var reason = _calculator.GetScheduleReason(rule, state);
                ScheduleRule(ruleId, nextTime, reason);
                return;
            }

            var blocking = await FindBlockingRulesAsync(due, context, cancellationToken);
            if (blocking.Count > 0)
            {
                _logger.LogInformation(
                    "Rule {RuleId} ({RuleName}) deferred: rules [{Blocking}] write to its source",
                    ruleId, rule.Name, string.Join(", ", blocking));
                ScheduleRule(ruleId, _timeProvider.GetUtcNow().UtcDateTime + DependencyDeferralDelay,
                    due.Reason, due.WaitingSince ?? _timeProvider.GetUtcNow().UtcDateTime);
                return;
            }

            // Create job if enabled
            if (_enableJobCreation)
            {
                await CreateJobForRuleAsync(rule, state, context, cancellationToken);
            }
            else
            {
                _logger.LogInformation(
                    "[DRY-RUN] Would create job for rule {RuleId} ({RuleName})",
                    ruleId, rule.Name);
            }

            // Reschedule for next execution
            var newNextTime = _calculator.CalculateNextExecution(rule, state, _timeProvider.GetUtcNow().UtcDateTime);
            var newReason = _calculator.GetScheduleReason(rule, state);
            ScheduleRule(ruleId, newNextTime, newReason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing rule {RuleId}", ruleId);

            // It has left the queue, and nothing else would bring it back.
            ScheduleRule(ruleId, _timeProvider.GetUtcNow().UtcDateTime + DependencyDeferralDelay,
                due.Reason, due.WaitingSince);
        }
    }

    /// <summary>
    /// Create a job for a rule
    /// </summary>
    private async Task CreateJobForRuleAsync(
        Rule rule,
        RuleState? state,
        HannibalContext context,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (state?.RecentJob is { State: Job.JobState.DoneFailure } failed)
        {
            /*
             * The rule may try again every minute, for as long as a disk is unplugged.
             * Its last failed job is enough to see that. Those of silent agents have an
             * owner and stay, because the agent may still come back to them.
             */
            await context.Jobs
                .Where(j => j.FromRuleId == rule.Id && j.Id < failed.Id
                            && j.State == Job.JobState.DoneFailure && j.Owner == "")
                .ExecuteDeleteAsync(cancellationToken);
        }

        var job = new Job
        {
            Tag = $"[Scheduler] {rule.Name}",
            UserId = rule.UserId,
            FromRule = rule,
            Operation = rule.Operation,
            Owner = "",
            State = Job.JobState.Ready,
            StartFrom = now,
            // Until then, a job that waits or has failed also holds up the rules that read
            // what it writes. Trying again does not start the day again.
            EndBy = state?.RecentJob is { State: Job.JobState.DoneFailure, Owner: "" } last
                ? last.EndBy
                : now + MaxPrecedence,
            SourceEndpoint = rule.SourceEndpoint,
            DestinationEndpoint = rule.DestinationEndpoint,
            Status = 0
        };

        await context.Jobs.AddAsync(job, cancellationToken);

        // Update or create rule state
        if (state == null)
        {
            state = new RuleState
            {
                Rule = rule,
                ExpiredAfter = now + rule.MaxDestinationAge,
                RecentJob = job
            };
            await context.RuleStates.AddAsync(state, cancellationToken);
        }
        else
        {
            state.ExpiredAfter = now + rule.MaxDestinationAge;
            state.RecentJob = job;
        }

        await context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Created job {JobId} for rule {RuleId} ({RuleName})",
            job.Id, rule.Id, rule.Name);

        // Notify the owner's agents
        await _hannibalHub.NotifyUserAsync(rule.UserId, "NewJobAvailable");
    }

    /// <summary>
    /// Fails the jobs whose agent stopped reporting, because its computer was switched
    /// off or has lost its connection. Without this the rule would never run again: its
    /// next run is planned when a job ends.
    /// </summary>
    private async Task FailSilentJobsAsync(DateTime startedAt, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (now - startedAt < SilentJobTimeout)
        {
            // It was this server that could not be reached. Agents get the time to report.
            return;
        }

        using var scope = _serviceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<HannibalContext>();
        var lastAccepted = now - SilentJobTimeout;
        var silent = context.Jobs.Where(j => j.State == Job.JobState.Executing && j.LastReported < lastAccepted);

        foreach (var job in await silent
                     .Select(j => new { j.Id, j.UserId, j.FromRuleId })
                     .ToListAsync(cancellationToken))
        {
            // Asks again, the agent may have reported in the meantime.
            var failed = await silent.Where(j => j.Id == job.Id).ExecuteUpdateAsync(
                s => s.SetProperty(j => j.State, Job.JobState.DoneFailure), cancellationToken);
            if (failed == 0)
            {
                continue;
            }

            _logger.LogInformation("Job {JobId} failed, its agent does not report any more", job.Id);
            await _hannibalHub.NotifyUserAsync(
                job.UserId, "JobUpdated", job.Id, Job.JobState.DoneFailure.ToString());
            await _hannibalHub.NotifyUserAsync(job.UserId, "NewJobAvailable");
            await PublishEventAsync(new JobCompletedEvent
            {
                JobId = job.Id,
                RuleId = job.FromRuleId,
                FinalState = Job.JobState.DoneFailure
            });
        }
    }

    /// <summary>
    /// Process all pending events from the channel
    /// </summary>
    private async Task ProcessPendingEventsAsync(CancellationToken cancellationToken)
    {
        // Process all available events (non-blocking)
        while (_eventChannel.Reader.TryRead(out var evt))
        {
            try
            {
                await ProcessEventAsync(evt, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing event {EventType}", evt.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Process a single event
    /// </summary>
    private async Task ProcessEventAsync(SchedulerEvent evt, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Processing event {EventType}", evt.GetType().Name);

        switch (evt)
        {
            case JobCompletedEvent jobEvent:
                await HandleJobCompletedAsync(jobEvent, cancellationToken);
                break;

            case RuleChangedEvent ruleEvent:
                await HandleRuleChangedAsync(ruleEvent, cancellationToken);
                break;

            case ManualTriggerEvent triggerEvent:
                await HandleManualTriggerAsync(triggerEvent, cancellationToken);
                break;

            default:
                _logger.LogWarning("Unknown event type: {Type}", evt.GetType().Name);
                break;
        }
    }

    /// <summary>
    /// Handle job completion event
    /// </summary>
    private async Task HandleJobCompletedAsync(JobCompletedEvent evt, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Job {JobId} completed with state {State} for rule {RuleId}",
            evt.JobId, evt.FinalState, evt.RuleId);

        using var scope = _serviceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<HannibalContext>();

        var rule = await context.Rules.FindAsync(new object[] { evt.RuleId }, cancellationToken);
        if (rule == null)
        {
            _logger.LogWarning("Rule {RuleId} not found for completed job {JobId}",
                evt.RuleId, evt.JobId);
            return;
        }

        var state = await context.RuleStates
            .Include(rs => rs.RecentJob)
            .FirstOrDefaultAsync(rs => rs.Rule!.Id == evt.RuleId, cancellationToken);

        // Recalculate next execution time based on completion
        var nextTime = _calculator.CalculateNextExecution(rule, state, _timeProvider.GetUtcNow().UtcDateTime);
        var reason = _calculator.GetScheduleReason(rule, state);

        ScheduleRule(evt.RuleId, nextTime, reason);

        RescheduleDependentRules(evt.RuleId);

        // Wake up if the rule is ready now
        try { _wakeupSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// Looks again at the rules that read what the given rule has written. Those that are
    /// not due, or have to wait for somebody else, go back to the queue.
    /// </summary>
    private void RescheduleDependentRules(int completedRuleId)
    {
        lock (_queueLock)
        {
            foreach (var dependentId in _dependents.GetValueOrDefault(completedRuleId, new HashSet<int>()))
            {
                ScheduleRule(dependentId, _timeProvider.GetUtcNow().UtcDateTime, ScheduleReason.DependencySatisfied,
                    _scheduledRules.GetValueOrDefault(dependentId)?.WaitingSince);
            }
        }
    }

    /// <summary>
    /// Handle rule changed event
    /// </summary>
    private async Task HandleRuleChangedAsync(RuleChangedEvent evt, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Rule {RuleId} {ChangeType}", evt.RuleId, evt.ChangeType);

        if (evt.ChangeType == RuleChangeType.Deleted)
        {
            lock (_queueLock)
            {
                _scheduledRules.Remove(evt.RuleId);
            }
            return;
        }

        using var scope = _serviceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<HannibalContext>();

        var rule = await context.Rules.FindAsync(new object[] { evt.RuleId }, cancellationToken);
        if (rule == null)
        {
            _logger.LogWarning("Rule {RuleId} not found", evt.RuleId);
            return;
        }

        var state = await context.RuleStates
            .Include(rs => rs.RecentJob)
            .FirstOrDefaultAsync(rs => rs.Rule!.Id == evt.RuleId, cancellationToken);

        var nextTime = _calculator.CalculateNextExecution(rule, state, _timeProvider.GetUtcNow().UtcDateTime);
        var reason = evt.ChangeType == RuleChangeType.Created
            ? ScheduleReason.InitialSchedule
            : ScheduleReason.RuleModified;

        ScheduleRule(evt.RuleId, nextTime, reason);

        // Wake up if ready now
        if (nextTime <= _timeProvider.GetUtcNow().UtcDateTime)
        {
            try { _wakeupSignal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Recompute the dependency graph from the database.
    /// </summary>
    private async Task RecomputeDependencyGraphAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<HannibalContext>();

        var rules = await context.Rules
            .Include(r => r.SourceEndpoint)
            .Include(r => r.DestinationEndpoint)
            .ToListAsync(cancellationToken);

        BuildDependencyGraph(rules);
    }

    /// <summary>
    /// Handle manual trigger event
    /// </summary>
    private async Task HandleManualTriggerAsync(ManualTriggerEvent evt, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Manual trigger for rule {RuleId}", evt.RuleId);

        // Schedule immediately
        ScheduleRule(evt.RuleId, _timeProvider.GetUtcNow().UtcDateTime, ScheduleReason.ManualTrigger);

        // Wake up scheduler
        try { _wakeupSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// Get the current dependency graph for diagnostics/UI.
    /// Returns a dictionary of ruleId -> prerequisite ruleIds.
    /// </summary>
    public Dictionary<int, HashSet<int>> GetDependencyGraph()
    {
        lock (_queueLock)
        {
            return _prerequisites.ToDictionary(
                kvp => kvp.Key,
                kvp => new HashSet<int>(kvp.Value));
        }
    }
}
