using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Hannibal.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TestSupport.Api;
using Xunit;

namespace Hannibal.IntegrationTests;

/// <summary>
/// Rules that build on each other (plan-rule-chains.md, step 3): one that reads what another
/// has changed runs soon after it, and a Sync does not read what a failed job has left behind.
/// All rules have a maximum age and a retry time of a day.
/// </summary>
[Collection(PostgresCollection.Name)]
public class RuleChainTests : RuleTestBase
{
    private const Job.JobState Done = Job.JobState.DoneSuccess;
    private const Job.JobState Failed = Job.JobState.DoneFailure;
    private const Job.JobState Ready = Job.JobState.Ready;

    public RuleChainTests(PostgresFixture fixture) : base(fixture)
    {
    }


    // ------------------------------------------------------------------
    // A change runs through the chain
    // ------------------------------------------------------------------

    [SkippableFact]
    public Task A_change_reaches_the_end_of_the_chain_in_the_right_order() => _runTestAsync(async world =>
    {
        var first = await _addDoneRuleAsync(world, "/a", "/b/photos");
        var second = await _addDoneRuleAsync(world, "/b", "/d", Rule.RuleOperation.Sync);
        var third = await _addDoneRuleAsync(world, "/d", "/e");
        var other = await _addDoneRuleAsync(world, "/x", "/y");

        await _runAndFinishAsync(world, first, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(4));
        await _jobsStayAsync(second, Done);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(2));
        await _waitForJobsAsync(second, Done, Ready);
        await _jobsStayAsync(third, Done);

        await _finishJobAsync(world.Client, second, Done, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(6));
        await _waitForJobsAsync(third, Done, Ready);
        await _finishJobAsync(world.Client, third, Done, changed: true);

        await _letTimePassAsync(world, TimeSpan.FromHours(1));
        await _jobsStayAsync(second, Done, Done);
        await _jobsStayAsync(first, Done, Done);
        await _jobsStayAsync(other, Done);
    });


    [SkippableTheory]
    [InlineData(Done, false, false)]
    [InlineData(Done, null, false)]
    [InlineData(Job.JobState.DoneWithErrors, false, false)]
    [InlineData(Job.JobState.DoneWithErrors, true, true)]
    public Task Only_a_change_starts_the_next_rule(Job.JobState state, bool? changed, bool isStarted) =>
        _runTestAsync(async world =>
        {
            var writer = await _addDoneRuleAsync(world, "/a", "/b");
            var reader = await _addDoneRuleAsync(world, "/b", "/c");

            await _runAndFinishAsync(world, writer, state, changed);
            await _letTimePassAsync(world, TimeSpan.FromMinutes(6));

            await (isStarted ? _waitForJobsAsync(reader, Done, Ready) : _jobsStayAsync(reader, Done));
        });


    [SkippableFact]
    public Task Several_changes_in_a_row_cause_one_run() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b/1");
        var otherWriter = await _addDoneRuleAsync(world, "/x", "/b/2");
        var reader = await _addDoneRuleAsync(world, "/b", "/c");

        await _runAndFinishAsync(world, writer, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(4));
        await _runAndFinishAsync(world, otherWriter, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(4));
        await _jobsStayAsync(reader, Done);

        await _letTimePassAsync(world, TimeSpan.FromMinutes(2));
        await _waitForJobsAsync(reader, Done, Ready);
    });


    /// <summary>Otherwise these two would nest one level deeper every few minutes.</summary>
    [SkippableFact]
    public Task Rules_in_a_cycle_do_not_start_each_other() => _runTestAsync(async world =>
    {
        var there = await _addDoneRuleAsync(world, "/a", "/b/x", Rule.RuleOperation.Sync);
        var back = await _addDoneRuleAsync(world, "/b", "/a/y", Rule.RuleOperation.Sync);
        var onwards = await _addDoneRuleAsync(world, "/b", "/c");

        await _runAndFinishAsync(world, there, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromHours(1));
        await _jobsStayAsync(back, Done);
        await _waitForJobsAsync(onwards, Done, Ready);

        // Neither do they hold each other back.
        await _runAndFinishAsync(world, there, Failed);
        (await _runAsync(world.Client, back)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _finishJobAsync(world.Client, back, Done, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromDays(1.1));
        // Both are due. Whichever comes first, the other one follows.
        await _waitUntilAsync(async () => (await _statesAsync(there)).Concat(await _statesAsync(back)).Contains(Ready), there);
        var (one, two) = (await _statesAsync(there)).Contains(Ready) ? (there, back) : (back, there);
        await _finishJobAsync(world.Client, one, Failed);
        await _finishJobAsync(world.Client, two, Done);
    });


    // ------------------------------------------------------------------
    // A change is not forgotten
    // ------------------------------------------------------------------

    [SkippableFact]
    public async Task A_change_survives_a_restart_of_the_server()
    {
        int reader = 0;
        await ArrangeAsync();
        try
        {
            await _withSchedulerAsync(async (client, userId) =>
            {
                var world = new World(client, userId, null!);
                var writer = await _addDoneRuleAsync(world, "/a", "/b");
                reader = await _addDoneRuleAsync(world, "/b", "/c");
                await _runAndFinishAsync(world, writer, changed: true);
                await _waitUntilAsync(async () => (await _ruleAsync(reader)).SourceChangedAt != null, reader);
            }, reset: false);
            await _shiftTimeAsync(TimeSpan.FromMinutes(6));
            await _jobsStayAsync(reader, Done);

            using var api = new BackerApiFactory(Fixture, SchedulerMode.Enabled);
            using var secondClient = api.CreateApiClient();
            await _waitForJobsAsync(reader, Done, Ready);
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }


    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_change_is_still_known_after_a_failed_job(bool terminal) => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var reader = await _addDoneRuleAsync(world, "/b", "/c");
        await _runAndFinishAsync(world, writer, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(6));

        await _finishJobAsync(world.Client, reader, Failed, terminal: terminal);
        if (terminal)
        {
            // After a failure, the retry time counts.
            await _letTimePassAsync(world, TimeSpan.FromHours(23));
            await _jobsStayAsync(reader, Done, Failed);
            await _letTimePassAsync(world, TimeSpan.FromHours(1.1));
            // By now, the writer is due as well and comes first.
            await _finishJobAsync(world.Client, writer, Done);
            await _waitForJobsAsync(reader, Done, Failed, Ready);
        }
        else
        {
            await _waitForJobsAsync(reader, Done, Ready);
        }
    });


    /// <summary>A job that has not started yet will see the change. No second one is needed.</summary>
    [SkippableFact]
    public Task A_job_that_waits_covers_the_change() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var reader = await _addDoneRuleAsync(world, "/b", "/c");
        (await _runAsync(world.Client, reader)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitForJobsAsync(reader, Done, Ready);

        await _runAndFinishAsync(world, writer, changed: true);
        await _finishJobAsync(world.Client, reader, Done);

        await _letTimePassAsync(world, TimeSpan.FromMinutes(6));
        await _jobsStayAsync(reader, Done, Done);
    });


    /// <summary>
    /// Only possible after a silence: the server gave the folder to somebody else, and the
    /// agent has come back since.
    /// </summary>
    [SkippableFact]
    public Task A_change_during_a_job_causes_another_one() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var reader = await _addDoneRuleAsync(world, "/b", "/c");
        (await _runAsync(world.Client, reader)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitForJobsAsync(reader, Done, Ready);
        var readingJobId = await _setStateAsync(reader, Job.JobState.Executing);

        await _runAndFinishAsync(world, writer, changed: true);
        await _reportAsync(world.Client, readingJobId, Done);

        await _letTimePassAsync(world, TimeSpan.FromMinutes(6));
        await _waitForJobsAsync(reader, Done, Done, Ready);
    });


    [SkippableTheory]
    [InlineData(Failed, true)]
    [InlineData(Failed, false)]
    [InlineData(Job.JobState.Cancelled, true)]
    public Task The_repetition_of_an_interrupted_job_counts_as_a_change(Job.JobState state, bool terminal) =>
        _runTestAsync(async world =>
        {
            var writer = await _addDoneRuleAsync(world, "/a", "/b");
            var reader = await _addDoneRuleAsync(world, "/b", "/c");

            await _runAndFinishAsync(world, writer, state, terminal: terminal);
            if (terminal)
            {
                await _letTimePassAsync(world, TimeSpan.FromMinutes(1));
                if (state == Failed) await _runAsync(world.Client, writer);
            }

            await _finishJobAsync(world.Client, writer, Done, changed: false);
            (await _ruleAsync(writer)).IncompleteSince.Should().BeNull();
            await _letTimePassAsync(world, TimeSpan.FromMinutes(6));
            await _waitForJobsAsync(reader, Done, Ready);
        });


    /// <summary>The scheduler only knows the new destination, which is not the one that got the files.</summary>
    [SkippableFact]
    public Task A_change_counts_where_the_job_has_written() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var reader = await _addDoneRuleAsync(world, "/b", "/c");
        await _addDoneRuleAsync(world, "/x", "/y");
        (await _runAsync(world.Client, writer)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitForJobsAsync(writer, Done, Ready);
        var jobId = await _setStateAsync(writer, Job.JobState.Executing);

        await using (var context = Fixture.CreateContext())
        {
            var rule = await context.Rules.SingleAsync(r => r.Id == writer);
            rule.DestinationEndpointId = await context.Endpoints.Where(e => e.Path == "/y").Select(e => e.Id).SingleAsync();
            await context.SaveChangesAsync();
        }

        await _reportAsync(world.Client, jobId, Done, changed: true);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(6), reader);
        await _waitForJobsAsync(reader, Done, Ready);
    });


    // ------------------------------------------------------------------
    // A Sync does not read what a failed job has left behind
    // ------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_sync_is_held_back_until_the_rule_before_it_succeeds(bool terminal) => _runTestAsync(async world =>
    {
        var (writer, sync, copy) = await _failWriterAsync(world, terminal);

        // Its maximum age is over, and so is the day for which the copy waits.
        await _letTimePassAsync(world, TimeSpan.FromDays(3));
        await _waitForJobsAsync(copy, Done, Ready);
        await _jobsStayAsync(sync, Done);

        // To start the writer by hand does not free the Sync, and neither does its next failure.
        if (terminal)
        {
            (await _runAsync(world.Client, writer)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await _finishJobAsync(world.Client, writer, Failed);
        await _letTimePassAsync(world, TimeSpan.FromDays(3));
        await _jobsStayAsync(sync, Done);

        // Its success does.
        await _runAndFinishAsync(world, writer);
        await _waitForJobsAsync(sync, Done, Ready);
    });


    [SkippableTheory]
    [InlineData("errors")]
    [InlineData("delete")]
    [InlineData("move writer")]
    [InlineData("move reader")]
    [InlineData("run now")]
    [InlineData("copy instead")]
    public Task A_sync_is_released(string by) => _runTestAsync(async world =>
    {
        var (writer, sync, _) = await _failWriterAsync(world);
        await _letTimePassAsync(world, TimeSpan.FromDays(3));
        await _jobsStayAsync(sync, Done);

        switch (by)
        {
            case "errors":
                await _runAndFinishAsync(world, writer, Job.JobState.DoneWithErrors);
                break;
            case "delete":
                (await world.Client.DeleteAsync($"{V1}/rules/{writer}")).EnsureSuccessStatusCode();
                break;
            case "move writer":
                await _moveEndpointsAsync("to /b");
                break;
            case "move reader":
                await _moveEndpointsAsync("from /b");
                break;
            case "run now":
                (await _runAsync(world.Client, sync)).StatusCode.Should().Be(HttpStatusCode.OK);
                break;
            case "copy instead":
                await using (var context = Fixture.CreateContext())
                {
                    await context.Rules.Where(r => r.Id == sync).ExecuteUpdateAsync(
                        set => set.SetProperty(r => r.Operation, Rule.RuleOperation.Copy));
                }
                break;
        }

        await _letTimePassAsync(world, TimeSpan.Zero);
        await _waitForJobsAsync(sync, Done, Ready);
    });


    /// <summary>
    /// The job was created when all was well, and its computer was switched off. It must not
    /// get to an agent after the folder has become incomplete.
    /// </summary>
    [SkippableFact]
    public Task A_sync_that_waits_already_is_withdrawn() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);
        var copy = await _addDoneRuleAsync(world, "/b", "/d");
        foreach (var reader in new[] { sync, copy })
        {
            (await _runAsync(world.Client, reader)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _waitForJobsAsync(reader, Done, Ready);
        }

        await _runAndFinishAsync(world, writer, Failed);
        await _jobsStayAsync(sync, Done);
        await _jobsStayAsync(copy, Done, Ready);

        // Whoever asks for it now knows what they do. The next failure does not take it away.
        (await _runAsync(world.Client, sync)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitForJobsAsync(sync, Done, Ready);
        await _runAndFinishAsync(world, writer, Failed);
        await _jobsStayAsync(sync, Done, Ready);
    });


    /// <summary>
    /// The agent of the Sync was silent, and meanwhile its source has become incomplete.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_silent_sync_does_not_go_on_with_an_incomplete_source(bool wasAskedFor) => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);
        if (wasAskedFor)
        {
            await _runAndFinishAsync(world, writer, Failed);
        }

        (await _runAsync(world.Client, sync)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitForJobsAsync(sync, Done, Ready);
        var jobId = await _setStateAsync(sync, Job.JobState.Executing);
        await using (var context = Fixture.CreateContext())
        {
            await context.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, Failed));
        }

        await _runAndFinishAsync(world, writer, Failed);

        if (wasAskedFor)
        {
            (await _reportAsync(world.Client, jobId, Job.JobState.Executing)).Should().Be(0);
            return;
        }

        (await _reportAsync(world.Client, jobId, Job.JobState.Executing)).Should().Be(-1);
        // An ordinary failure would hand out the job once more.
        (await _reportAsync(world.Client, jobId, Failed, terminal: false)).Should().Be(0);
        await _jobsStayAsync(sync, Done, Failed);
    });


    /// <summary>"Suspend all rules" makes jobs do nothing. Their success completes nothing.</summary>
    [SkippableFact]
    public Task A_job_that_does_nothing_does_not_release_a_sync() => _runTestAsync(async world =>
    {
        var (writer, sync, _) = await _failWriterAsync(world);
        await _runAsync(world.Client, writer);
        await _waitForJobsAsync(writer, Done, Failed, Ready);
        (await world.Client.PutAsync($"{V1}/jobs/operation?operation=Nop", null)).EnsureSuccessStatusCode();

        await _finishJobAsync(world.Client, writer, Done);
        // Enough for a change of the source, and not so long that the writer is due again.
        await _letTimePassAsync(world, TimeSpan.FromMinutes(6));
        await _jobsStayAsync(sync, Done);
        (await _ruleAsync(writer)).IncompleteSince.Should().NotBeNull();
    });


    /// <summary>
    /// The writer has been at it for more than a day, so the Sync gets its job although the
    /// writer is still running. It fails at the very moment in which that job is created.
    /// </summary>
    [SkippableFact]
    public Task No_sync_slips_through_while_the_rule_before_it_fails() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);

        for (var round = 0; round < 25; round++)
        {
            await using (var context = Fixture.CreateContext())
            {
                await context.Jobs.Where(j => j.FromRuleId == sync).ExecuteDeleteAsync();
                await context.Rules.ExecuteUpdateAsync(s => s.SetProperty(r => r.IncompleteSince, (DateTime?)null));
                await context.Jobs.Where(j => j.FromRuleId == writer).ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.State, Job.JobState.Executing).SetProperty(j => j.Owner, Owner)
                    .SetProperty(j => j.EndBy, DateTime.UtcNow.AddHours(-1)));
            }

            var writingJobId = (await _jobIdsAsync(writer)).Single();
            var creating = world.Scheduler.PublishEventAsync(
                new RuleChangedEvent { RuleId = sync, ChangeType = RuleChangeType.Updated });
            await Task.Delay(round % 12);
            await Task.WhenAll(creating, _reportAsync(world.Client, writingJobId, Failed));

            await Task.Delay(60);
            await _waitUntilAsync(async () => (await _ruleAsync(writer)).IncompleteSince != null, writer);
            (await _statesAsync(sync)).Should().BeEmpty($"this is round {round}");
        }
    });


    // ------------------------------------------------------------------
    // Rules and endpoints that people change in between
    // ------------------------------------------------------------------

    /// <summary>The agent was told to copy, whatever "Suspend all rules" makes of the jobs that wait.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Suspending_all_rules_does_not_change_what_a_running_job_does(bool fails) => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);
        await _readyJobAsync(world, writer);
        var jobId = await _setStateAsync(writer, Job.JobState.Executing);
        (await world.Client.PutAsync($"{V1}/jobs/operation?operation=Nop", null)).EnsureSuccessStatusCode();

        await _reportAsync(world.Client, jobId, fails ? Failed : Done, terminal: false, changed: true);

        (await _ruleAsync(writer)).IncompleteSince.HasValue.Should().Be(fails);
        (await _ruleAsync(sync)).SourceChangedAt.HasValue.Should().Be(!fails);
    });


    [SkippableFact]
    public Task A_change_counts_although_a_suspended_job_waits() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var reader = await _addDoneRuleAsync(world, "/b", "/c");
        await _readyJobAsync(world, reader);
        (await world.Client.PutAsync($"{V1}/jobs/operation?operation=Nop", null)).EnsureSuccessStatusCode();

        await _runAndFinishAsync(world, writer, changed: true);

        (await _ruleAsync(reader)).SourceChangedAt.Should().NotBeNull();
    });


    /// <summary>A Sync that waits for its computer, or whose computer was silent, reads what its job says.</summary>
    [SkippableTheory]
    [InlineData("reader", false)]
    [InlineData("reader", true)]
    [InlineData("writer", false)]
    [InlineData("writer", true)]
    [InlineData("endpoint", false)]
    [InlineData("endpoint", true)]
    [InlineData("interrupted writer", false)]
    [InlineData("interrupted writer", true)]
    public Task No_agent_gets_a_sync_with_an_incomplete_source(string changed, bool wasSilent) => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", changed == "writer" ? "/wrong" : "/b");
        var sync = await _addDoneRuleAsync(world, changed == "endpoint" ? "/z" : "/b", "/c", Rule.RuleOperation.Sync);
        await _addDoneRuleAsync(world, "/x", changed == "writer" ? "/b" : "/y");
        if (changed is "writer" or "endpoint")
        {
            // Incomplete already, but not what the Sync reads.
            await _runAndFinishAsync(world, writer, Failed);
        }

        var writingJobId = 0;
        if (changed == "interrupted writer")
        {
            await _readyJobAsync(world, writer);
            writingJobId = await _setStateAsync(writer, Job.JobState.Executing);
        }

        var jobId = await _readyJobAsync(world, sync);
        if (wasSilent)
        {
            await _setStateAsync(sync, Job.JobState.Executing);
            await using var context = Fixture.CreateContext();
            await context.Jobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, Failed));
        }

        switch (changed)
        {
            case "reader":
                await _changeRuleAsync(sync, "from /x");
                await _runAndFinishAsync(world, writer, Failed);
                break;
            case "writer":
                await _changeRuleAsync(writer, "to /b");
                await _runAndFinishAsync(world, writer, Failed);
                break;
            case "endpoint":
                await _moveEndpointsAsync("from /z", "/b");
                break;
            case "interrupted writer":
                // It waits for its repetition, which still writes to /b.
                await _changeRuleAsync(writer, "to /y");
                await _reportAsync(world.Client, writingJobId, Failed, terminal: false);
                break;
        }

        if (wasSilent)
        {
            (await _reportAsync(world.Client, jobId, Job.JobState.Executing)).Should().Be(-1);
        }

        for (var response = await _acquireAsync(world.Client);
             response.IsSuccessStatusCode;
             response = await _acquireAsync(world.Client))
        {
            (await response.Content.ReadFromJsonAsync<Job>())!.Id.Should().NotBe(jobId);
        }
    });


    /// <summary>
    /// Its job is withdrawn, although it reads from another folder by now. Nothing but the end of
    /// the writer's job tells the scheduler to look at it again.
    /// </summary>
    [SkippableTheory]
    [InlineData("reader")]
    [InlineData("writer")]
    public Task A_rule_whose_job_was_withdrawn_gets_another_one(string changed) => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);
        var other = await _addDoneRuleAsync(world, "/x", "/y");
        await _readyJobAsync(world, writer);
        var writingJobId = await _setStateAsync(writer, Job.JobState.Executing);
        var jobId = await _readyJobAsync(world, sync);

        await (changed == "reader" ? _changeRuleAsync(sync, "from /x") : _changeRuleAsync(writer, "to /y"));
        // Some other rule runs, for which the scheduler looks up who reads what by now.
        await _readyJobAsync(world, other);

        await _reportAsync(world.Client, writingJobId, Failed);
        await _waitUntilAsync(async () => (await _jobIdsAsync(sync)).Any(id => id > jobId), sync);
        (await _jobIdsAsync(sync)).Should().NotContain(jobId);
    });


    /// <summary>The writer may not run again for weeks, because its computer is switched off.</summary>
    [SkippableTheory]
    [InlineData("writer")]
    [InlineData("endpoint")]
    public Task Run_now_releases_a_waiting_sync_that_nobody_gets(string changed) => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", changed == "writer" ? "/wrong" : "/b");
        var sync = await _addDoneRuleAsync(world, changed == "writer" ? "/b" : "/z", "/c", Rule.RuleOperation.Sync);
        await _addDoneRuleAsync(world, "/x", changed == "writer" ? "/b" : "/y");
        await _runAndFinishAsync(world, writer, Failed);
        var jobId = await _readyJobAsync(world, sync);
        (await _runAsync(world.Client, sync)).StatusCode.Should().Be(HttpStatusCode.Conflict, "it waits for nobody");

        await (changed == "writer" ? _changeRuleAsync(writer, "to /b") : _moveEndpointsAsync("from /z", "/b"));

        (await _acquireAsync(world.Client)).IsSuccessStatusCode.Should().BeFalse();
        (await _stateAsync(world, sync)).Should().Match<RuleStateDto>(s =>
            s.IsHeldBack && s.WaitsFor.Single().StartsWith("/a to"));
        (await _runAsync(world.Client, sync)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _stateAsync(world, sync)).IsHeldBack.Should().BeFalse();
        (await (await _acquireAsync(world.Client)).Content.ReadFromJsonAsync<Job>())!.Id.Should().Be(jobId);
    });


    /// <summary>Whoever has accepted that some files are missing has not accepted it for others.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Consent_ends_when_the_source_is_complete_again(bool wasSilent) => _runTestAsync(async world =>
    {
        var (writer, sync, _) = await _failWriterAsync(world);
        var jobId = await _readyJobAsync(world, sync);
        if (wasSilent)
        {
            await _setStateAsync(sync, Job.JobState.Executing);
            await using var context = Fixture.CreateContext();
            await context.Jobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, Failed));
        }

        await _runAndFinishAsync(world, writer);
        await _jobsStayAsync(sync, Done, wasSilent ? Failed : Ready);
        await _runAndFinishAsync(world, writer, Failed);

        if (wasSilent)
        {
            (await _reportAsync(world.Client, jobId, Job.JobState.Executing)).Should().Be(-1);
        }
        else
        {
            await _jobsStayAsync(sync, Done);
        }
    });


    /// <summary>It will never succeed, but it has left the folder incomplete.</summary>
    [SkippableFact]
    public Task Switching_off_a_failed_rule_in_a_cycle_does_not_release_the_sync() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/a", Rule.RuleOperation.Sync);
        await _runAndFinishAsync(world, writer, Failed);
        (await _stateAsync(world, sync)).IsHeldBack.Should().BeFalse("they would wait for each other");

        await using (var context = Fixture.CreateContext())
        {
            await context.Rules.Where(r => r.Id == writer).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Operation, Rule.RuleOperation.Nop));
        }

        (await _stateAsync(world, sync)).IsHeldBack.Should().BeTrue();
    });


    /// <summary>A way back that is switched off, for example. No file goes round in circles there.</summary>
    [SkippableFact]
    public Task A_rule_that_does_nothing_makes_no_cycle() => _runTestAsync(async world =>
    {
        var (writer, sync, _) = await _failWriterAsync(world);
        await _addRuleAsync(world.Client, world.UserId, "/c", "/a", Rule.RuleOperation.Nop);

        await _letTimePassAsync(world, TimeSpan.FromDays(3));
        await _jobsStayAsync(sync, Done);
        (await _stateAsync(world, sync)).IsHeldBack.Should().BeTrue();

        await _runAndFinishAsync(world, writer, changed: true);
        (await _ruleAsync(sync)).SourceChangedAt.Should().NotBeNull();
    });


    // ------------------------------------------------------------------
    // What people see
    // ------------------------------------------------------------------

    [SkippableFact]
    public Task The_state_of_a_rule_says_what_it_waits_for() => _runTestAsync(async world =>
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);
        (await _stateAsync(world, sync)).Should().Match<RuleStateDto>(s =>
            s.Reason == ScheduleReason.MaxAgeExpired && !s.IsHeldBack && s.WaitsFor.Count == 0
            && s.NextRun > DateTime.UtcNow.AddHours(23));

        await _runAndFinishAsync(world, writer, changed: true);
        (await _stateAsync(world, sync)).Should().Match<RuleStateDto>(s =>
            s.Reason == ScheduleReason.SourceChanged && s.NextRun < DateTime.UtcNow.AddMinutes(5));

        // Due, but the writer has a job.
        (await _runAsync(world.Client, writer)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitForJobsAsync(writer, Done, Done, Ready);
        (await _stateAsync(world, writer)).Should().Match<RuleStateDto>(s =>
            s.Reason == ScheduleReason.JobInProgress && s.NextRun == null);
        await _letTimePassAsync(world, TimeSpan.FromMinutes(6));
        (await _stateAsync(world, sync)).Should().Match<RuleStateDto>(s =>
            !s.IsHeldBack && s.WaitsFor.Single() == "/a to /b" && s.NextRun < DateTime.UtcNow);

        await _finishJobAsync(world.Client, writer, Failed);
        (await _stateAsync(world, writer)).Reason.Should().Be(ScheduleReason.RetryAfterFailure);
        (await _stateAsync(world, sync)).Should().Match<RuleStateDto>(s =>
            s.IsHeldBack && s.WaitsFor.Single() == "/a to /b");
    });


    [SkippableFact]
    public Task Clients_cannot_set_what_the_server_records() => _runTestAsync(async world =>
    {
        var id = await _addDoneRuleAsync(world, "/a", "/b");
        var stored = await _ruleAsync(id);
        var rule = new Rule
        {
            Name = "new", Comment = "", UserId = world.UserId, SourceEndpointId = stored.SourceEndpointId,
            DestinationEndpointId = stored.DestinationEndpointId, Operation = Rule.RuleOperation.Copy,
            SourceChangedAt = DateTime.UtcNow, IncompleteSince = DateTime.UtcNow
        };

        var created = await world.Client.PostAsJsonAsync($"{V1}/rules", rule);
        created.EnsureSuccessStatusCode();
        (await world.Client.PutAsJsonAsync($"{V1}/rules/{id}", rule)).EnsureSuccessStatusCode();

        foreach (var ruleId in new[] { id, (await created.Content.ReadFromJsonAsync<CreateRuleResult>())!.Id })
        {
            (await _ruleAsync(ruleId)).Should().Match<Rule>(r => r.SourceChangedAt == null && r.IncompleteSince == null);
        }
    });


    // ------------------------------------------------------------------

    private sealed record World(HttpClient Client, string UserId, RuleScheduler Scheduler);

    private Task _runTestAsync(Func<World, Task> test) => _withSchedulerAsync(
        (client, userId, services) => test(new World(client, userId, services.GetRequiredService<RuleScheduler>())));


    /// <summary>A rule that has just run.</summary>
    private async Task<int> _addDoneRuleAsync(
        World world, string from, string to, Rule.RuleOperation operation = Rule.RuleOperation.Copy)
    {
        // While others have a job or have failed, it would have to wait for its first one.
        var id = await _addRuleAsync(world.Client, world.UserId, from, to, operation);
        await _finishJobAsync(world.Client, id, Done);
        return id;
    }


    private async Task _runAndFinishAsync(
        World world, int ruleId, Job.JobState state = Done, bool? changed = null, bool terminal = true)
    {
        (await _runAsync(world.Client, ruleId)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _finishJobAsync(world.Client, ruleId, state, changed, terminal);
    }


    /// <summary>
    /// A rule whose last job has failed, with a Sync and a Copy that read its destination. It is not tried
    /// again by itself, because the Sync would wait for its next job in any case.
    /// </summary>
    private async Task<(int Writer, int Sync, int Copy)> _failWriterAsync(World world, bool terminal = true)
    {
        var writer = await _addDoneRuleAsync(world, "/a", "/b");
        var sync = await _addDoneRuleAsync(world, "/b", "/c", Rule.RuleOperation.Sync);
        var copy = await _addDoneRuleAsync(world, "/b", "/d");
        await using (var context = Fixture.CreateContext())
        {
            await context.Rules.Where(r => r.Id == writer).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.MinRetryTime, TimeSpan.FromDays(100)));
        }

        await _runAndFinishAsync(world, writer, Failed, terminal: terminal);
        return (writer, sync, copy);
    }


    /// <summary>
    /// Moves everything that has happened into the past, then lets the scheduler look at the
    /// rules again.
    /// </summary>
    private async Task _letTimePassAsync(World world, TimeSpan time, params int[] onlyRules)
    {
        // The scheduler handles its events one after the other. It may not have come to the last report yet.
        await Task.Delay(100);
        await _shiftTimeAsync(time);

        List<int> ruleIds;
        await using (var context = Fixture.CreateContext())
        {
            ruleIds = await context.Rules.Select(r => r.Id).ToListAsync();
        }

        foreach (var id in ruleIds.Where(id => onlyRules.Length == 0 || onlyRules.Contains(id)))
        {
            await world.Scheduler.PublishEventAsync(
                new RuleChangedEvent { RuleId = id, ChangeType = RuleChangeType.Updated });
        }
    }


    private async Task _shiftTimeAsync(TimeSpan time)
    {
        await using var context = Fixture.CreateContext();
        await context.Jobs.ExecuteUpdateAsync(s => s
            .SetProperty(j => j.StartFrom, j => j.StartFrom - time)
            .SetProperty(j => j.EndBy, j => j.EndBy - time)
            .SetProperty(j => j.IncompleteSourceAcceptedAt, j => j.IncompleteSourceAcceptedAt - time)
            .SetProperty(j => j.LastReported, j => j.LastReported - time));
        await context.Rules.ExecuteUpdateAsync(s => s
            .SetProperty(r => r.SourceChangedAt, r => r.SourceChangedAt - time)
            .SetProperty(r => r.IncompleteSince, r => r.IncompleteSince - time));
    }


    private async Task<int> _readyJobAsync(World world, int ruleId)
    {
        (await _runAsync(world.Client, ruleId)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _waitUntilAsync(async () => (await _statesAsync(ruleId)).Contains(Ready), ruleId);
        return (await _jobIdsAsync(ruleId)).Max();
    }


    /// <summary>Gives a rule another source ("from ...") or destination ("to ..."), one of another rule.</summary>
    private async Task _changeRuleAsync(int ruleId, string endpoint)
    {
        await using var context = Fixture.CreateContext();
        var id = await context.Endpoints.Where(e => e.Name == endpoint).Select(e => e.Id).FirstAsync();
        var rule = context.Rules.Where(r => r.Id == ruleId);
        await (endpoint.StartsWith("from")
            ? rule.ExecuteUpdateAsync(s => s.SetProperty(r => r.SourceEndpointId, id))
            : rule.ExecuteUpdateAsync(s => s.SetProperty(r => r.DestinationEndpointId, id)));
    }


    private async Task _moveEndpointsAsync(string name, string path = "/elsewhere")
    {
        await using var context = Fixture.CreateContext();
        await context.Endpoints.Where(e => e.Name == name)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Path, path));
    }


    private async Task<Rule> _ruleAsync(int id)
    {
        await using var context = Fixture.CreateContext();
        return await context.Rules.AsNoTracking().SingleAsync(r => r.Id == id);
    }


    private async Task<List<int>> _jobIdsAsync(int ruleId)
    {
        await using var context = Fixture.CreateContext();
        return await context.Jobs.Where(j => j.FromRuleId == ruleId).Select(j => j.Id).ToListAsync();
    }


    private static async Task<RuleStateDto> _stateAsync(World world, int ruleId)
        => (await world.Client.GetFromJsonAsync<List<RuleStateDto>>($"{V1}/rule-states"))!
            .Single(s => s.RuleId == ruleId);
}
