using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Data;
using Hannibal.Models;
using Hannibal.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Hannibal.IntegrationTests;

/// <summary>
/// plan-e2e-test-harness.md Gate 4 - Scheduler determinism.
///
/// <see cref="RuleScheduler"/> now takes a <see cref="TimeProvider"/> (all
/// seventeen former <c>DateTime.UtcNow</c> reads go through it - the plan text
/// says ten, an earlier count; the current file has seventeen, all replaced).
/// These tests construct a <see cref="RuleScheduler"/> directly - not through
/// <see cref="TestSupport.Api.BackerApiFactory"/> - against a real
/// <see cref="HannibalContext"/> backed by the throwaway PostgreSQL database, a
/// <see cref="Microsoft.Extensions.Time.Testing.FakeTimeProvider"/>, and a
/// <see cref="TestSupport.Api.RecordingHubContext{THub}"/>. This is the
/// "direct-construction" route the plan calls out: <see cref="RuleScheduler"/>
/// only depends on <c>ILogger</c>, <c>IServiceScopeFactory</c>,
/// <c>IHubContext&lt;HannibalHub&gt;</c> and <see cref="ScheduleCalculator"/>,
/// all of which are cheap to build without the whole API host, and it gives
/// real determinism: advance the fake clock, publish an event to force a
/// deterministic pass, poll DB state with a generous bounded ceiling - never a
/// raw <c>Task.Delay</c> as synchronisation.
///
/// A structural note the tests below rely on: <see cref="RuleScheduler"/>'s
/// background loop only ever performs a real (wall-clock) wait when its
/// internal <c>_wakeupSignal.WaitAsync(delay, ct)</c> has nothing to wake it -
/// and that delay is computed from the *fake* clock. Seeding a rule whose next
/// execution is far in fake-clock future means the loop really waits for a
/// minute of *wall* time (<c>SilentJobCheckInterval</c>), longer than any test
/// here, so nothing can possibly run again before this
/// test process asks it to - "no job before the boundary" is therefore a
/// structural guarantee, not a race, once <see cref="SchedulerHarness"/> has
/// finished initializing (observed through the public
/// <see cref="RuleScheduler.GetDependencyGraph"/>).
/// </summary>
[Collection(PostgresCollection.Name)]
public class SchedulerDeterminismTests : ApiIntegrationTestBase
{
    private const string ReportRoute = "/api/hannibal/v1/reportJob";

    public SchedulerDeterminismTests(PostgresFixture fixture) : base(fixture)
    {
    }

    // ------------------------------------------------------------------
    // AC2 - MaxDestinationAge boundary
    // ------------------------------------------------------------------

    /// <summary>
    /// AC2: a rule whose last job completed <c>MaxDestinationAge</c> ago
    /// produces exactly one new job when the fake clock advances past the
    /// boundary - and none before (<c>ScheduleCalculator.cs:46-54</c>).
    /// </summary>
    [SkippableFact]
    public async Task AC2_MaxDestinationAge_Boundary_ProducesExactlyOneJob_AndNoneBefore()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var userId = $"ac2-user-{Guid.NewGuid():N}";
        var maxAge = TimeSpan.FromMinutes(30);
        var t0 = DateTime.UtcNow;

        int ruleId;
        await using (var context = Fixture.CreateContext())
        {
            var (rule, sourceEp, destEp) = _buildRuleWithEndpoints(context, userId, "ac2", maxAge: maxAge);
            context.Rules.Add(rule);
            await context.SaveChangesAsync();

            var oldJob = _buildJob(userId, "ac2-seed", rule, sourceEp, destEp,
                Job.JobState.DoneSuccess, owner: "", lastReported: t0);
            context.Jobs.Add(oldJob);
            context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = oldJob, ExpiredAfter = t0 + maxAge });
            await context.SaveChangesAsync();
            ruleId = rule.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleId)),
                "RuleScheduler never finished initializing the seeded rule");

            // Before the boundary: nextExecute = t0 + maxAge is strictly after
            // "now" = t0. See the class doc comment for why this is a structural
            // guarantee, not a race.
            (await _countJobsForRuleAsync(ruleId)).Should().Be(1,
                "no new job may exist before MaxDestinationAge has elapsed");

            // Cross the boundary and force a deterministic pass instead of sleeping.
            harness.Clock.SetUtcNow(t0 + maxAge + TimeSpan.FromSeconds(1));
            await harness.WakeAsync();

            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleId) == 2,
                "no new job appeared after MaxDestinationAge elapsed on the fake clock");

            await using var final = Fixture.CreateContext();
            var jobs = await final.Jobs.Where(j => j.FromRuleId == ruleId).ToListAsync();
            jobs.Should().HaveCount(2, "exactly one new job, not more, must be created once ready");
            jobs.Should().ContainSingle(j => j.State == Job.JobState.Ready);
        }

        await Fixture.ResetAsync();
    }

    // ------------------------------------------------------------------
    // AC3 - MinRetryTime boundary after DoneFailure
    // ------------------------------------------------------------------

    /// <summary>
    /// AC3: after a <c>DoneFailure</c>, no job is created before
    /// <c>LastReported + MinRetryTime</c> and exactly one after
    /// (<c>ScheduleCalculator.cs:56-62</c>).
    /// </summary>
    [SkippableFact]
    public async Task AC3_MinRetryTime_Boundary_ProducesExactlyOneJob_AndNoneBefore()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var userId = $"ac3-user-{Guid.NewGuid():N}";
        var minRetryTime = TimeSpan.FromMinutes(10);
        var t0 = DateTime.UtcNow;

        int ruleId;
        await using (var context = Fixture.CreateContext())
        {
            var (rule, sourceEp, destEp) = _buildRuleWithEndpoints(context, userId, "ac3", minRetryTime: minRetryTime);
            context.Rules.Add(rule);
            await context.SaveChangesAsync();

            var failedJob = _buildJob(userId, "ac3-seed", rule, sourceEp, destEp,
                Job.JobState.DoneFailure, owner: "", lastReported: t0);
            context.Jobs.Add(failedJob);
            context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = failedJob, ExpiredAfter = t0 });
            await context.SaveChangesAsync();
            ruleId = rule.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleId)),
                "RuleScheduler never finished initializing the seeded rule");

            (await _countJobsForRuleAsync(ruleId)).Should().Be(1,
                "no retry job may exist before MinRetryTime has elapsed since the failure");

            harness.Clock.SetUtcNow(t0 + minRetryTime + TimeSpan.FromSeconds(1));
            await harness.WakeAsync();

            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleId) == 2,
                "no retry job appeared after MinRetryTime elapsed on the fake clock");

            await using var final = Fixture.CreateContext();
            var jobs = await final.Jobs.Where(j => j.FromRuleId == ruleId).ToListAsync();
            jobs.Should().HaveCount(2, "exactly one retry job, not more, must be created once ready");
            jobs.Should().ContainSingle(j => j.State == Job.JobState.Ready);
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// AC3 addendum: a Gate E "terminal" <c>DoneFailure</c> (guard-tripped,
    /// <c>JobStatus.Terminal = true</c>, produced through the real report
    /// endpoint rather than hand-seeded) is scheduled identically to an
    /// ordinary <c>DoneFailure</c>. <see cref="ScheduleCalculator"/> and
    /// <see cref="RuleScheduler"/> only ever look at <c>Job.State</c> and
    /// <c>Job.LastReported</c> - the <c>Terminal</c> flag exists only on the
    /// wire-level <see cref="JobStatus"/> DTO consumed by
    /// <c>HannibalServiceJobs.ReportJobAsync</c>, and is not a persisted
    /// column - so this proves Gate E's terminal marking and Gate 4's clock
    /// seam compose, without needing any Terminal-aware branch here.
    /// </summary>
    [SkippableFact]
    public async Task AC3_TerminalDoneFailure_IsScheduledTheSameAsAnOrdinaryFailure()
    {
        await ArrangeAsync();
        var email = UniqueEmail("ac3-terminal");
        using var client = await CreateAuthenticatedClientAsync(email, "Passw0rd!");
        var userId = await _userIdAsync(email);

        var minRetryTime = TimeSpan.FromMinutes(5);
        int ruleId;
        int jobId;
        await using (var context = Fixture.CreateContext())
        {
            var (rule, sourceEp, destEp) = _buildRuleWithEndpoints(context, userId, "ac3-terminal", minRetryTime: minRetryTime);
            context.Rules.Add(rule);
            await context.SaveChangesAsync();

            var executingJob = _buildJob(userId, "ac3-terminal-seed", rule, sourceEp, destEp,
                Job.JobState.Executing, owner: "guard-agent", lastReported: DateTime.UtcNow);
            context.Jobs.Add(executingJob);
            await context.SaveChangesAsync();
            ruleId = rule.Id;
            jobId = executingJob.Id;
        }

        var report = await client.PostAsJsonAsync(ReportRoute, new JobStatus
        {
            JobId = jobId, Owner = "guard-agent", State = Job.JobState.DoneFailure, Terminal = true
        });
        report.EnsureSuccessStatusCode();

        DateTime lastReported;
        await using (var context = Fixture.CreateContext())
        {
            // Tracked (not AsNoTracking): RuleState.RecentJob needs the actual
            // entity, not just its id - RuleState has no RecentJobId setter.
            var row = await context.Jobs.FirstAsync(j => j.Id == jobId);
            row.State.Should().Be(Job.JobState.DoneFailure, "the guard trip must have recorded a terminal failure");
            lastReported = row.LastReported;

            // The scheduler learns about the terminally-failed job the same
            // way production does: through RuleState.RecentJob.
            context.RuleStates.Add(new RuleState { RuleId = ruleId, RecentJob = row, ExpiredAfter = lastReported });
            await context.SaveChangesAsync();
        }

        await using (var harness = CreateHarness(lastReported))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleId)),
                "RuleScheduler never finished initializing the seeded rule");

            (await _countJobsForRuleAsync(ruleId)).Should().Be(1,
                "no retry job may exist before MinRetryTime has elapsed since the terminal failure");

            harness.Clock.SetUtcNow(lastReported + minRetryTime + TimeSpan.FromSeconds(1));
            await harness.WakeAsync();

            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleId) == 2,
                "no retry job appeared after MinRetryTime elapsed following the terminal failure");
        }

        await Fixture.ResetAsync();
    }

    // ------------------------------------------------------------------
    // AC4 - event path picks up a rule created after the scheduler started
    // ------------------------------------------------------------------

    /// <summary>
    /// AC4: a rule created *after* the scheduler started is picked up via
    /// the event path (<c>RuleScheduler.PublishEventAsync</c>), not only at
    /// <c>InitializeScheduleAsync</c> - the database is empty when the
    /// scheduler starts, so the only way it can ever learn about the rule
    /// is <c>RuleChangedEvent</c>.
    /// </summary>
    [SkippableFact]
    public async Task AC4_RuleCreatedAfterSchedulerStarted_IsPickedUpViaEventPath()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var t0 = DateTime.UtcNow;
        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();

            var userId = $"ac4-user-{Guid.NewGuid():N}";
            int ruleId;
            await using (var context = Fixture.CreateContext())
            {
                var (rule, _, _) = _buildRuleWithEndpoints(context, userId, "ac4");
                context.Rules.Add(rule);
                await context.SaveChangesAsync();
                ruleId = rule.Id;
            }

            await harness.Scheduler.PublishEventAsync(
                new RuleChangedEvent { RuleId = ruleId, ChangeType = RuleChangeType.Created });

            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleId) == 1,
                "a rule created after the scheduler started was never picked up via the event path");

            await using var final = Fixture.CreateContext();
            var jobs = await final.Jobs.Where(j => j.FromRuleId == ruleId).ToListAsync();
            jobs.Should().ContainSingle().Which.State.Should().Be(Job.JobState.Ready);
        }

        await Fixture.ResetAsync();
    }

    // ------------------------------------------------------------------
    // AC5 - no duplicate jobs
    // ------------------------------------------------------------------

    /// <summary>
    /// AC5: no duplicate jobs - the same rule triggered twice back to back
    /// (two <c>ManualTriggerEvent</c>s, which unconditionally reschedule the
    /// rule for "now" regardless of state) yields exactly ONE job row. The
    /// second trigger's re-scheduling is caught by <c>ProcessRuleAsync</c>'s
    /// own double-check against freshly loaded <c>RuleState</c>
    /// (<c>IsReadyToExecute</c>, RuleScheduler.cs:475) once the first job
    /// exists.
    /// </summary>
    [SkippableFact]
    public async Task AC5_RuleTriggeredTwice_YieldsExactlyOneJobRow()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var userId = $"ac5-user-{Guid.NewGuid():N}";
        var t0 = DateTime.UtcNow;

        int ruleId;
        await using (var context = Fixture.CreateContext())
        {
            var (rule, _, _) = _buildRuleWithEndpoints(context, userId, "ac5");
            context.Rules.Add(rule);
            await context.SaveChangesAsync();
            ruleId = rule.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleId)),
                "RuleScheduler never finished initializing the seeded rule");

            await harness.Scheduler.PublishEventAsync(new ManualTriggerEvent { RuleId = ruleId });
            await harness.Scheduler.PublishEventAsync(new ManualTriggerEvent { RuleId = ruleId });

            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleId) >= 1,
                "neither manual trigger ever produced a job");

            // Settle window: the second trigger's redundant re-schedule is
            // resolved by an additional zero-real-wait loop pass (delay <= 0, no
            // semaphore wait involved) - confirm it never sneaks a second job in.
            await _assertJobCountStaysAsync(ruleId, expected: 1, window: TimeSpan.FromMilliseconds(500));
        }

        await Fixture.ResetAsync();
    }

    // ------------------------------------------------------------------
    // AC6 and BAK-100 - rules that read what others write
    // ------------------------------------------------------------------

    /// <summary>
    /// A transfer can run for weeks. After a day the rule that reads its destination gets
    /// a job nevertheless, which no agent gets before the transfer has ended:
    /// <c>RunRuleTests.A_rule_that_reads_what_another_one_is_writing_runs_after_it</c>.
    /// </summary>
    [SkippableFact]
    public async Task RunningUpstreamJob_HoldsBackTheJobOfItsDependant_ForOneDay()
    {
        var t0 = DateTime.UtcNow;
        var (_, ruleCId, _) = await _seedPairAsync(t0, Job.JobState.Executing);

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();

            // Its agent is alive and reports.
            await _updateJobsAsync(j => j.LastReported = t0.AddDays(2));
            harness.Clock.Advance(TimeSpan.FromHours(23));
            await harness.WakeAsync();
            await _assertJobCountStaysAsync(ruleCId, expected: 0, window: TimeSpan.FromMilliseconds(500));

            harness.Clock.Advance(TimeSpan.FromMinutes(61));
            await harness.WakeAsync();
            await WaitUntilAsync(async () => await _countJobsForRuleAsync(ruleCId) == 1, "still held back after a day");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// The third of three rules waits because the second one waits for the first. That
    /// also ends after a day, even if there is a new job of the first one all the time.
    /// </summary>
    [SkippableFact]
    public async Task RuleWhoseWriterWaits_IsHeldBackForOneDay()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var t0 = DateTime.UtcNow;
        int secondId, thirdId;
        await using (var context = Fixture.CreateContext())
        {
            var storages = Enumerable.Range(0, 4).Select(_ => _addStorage(context, "long-user")).ToArray();
            var first = _addRule(context, "long-user", (storages[0], "data"), (storages[1], "data"));
            var second = _addRule(context, "long-user", (storages[1], "data"), (storages[2], "data"));
            var third = _addRule(context, "long-user", (storages[2], "data"), (storages[3], "data"));
            var running = _buildJob("long-user", "running", first, first.SourceEndpoint, first.DestinationEndpoint,
                Job.JobState.Executing, owner: "busy-agent", lastReported: t0.AddDays(5));
            context.Jobs.Add(running);
            context.RuleStates.Add(new RuleState { Rule = first, RecentJob = running, ExpiredAfter = t0 });
            await context.SaveChangesAsync();
            (secondId, thirdId) = (second.Id, third.Id);
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            foreach (var hours in new[] { 12, 11 })
            {
                await _assertJobCountStaysAsync(secondId, expected: 0, window: TimeSpan.FromMilliseconds(300));
                await _assertJobCountStaysAsync(thirdId, expected: 0, window: TimeSpan.FromMilliseconds(300));
                harness.Clock.Advance(TimeSpan.FromHours(hours));
                await harness.WakeAsync();
            }

            await _assertJobCountStaysAsync(thirdId, expected: 0, window: TimeSpan.FromMilliseconds(300));
            harness.Clock.Advance(TimeSpan.FromMinutes(61));
            await harness.WakeAsync();
            await WaitUntilAsync(async () => await _countJobsForRuleAsync(secondId) == 1, "the second rule still waits");
            await WaitUntilAsync(async () => await _countJobsForRuleAsync(thirdId) == 1, "the third rule still waits");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// A rule leaves the queue before its job is created. If the database fails just
    /// then, it has to come back.
    /// </summary>
    [SkippableFact]
    public async Task RuleWhoseJobCannotBeCreated_IsTriedAgain()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var t0 = DateTime.UtcNow;
        int ruleId;
        await using (var context = Fixture.CreateContext())
        {
            var (rule, _, _) = _buildRuleWithEndpoints(context, "error-user", "error");
            context.Rules.Add(rule);
            await context.SaveChangesAsync();
            ruleId = rule.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            harness.JobInserts.Fail = true;
            await harness.StartAsync();
            await WaitUntilAsync(() => Task.FromResult(harness.JobInserts.Failed > 0), "no job was ever tried");

            harness.JobInserts.Fail = false;
            await WaitUntilAsync(async () =>
            {
                // Each time: the scheduler may read the clock only after the first advance.
                harness.Clock.Advance(TimeSpan.FromSeconds(31));
                await harness.WakeAsync();
                return await _countJobsForRuleAsync(ruleId) == 1;
            }, "the rule was lost");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// A job that waits for a computer that is switched off blocks for one day from its
    /// creation. A failed attempt in between does not start the day again. The same goes
    /// for a job that has failed for good, until its rule succeeds: what it should have
    /// written may be incomplete.
    /// </summary>
    [SkippableTheory]
    [InlineData(Job.JobState.Ready)]
    [InlineData(Job.JobState.DoneFailure)]
    public async Task WaitingUpstreamJob_BlocksItsDependant_ForOneDay_AlsoAfterAFailedAttempt(Job.JobState afterFailure)
    {
        var t0 = DateTime.UtcNow;
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        int ruleAId, ruleCId;
        await using (var context = Fixture.CreateContext())
        {
            var (ruleA, ruleC) = _buildDependentRulePair(context, "waiting-user", "waiting", TimeSpan.FromDays(7));
            ruleA.MinRetryTime = TimeSpan.FromDays(7);
            context.Rules.AddRange(ruleA, ruleC);
            await context.SaveChangesAsync();
            (ruleAId, ruleCId) = (ruleA.Id, ruleC.Id);
        }

        await using (var harness = CreateHarness(t0))
        {
            // Both are due. The job is the one that the scheduler itself creates.
            await harness.StartAsync();
            await WaitUntilAsync(async () => await _countJobsForRuleAsync(ruleAId) == 1, "the writer got no job");
            // The dependant starts to wait now, not only after the clock has moved.
            await _assertJobCountStaysAsync(ruleCId, expected: 0, window: TimeSpan.FromMilliseconds(500));

            harness.Clock.Advance(TimeSpan.FromHours(23));
            await _updateJobsAsync(j => (j.State, j.LastReported) = (afterFailure, t0.AddHours(23)));
            await harness.Scheduler.PublishEventAsync(new JobCompletedEvent
            {
                RuleId = ruleAId, FinalState = Job.JobState.DoneFailure
            });
            await _assertJobCountStaysAsync(ruleCId, expected: 0, window: TimeSpan.FromMilliseconds(500));

            harness.Clock.Advance(TimeSpan.FromMinutes(61));
            await harness.WakeAsync();
            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleCId) == 1, "the waiting job blocks for more than a day");
            (await _countJobsForRuleAsync(ruleAId)).Should().Be(1);
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// The first failure is more than a day ago. Neither the last failed job nor its
    /// repetition may hold up the dependant for another day, or an hourly rule would run
    /// once a day only.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARuleThatFailsForDays_DoesNotHoldUpItsDependantEveryDay(bool isRepeated)
    {
        var t0 = DateTime.UtcNow;
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        int ruleAId, ruleCId;
        DateTime endBy;
        await using (var context = Fixture.CreateContext())
        {
            var (ruleA, ruleC) = _buildDependentRulePair(context, "days-user", "days", TimeSpan.FromDays(7));
            ruleA.MinRetryTime = isRepeated ? TimeSpan.FromMinutes(1) : TimeSpan.FromDays(7);
            context.Rules.AddRange(ruleA, ruleC);
            var failed = _buildJob("days-user", "days", ruleA, ruleA.SourceEndpoint, ruleA.DestinationEndpoint,
                Job.JobState.DoneFailure, owner: "", lastReported: t0.AddHours(-25));
            context.Jobs.Add(failed);
            context.RuleStates.Add(new RuleState { Rule = ruleA, RecentJob = failed, ExpiredAfter = t0 });
            await context.SaveChangesAsync();
            (ruleAId, ruleCId, endBy) = (ruleA.Id, ruleC.Id, failed.EndBy);
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(async () => await _countJobsForRuleAsync(ruleCId) == 1, "the failed rule holds it up");
            (await _countJobsForRuleAsync(ruleAId)).Should().Be(isRepeated ? 2 : 1);
            await using var context = Fixture.CreateContext();
            (await context.Jobs.Where(j => j.FromRuleId == ruleAId).Select(j => j.EndBy).ToListAsync())
                .Should().OnlyContain(e => (e - endBy).Duration() < TimeSpan.FromSeconds(1));
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// The network was down while two folders were copied to each other. Both have to try
    /// again, one after the other.
    /// </summary>
    [SkippableFact]
    public async Task RulesInACycle_ThatBothFailed_TryAgain()
    {
        var t0 = DateTime.UtcNow;
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        await using (var context = Fixture.CreateContext())
        {
            var (a, b) = (_addStorage(context, "both-user"), _addStorage(context, "both-user"));
            foreach (var rule in new[]
                     {
                         _addRule(context, "both-user", (a, "data"), (b, "data")),
                         _addRule(context, "both-user", (b, "data"), (a, "data"))
                     })
            {
                rule.MinRetryTime = TimeSpan.FromMinutes(5);
                var failed = _buildJob("both-user", "both", rule, rule.SourceEndpoint, rule.DestinationEndpoint,
                    Job.JobState.DoneFailure, owner: "", lastReported: t0.AddHours(-1));
                context.Jobs.Add(failed);
                context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = failed, ExpiredAfter = t0 });
            }

            await context.SaveChangesAsync();
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await using var context = Fixture.CreateContext();
            var repeated = context.Jobs.Where(j => j.Tag != "both");
            await WaitUntilAsync(async () => await repeated.CountAsync() == 1, "neither tries again");

            await _updateJobsAsync(j => j.State = Job.JobState.DoneSuccess, await repeated.Select(j => j.FromRuleId).SingleAsync());
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await harness.WakeAsync();
            await WaitUntilAsync(async () => await repeated.CountAsync() == 2, "the other one does not try again");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// A rule whose source is missing fails again and again. Of these jobs only the last
    /// one stays, or the list would grow by one each minute. A silent agent may still come
    /// back to its job.
    /// </summary>
    [SkippableFact]
    public async Task ARuleThatKeepsFailing_KeepsOnlyItsLastFailedJob()
    {
        var t0 = DateTime.UtcNow;
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        await using (var context = Fixture.CreateContext())
        {
            var (rule, other) = _buildDependentRulePair(context, "failing-user", "failing", TimeSpan.FromDays(7));
            rule.MinRetryTime = TimeSpan.FromMinutes(1);
            context.Rules.AddRange(rule, other);

            Job Add(Rule of, string tag, Job.JobState state, string owner = "")
            {
                var job = _buildJob("failing-user", tag, of, of.SourceEndpoint, of.DestinationEndpoint,
                    state, owner, lastReported: t0.AddHours(-1));
                context.Jobs.Add(job);
                context.SaveChanges();
                return job;
            }

            Add(rule, "success", Job.JobState.DoneSuccess);
            Add(rule, "failed-1", Job.JobState.DoneFailure);
            Add(rule, "silent", Job.JobState.DoneFailure, owner: "silent-agent");
            Add(rule, "failed-2", Job.JobState.DoneFailure);
            Add(other, "of-another-rule", Job.JobState.DoneFailure);
            var last = Add(rule, "failed-3", Job.JobState.DoneFailure);
            context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = last, ExpiredAfter = t0 });
            await context.SaveChangesAsync();
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await using var context = Fixture.CreateContext();
            await WaitUntilAsync(
                async () => await context.Jobs.AnyAsync(j => j.Tag.StartsWith("[Scheduler]")),
                "the rule did not try again");
            (await context.Jobs.Where(j => !j.Tag.StartsWith("[Scheduler]")).Select(j => j.Tag).ToListAsync())
                .Should().BeEquivalentTo("success", "silent", "of-another-rule", "failed-3");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// "Run now" creates the job at once, whatever the writer does. Agents get it when
    /// nobody writes any more. Another event at the same moment must not turn it into an
    /// ordinary run: both are published before the scheduler starts, so it reads them in
    /// this order in one go.
    /// </summary>
    [SkippableTheory]
    [InlineData(Job.JobState.Ready)]
    [InlineData(Job.JobState.Executing)]
    public async Task RunNow_CreatesTheJobAtOnce(Job.JobState upstream)
    {
        var t0 = DateTime.UtcNow;
        var (ruleAId, ruleCId, jobAId) = await _seedPairAsync(t0, upstream);

        await using (var harness = CreateHarness(t0))
        {
            await harness.Scheduler.PublishEventAsync(new ManualTriggerEvent { RuleId = ruleCId });
            await harness.Scheduler.PublishEventAsync(new JobCompletedEvent
            {
                JobId = jobAId, RuleId = ruleAId, FinalState = Job.JobState.DoneFailure
            });
            await harness.StartAsync();

            await WaitUntilAsync(async () => await _countJobsForRuleAsync(ruleCId) == 1, "\"Run now\" had no effect");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// The scheduler looks at the jobs themselves. An agent can take up a job again that
    /// was failed for its silence, and a failed job goes back to waiting.
    /// </summary>
    [SkippableTheory]
    [InlineData(Job.JobState.Executing)]
    [InlineData(Job.JobState.Ready)]
    public async Task UpstreamJobThatBecomesActiveAgain_BlocksItsDependant(Job.JobState active)
    {
        var t0 = DateTime.UtcNow;
        var (ruleAId, ruleCId, _) = await _seedPairAsync(t0, Job.JobState.DoneFailure, dependantIsDue: false);

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleCId)),
                "RuleScheduler never finished initializing");

            await _updateJobsAsync(
                j => (j.State, j.LastReported) = (active, t0.AddHours(1)), ruleAId);
            harness.Clock.Advance(TimeSpan.FromHours(1));
            await harness.WakeAsync();
            await _assertJobCountStaysAsync(ruleCId, expected: 1, window: TimeSpan.FromSeconds(1));

            await _updateJobsAsync(j => j.State = Job.JobState.DoneSuccess, ruleAId);
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await harness.WakeAsync();
            await WaitUntilAsync(async () => await _countJobsForRuleAsync(ruleCId) == 2, "the rule was never freed");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// Three rules in a row are due at the same moment, the last one first in the
    /// database. Each gets its job when the one before it is done, and the third does
    /// not start while the second still waits for the first.
    /// </summary>
    [SkippableFact]
    public async Task RulesDueTogether_StartWriterFirst()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var t0 = DateTime.UtcNow;
        var ids = new int[3];
        await using (var context = Fixture.CreateContext())
        {
            var storages = Enumerable.Range(0, 4).Select(_ => _addStorage(context, "chain-user")).ToArray();
            for (var i = 2; i >= 0; i--)
            {
                var rule = _addRule(context, "chain-user", (storages[i], "data"), (storages[i + 1], "/data/"));
                await context.SaveChangesAsync();
                ids[i] = rule.Id;
            }
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();

            for (var i = 0; i < 3; i++)
            {
                var ruleId = ids[i];
                await WaitUntilAsync(async () => await _countJobsForRuleAsync(ruleId) == 1, $"rule {i} got no job");

                // Also after the 30 seconds after which waiting rules are looked at again.
                harness.Clock.Advance(TimeSpan.FromSeconds(31));
                await harness.WakeAsync();
                for (var later = i + 1; later < 3; later++)
                {
                    await _assertJobCountStaysAsync(ids[later], expected: 0, window: TimeSpan.FromMilliseconds(500));
                }

                var now = harness.Clock.GetUtcNow().UtcDateTime;
                await _updateJobsAsync(
                    j => (j.State, j.LastReported) = (Job.JobState.DoneSuccess, now),
                    ruleId);
                await harness.Scheduler.PublishEventAsync(new JobCompletedEvent
                {
                    RuleId = ruleId, FinalState = Job.JobState.DoneSuccess
                });
            }
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// Two rules that copy in both directions must not wait for each other: while a third
    /// one writes to the source of the first, the second runs.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RulesInACycle_DoNotWaitForEachOther(bool backComesFirst)
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var t0 = DateTime.UtcNow;
        int thereId, backId;
        await using (var context = Fixture.CreateContext())
        {
            var (outside, a, b) = (_addStorage(context, "cycle-user"), _addStorage(context, "cycle-user"),
                _addStorage(context, "cycle-user"));
            Rule there = null!, back = null!;
            foreach (var isBack in new[] { backComesFirst, !backComesFirst })
            {
                if (isBack) back = _addRule(context, "cycle-user", (b, "data"), (a, "data/back"));
                else there = _addRule(context, "cycle-user", (a, "data"), (b, "data"));
                await context.SaveChangesAsync();
            }

            var feeder = _addRule(context, "cycle-user", (outside, ""), (a, "data/new"));
            context.Jobs.Add(_buildJob("cycle-user", "feeder", feeder, feeder.SourceEndpoint, feeder.DestinationEndpoint,
                Job.JobState.Executing, owner: "busy-agent", lastReported: t0));
            await context.SaveChangesAsync();
            (thereId, backId) = (there.Id, back.Id);
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(backId) == 1, "the cycle blocks itself");
            await _assertJobCountStaysAsync(thereId, expected: 0, window: TimeSpan.FromMilliseconds(300));
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// An endpoint can change without any event, for example by an import. Both ways
    /// count: a rule that now reads what another one writes, and one that no longer does.
    /// </summary>
    [SkippableTheory]
    [InlineData("elsewhere", "data", true)]
    [InlineData("data", "elsewhere", false)]
    public async Task ChangedEndpoint_ChangesWhoWaitsForWhom(string before, string after, bool waits)
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var t0 = DateTime.UtcNow;
        int readerId;
        await using (var context = Fixture.CreateContext())
        {
            var (a, b, c) = (_addStorage(context, "move-user"), _addStorage(context, "move-user"),
                _addStorage(context, "move-user"));
            var writer = _addRule(context, "move-user", (a, "data"), (b, "data"));
            var writing = _buildJob("move-user", "writer", writer, writer.SourceEndpoint, writer.DestinationEndpoint,
                Job.JobState.Executing, owner: "busy-agent", lastReported: t0);
            var reader = _addRule(context, "move-user", (b, before), (c, "data"));
            var last = _buildJob("move-user", "reader", reader, reader.SourceEndpoint, reader.DestinationEndpoint,
                Job.JobState.DoneSuccess, owner: "", lastReported: t0);
            context.Jobs.AddRange(writing, last);
            context.RuleStates.AddRange(
                new RuleState { Rule = writer, RecentJob = writing, ExpiredAfter = t0 },
                new RuleState { Rule = reader, RecentJob = last, ExpiredAfter = t0 });
            await context.SaveChangesAsync();
            readerId = reader.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(readerId)),
                "RuleScheduler never finished initializing");

            await using (var context = Fixture.CreateContext())
            {
                await context.Endpoints.Where(e => e.Path == before && e.Storage.UserId == "move-user"
                                                   && context.Rules.Any(r => r.Id == readerId && r.SourceEndpointId == e.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.Path, after));
            }

            await _updateJobsAsync(
                j => (j.LastReported, j.EndBy) = (t0.AddDays(2), t0.AddDays(3)),
                exceptRuleId: readerId);
            harness.Clock.Advance(TimeSpan.FromDays(2));
            await harness.WakeAsync();

            if (waits)
            {
                await _assertJobCountStaysAsync(readerId, expected: 1, window: TimeSpan.FromSeconds(1));
            }
            else
            {
                await WaitUntilAsync(
                    async () => await _countJobsForRuleAsync(readerId) == 2, "the rule still waits for the old folder");
            }
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// Rule C reads what rule A writes. A's most recent job is in the given state, and C
    /// has either never run or has just done so.
    /// </summary>
    private async Task<(int RuleAId, int RuleCId, int JobAId)> _seedPairAsync(
        DateTime t0, Job.JobState upstream, bool dependantIsDue = true)
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        await using var context = Fixture.CreateContext();
        var (ruleA, ruleC) = _buildDependentRulePair(context, "pair-user", "pair", TimeSpan.FromMinutes(30));
        ruleA.MinRetryTime = TimeSpan.FromDays(30);
        context.Rules.AddRange(ruleA, ruleC);

        var jobA = _buildJob("pair-user", "pair-upstream", ruleA, ruleA.SourceEndpoint, ruleA.DestinationEndpoint,
            upstream, owner: upstream == Job.JobState.Executing ? "busy-agent" : "", lastReported: t0);
        context.Jobs.Add(jobA);
        context.RuleStates.Add(new RuleState { Rule = ruleA, RecentJob = jobA, ExpiredAfter = t0 });

        if (!dependantIsDue)
        {
            var jobC = _buildJob("pair-user", "pair-dependant", ruleC, ruleC.SourceEndpoint, ruleC.DestinationEndpoint,
                Job.JobState.DoneSuccess, owner: "", lastReported: t0);
            context.Jobs.Add(jobC);
            context.RuleStates.Add(new RuleState { Rule = ruleC, RecentJob = jobC, ExpiredAfter = t0 });
        }

        await context.SaveChangesAsync();
        return (ruleA.Id, ruleC.Id, jobA.Id);
    }

    private async Task _updateJobsAsync(Action<Job> change, int? onlyRuleId = null, int? exceptRuleId = null)
    {
        await using var context = Fixture.CreateContext();
        var jobs = await context.Jobs
            .Where(j => (onlyRuleId == null || j.FromRuleId == onlyRuleId)
                        && (exceptRuleId == null || j.FromRuleId != exceptRuleId))
            .ToListAsync();
        jobs.ForEach(change);
        await context.SaveChangesAsync();
    }

    private static Storage _addStorage(HannibalContext context, string userId)
    {
        var storage = new Storage
        {
            UserId = userId, Technology = "local", UriSchema = $"s-{Guid.NewGuid():N}", IsActive = true
        };
        context.Storages.Add(storage);
        return storage;
    }

    private static Rule _addRule(
        HannibalContext context, string userId, (Storage Storage, string Path) source, (Storage Storage, string Path) destination)
    {
        Endpoint EndpointOf((Storage Storage, string Path) at) => new()
        {
            Name = $"ep-{Guid.NewGuid():N}", UserId = userId, Storage = at.Storage, Path = at.Path, IsActive = true
        };

        var rule = new Rule
        {
            Name = $"rule-{Guid.NewGuid():N}", UserId = userId, Operation = Rule.RuleOperation.Copy,
            SourceEndpoint = EndpointOf(source), DestinationEndpoint = EndpointOf(destination),
            MaxDestinationAge = TimeSpan.FromDays(1), MinRetryTime = TimeSpan.FromMinutes(10)
        };
        context.Rules.Add(rule);
        return rule;
    }

    /// <summary>
    /// AC6 (dependency-satisfied half): a dependent rule schedules - and
    /// gets a job - once its prerequisite's job completes
    /// (<c>RescheduleDependentRules</c>, reached from
    /// <c>HandleJobCompletedAsync</c>).
    /// </summary>
    [SkippableFact]
    public async Task AC6_DependencySatisfied_DependentRuleSchedulesAfterPrerequisiteCompletes()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var userId = $"ac6b-user-{Guid.NewGuid():N}";
        var maxAge = TimeSpan.FromMinutes(30);
        var t0 = DateTime.UtcNow;

        int ruleAId, ruleCId, jobAId;
        await using (var context = Fixture.CreateContext())
        {
            var (ruleA, ruleC) = _buildDependentRulePair(context, userId, "ac6b", maxAge);
            context.Rules.AddRange(ruleA, ruleC);
            await context.SaveChangesAsync();

            var jobA = _buildJob(userId, "ac6b-upstream", ruleA, ruleA.SourceEndpoint, ruleA.DestinationEndpoint,
                Job.JobState.Executing, owner: "busy-agent", lastReported: t0);
            context.Jobs.Add(jobA);
            context.RuleStates.Add(new RuleState { Rule = ruleA, RecentJob = jobA, ExpiredAfter = t0 + maxAge });
            await context.SaveChangesAsync();
            ruleAId = ruleA.Id;
            ruleCId = ruleC.Id;
            jobAId = jobA.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleCId)
                                       && harness.Scheduler.GetDependencyGraph()[ruleCId].Contains(ruleAId)),
                "RuleScheduler never built the A->C dependency");

            // Confirm C really is deferred first, so "schedules after completion"
            // is a meaningful claim and not something that would have happened
            // anyway.
            await _assertJobCountStaysAsync(ruleCId, expected: 0, window: TimeSpan.FromMilliseconds(500));

            await _updateJobsAsync(j => j.State = Job.JobState.DoneSuccess, ruleAId);
            await harness.Scheduler.PublishEventAsync(new JobCompletedEvent
            {
                JobId = jobAId, RuleId = ruleAId, FinalState = Job.JobState.DoneSuccess
            });

            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleCId) == 1,
                "the dependent rule was never scheduled after its prerequisite's job completed");

            await using var final = Fixture.CreateContext();
            var jobs = await final.Jobs.Where(j => j.FromRuleId == ruleCId).ToListAsync();
            jobs.Should().ContainSingle().Which.State.Should().Be(Job.JobState.Ready);
        }

        await Fixture.ResetAsync();
    }

    // ------------------------------------------------------------------
    // BAK-99 - an agent that disappears during a job
    // ------------------------------------------------------------------

    /// <summary>
    /// Nobody asks for a job here, the scheduler alone has to notice: the job
    /// fails, the rule waiting for it runs, and the rule itself is retried after
    /// its MinRetryTime. The last report is old from the start, as after an outage
    /// of the server: agents get the usual time to come back.
    /// </summary>
    [SkippableFact]
    public async Task SilentJob_Fails_FreesItsDependant_AndIsRetriedAfterMinRetryTime()
    {
        Fixture.SkipIfUnavailable();
        await Fixture.ResetAsync();

        var userId = $"silent-user-{Guid.NewGuid():N}";
        var t0 = DateTime.UtcNow;

        int ruleAId, ruleCId;
        await using (var context = Fixture.CreateContext())
        {
            var (ruleA, ruleC) = _buildDependentRulePair(context, userId, "silent", TimeSpan.FromDays(1));
            ruleA.MinRetryTime = TimeSpan.FromMinutes(10);
            context.Rules.AddRange(ruleA, ruleC);
            var jobA = _buildJob(userId, "silent-upstream", ruleA, ruleA.SourceEndpoint, ruleA.DestinationEndpoint,
                Job.JobState.Executing, owner: "switched-off", lastReported: t0.AddMinutes(-3));
            context.Jobs.Add(jobA);
            context.RuleStates.Add(new RuleState { Rule = ruleA, RecentJob = jobA, ExpiredAfter = t0 });
            await context.SaveChangesAsync();
            ruleAId = ruleA.Id;
            ruleCId = ruleC.Id;
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            // The time to come back counts from the start of the loop, which runs in the background.
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleCId)),
                "the scheduler did not start");

            harness.Clock.Advance(TimeSpan.FromSeconds(110));
            await harness.WakeAsync();
            await _assertStatesStayAsync(ruleAId, Job.JobState.Executing);
            (await _countJobsForRuleAsync(ruleCId)).Should().Be(0);

            harness.Clock.Advance(TimeSpan.FromSeconds(20));
            await harness.WakeAsync();
            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleCId) == 1, "the waiting rule was never freed");
            await _assertStatesStayAsync(ruleAId, Job.JobState.DoneFailure);

            harness.Clock.Advance(TimeSpan.FromMinutes(5));
            await harness.WakeAsync();
            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleAId) == 2, "the failed rule was never retried");
            await _assertStatesStayAsync(ruleAId, Job.JobState.DoneFailure, Job.JobState.Ready);
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// The writer's computer was switched off during its job. That holds up a Copy no longer,
    /// but a Sync until the writer has succeeded, however long that takes.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SilentJob_HoldsBackASync_ForLongerThanADay(bool hasWaitingJob)
    {
        var t0 = DateTime.UtcNow;
        var (ruleAId, ruleCId, _) = await _seedPairAsync(t0, Job.JobState.Executing);
        await using (var context = Fixture.CreateContext())
        {
            var ruleC = await context.Rules.Include(r => r.SourceEndpoint).Include(r => r.DestinationEndpoint)
                .SingleAsync(r => r.Id == ruleCId);
            ruleC.Operation = Rule.RuleOperation.Sync;
            if (hasWaitingJob)
            {
                var jobC = _buildJob("pair-user", "waiting", ruleC, ruleC.SourceEndpoint, ruleC.DestinationEndpoint,
                    Job.JobState.Ready, owner: "", lastReported: t0);
                context.RuleStates.Add(new RuleState { Rule = ruleC, RecentJob = jobC, ExpiredAfter = t0 });
            }

            await context.SaveChangesAsync();
        }

        await using (var harness = CreateHarness(t0))
        {
            await harness.StartAsync();
            await WaitUntilAsync(
                () => Task.FromResult(harness.Scheduler.GetDependencyGraph().ContainsKey(ruleCId)),
                "the scheduler did not start");

            harness.Clock.Advance(TimeSpan.FromSeconds(130));
            await harness.WakeAsync();
            await _waitForStateAsync(ruleAId, Job.JobState.DoneFailure);

            for (var day = 0; day < 3; day++)
            {
                await _assertJobCountStaysAsync(ruleCId, 0, TimeSpan.FromMilliseconds(300));
                harness.Clock.Advance(TimeSpan.FromHours(23));
                await harness.WakeAsync();
            }

            await using (var context = Fixture.CreateContext())
            {
                (await context.Rules.Where(r => r.Id == ruleAId).ExecuteUpdateAsync(
                    s => s.SetProperty(r => r.IncompleteSince, (DateTime?)null))).Should().Be(1);
            }

            harness.Clock.Advance(TimeSpan.FromSeconds(31));
            await harness.WakeAsync();
            await WaitUntilAsync(
                async () => await _countJobsForRuleAsync(ruleCId) == 1, "the Sync was never released");
        }

        await Fixture.ResetAsync();
    }

    private Task _waitForStateAsync(int ruleId, Job.JobState state) => WaitUntilAsync(async () =>
    {
        await using var context = Fixture.CreateContext();
        return await context.Jobs.AnyAsync(j => j.FromRuleId == ruleId && j.State == state);
    }, $"rule {ruleId} never had a job in the state {state}");

    private async Task _assertStatesStayAsync(int ruleId, params Job.JobState[] expected)
    {
        for (var end = DateTime.UtcNow.AddMilliseconds(500); DateTime.UtcNow < end; await Task.Delay(25))
        {
            await using var context = Fixture.CreateContext();
            (await context.Jobs.Where(j => j.FromRuleId == ruleId).OrderBy(j => j.Id).Select(j => j.State)
                .ToListAsync()).Should().Equal(expected);
        }
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    /// <summary>
    /// Direct-construction harness for <see cref="RuleScheduler"/>: a real
    /// <see cref="HannibalContext"/> DI container against the throwaway
    /// database (via its own <see cref="IServiceScopeFactory"/>, exactly the
    /// dependency shape <see cref="RuleScheduler"/> asks for), a
    /// <see cref="RecordingHubContext{THub}"/> in place of SignalR, and a
    /// <see cref="FakeTimeProvider"/> in place of <see cref="TimeProvider.System"/>.
    /// No <see cref="TestSupport.Api.BackerApiFactory"/> involved - this is
    /// the "direct construction" route, chosen because it gives real
    /// determinism (advance the fake clock, force a pass, no background
    /// timing) without the cost of hosting the whole API.
    /// </summary>
    private sealed class SchedulerHarness : IAsyncDisposable
    {
        public RuleScheduler Scheduler { get; }
        public FakeTimeProvider Clock { get; }
        public FailingJobInserts JobInserts { get; } = new();

        private readonly ServiceProvider _provider;
        private readonly CancellationTokenSource _cts = new();

        public SchedulerHarness(string connectionString, DateTime initialTime)
        {
            var services = new ServiceCollection();
            services.AddLogging(); // HannibalContext takes an ILogger<HannibalContext>
            services.AddDbContext<HannibalContext>(o => o.UseNpgsql(connectionString).AddInterceptors(JobInserts));
            _provider = services.BuildServiceProvider();

            Clock = new FakeTimeProvider(new DateTimeOffset(initialTime, TimeSpan.Zero));

            var calculator = new ScheduleCalculator(NullLogger<ScheduleCalculator>.Instance);
            var hub = new RecordingHubContext<Hannibal.HannibalHub>();

            Scheduler = new RuleScheduler(
                NullLogger<RuleScheduler>.Instance,
                _provider.GetRequiredService<IServiceScopeFactory>(),
                hub,
                calculator,
                Clock);
            Scheduler.SetJobCreationEnabled(true);
        }

        public Task StartAsync() => Scheduler.StartAsync(_cts.Token);

        /// <summary>Wakes the background loop's semaphore without waiting on a real timer - a no-op event.</summary>
        public Task WakeAsync() => Scheduler.PublishEventAsync(
            new RuleChangedEvent { RuleId = 0, ChangeType = RuleChangeType.Deleted });

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                await Scheduler.StopAsync(CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // Expected: StopAsync cancels the loop's own token.
            }

            await _provider.DisposeAsync();
            _cts.Dispose();
        }
    }

    /// <summary>On request, the database refuses new jobs.</summary>
    private sealed class FailingJobInserts : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public volatile bool Fail;
        public volatile int Failed;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Fail && eventData.Context!.ChangeTracker.Entries<Job>().Any(e => e.State == EntityState.Added))
            {
                Failed++;
                throw new InvalidOperationException("The database cannot be reached.");
            }

            return ValueTask.FromResult(result);
        }
    }

    private SchedulerHarness CreateHarness(DateTime initialTime) => new(Fixture.ConnectionString, initialTime);

    // ------------------------------------------------------------------
    // Polling helpers - never a raw Task.Delay as synchronisation; a
    // condition polled with a generous, bounded ceiling.
    // ------------------------------------------------------------------

    /// <summary>A ceiling on a condition, not a sleep: returns as soon as it holds.</summary>
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));

        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException(because);
    }

    /// <summary>
    /// Repeatedly asserts a count stays at <paramref name="expected"/> for
    /// the given bounded window, failing immediately (not just at the end)
    /// if a violation appears. Used for negative-space assertions ("nothing
    /// more happens") which cannot be expressed as "wait for a condition to
    /// become true".
    /// </summary>
    private async Task _assertJobCountStaysAsync(int ruleId, int expected, TimeSpan window)
    {
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            (await _countJobsForRuleAsync(ruleId)).Should().Be(expected,
                "no job may be created outside of the window this test is pinning");
            await Task.Delay(25);
        }
    }

    private async Task<int> _countJobsForRuleAsync(int ruleId)
    {
        await using var context = Fixture.CreateContext();
        return await context.Jobs.CountAsync(j => j.FromRuleId == ruleId);
    }

    private async Task<string> _userIdAsync(string email)
    {
        using var scope = Api.Services.CreateScope();
        var userManager = scope.ServiceProvider
            .GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.AspNetCore.Identity.IdentityUser>>();
        var user = await userManager.FindByEmailAsync(email);
        user.Should().NotBeNull();
        return user!.Id;
    }

    // ------------------------------------------------------------------
    // Seed helpers
    // ------------------------------------------------------------------

    private static (Rule rule, Endpoint sourceEndpoint, Endpoint destinationEndpoint) _buildRuleWithEndpoints(
        HannibalContext context, string userId, string prefix,
        TimeSpan? maxAge = null, TimeSpan? minRetryTime = null)
    {
        var source = new Storage
        {
            UserId = userId, Technology = "local", UriSchema = $"{prefix}-src-{Guid.NewGuid():N}", IsActive = true
        };
        var destination = new Storage
        {
            UserId = userId, Technology = "smb", UriSchema = $"{prefix}-dst-{Guid.NewGuid():N}", IsActive = true
        };
        context.Storages.AddRange(source, destination);

        var sourceEndpoint = new Endpoint
        {
            Name = $"{prefix}-src-ep-{Guid.NewGuid():N}", UserId = userId, Storage = source,
            Path = "/source", IsActive = true
        };
        var destinationEndpoint = new Endpoint
        {
            Name = $"{prefix}-dst-ep-{Guid.NewGuid():N}", UserId = userId, Storage = destination,
            Path = "/destination", IsActive = true
        };
        context.Endpoints.AddRange(sourceEndpoint, destinationEndpoint);

        var rule = new Rule
        {
            Name = $"{prefix}-rule-{Guid.NewGuid():N}", Comment = "", UserId = userId,
            SourceEndpoint = sourceEndpoint, DestinationEndpoint = destinationEndpoint,
            Operation = Rule.RuleOperation.Copy,
            MaxDestinationAge = maxAge ?? TimeSpan.Zero,
            MinRetryTime = minRetryTime ?? TimeSpan.Zero
        };

        return (rule, sourceEndpoint, destinationEndpoint);
    }

    /// <summary>
    /// Rule A writes to a shared path; Rule C reads from that exact path - the
    /// "same path" overlap scenario from <c>DependencyGraphTests</c>, so C
    /// depends on A.
    /// </summary>
    private static (Rule ruleA, Rule ruleC) _buildDependentRulePair(
        HannibalContext context, string userId, string prefix, TimeSpan maxAge)
    {
        var alpha = new Storage { UserId = userId, Technology = "local", UriSchema = $"{prefix}-alpha-{Guid.NewGuid():N}", IsActive = true };
        var mid = new Storage { UserId = userId, Technology = "local", UriSchema = $"{prefix}-mid-{Guid.NewGuid():N}", IsActive = true };
        var gamma = new Storage { UserId = userId, Technology = "local", UriSchema = $"{prefix}-gamma-{Guid.NewGuid():N}", IsActive = true };
        context.Storages.AddRange(alpha, mid, gamma);

        var alphaEp = new Endpoint { Name = $"{prefix}-alpha-ep-{Guid.NewGuid():N}", UserId = userId, Storage = alpha, Path = "/data", IsActive = true };
        var midEpAsDestOfA = new Endpoint { Name = $"{prefix}-mid-dst-ep-{Guid.NewGuid():N}", UserId = userId, Storage = mid, Path = "/data", IsActive = true };
        var midEpAsSourceOfC = new Endpoint { Name = $"{prefix}-mid-src-ep-{Guid.NewGuid():N}", UserId = userId, Storage = mid, Path = "/data", IsActive = true };
        var gammaEp = new Endpoint { Name = $"{prefix}-gamma-ep-{Guid.NewGuid():N}", UserId = userId, Storage = gamma, Path = "/data", IsActive = true };
        context.Endpoints.AddRange(alphaEp, midEpAsDestOfA, midEpAsSourceOfC, gammaEp);

        var ruleA = new Rule
        {
            Name = $"{prefix}-ruleA-{Guid.NewGuid():N}", Comment = "", UserId = userId,
            SourceEndpoint = alphaEp, DestinationEndpoint = midEpAsDestOfA,
            Operation = Rule.RuleOperation.Copy, MaxDestinationAge = maxAge
        };
        var ruleC = new Rule
        {
            Name = $"{prefix}-ruleC-{Guid.NewGuid():N}", Comment = "", UserId = userId,
            SourceEndpoint = midEpAsSourceOfC, DestinationEndpoint = gammaEp,
            Operation = Rule.RuleOperation.Copy, MaxDestinationAge = maxAge
        };

        return (ruleA, ruleC);
    }

    private static Job _buildJob(
        string userId, string tagPrefix, Rule rule, Endpoint sourceEndpoint, Endpoint destinationEndpoint,
        Job.JobState state, string owner, DateTime lastReported) => new()
    {
        UserId = userId, Tag = tagPrefix, Operation = rule.Operation,
        FromRule = rule, Owner = owner, State = state,
        StartFrom = lastReported.AddMinutes(-1), EndBy = lastReported.AddDays(1), LastReported = lastReported,
        SourceEndpoint = sourceEndpoint, DestinationEndpoint = destinationEndpoint
    };
}
