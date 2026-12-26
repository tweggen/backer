using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using TestSupport.Api;
using Xunit;

namespace Hannibal.IntegrationTests;

/// <summary>
/// "Run now" (BAK-98), against the Api with its real scheduler. Every rule here
/// has a maximum age of a day, so a second job can only come from the request.
/// </summary>
[Collection(PostgresCollection.Name)]
public class RunRuleTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string Owner = "run-rule-agent";
    private const string V1 = "/api/hannibal/v1";

    public RunRuleTests(PostgresFixture fixture) : base(fixture)
    {
    }


    [SkippableTheory]
    [InlineData(Job.JobState.DoneSuccess)]
    [InlineData(Job.JobState.DoneWithErrors)]
    [InlineData(Job.JobState.DoneFailure)]
    public async Task A_finished_rule_runs_again_at_once_and_only_that_rule(Job.JobState finalState)
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var ruleId = await _addRuleAsync(client, userId, "/a", "/b");
            var otherRuleId = await _addRuleAsync(client, userId, "/c", "/d");
            await _finishJobAsync(client, ruleId, finalState);
            await _finishJobAsync(client, otherRuleId, finalState);

            (await _runAsync(client, ruleId)).StatusCode.Should().Be(HttpStatusCode.OK);

            await _waitForJobsAsync(ruleId, finalState, Job.JobState.Ready);
            await _jobsStayAsync(otherRuleId, finalState);
        });
    }


    [SkippableTheory]
    [InlineData(Job.JobState.Ready)]
    [InlineData(Job.JobState.Executing)]
    public async Task Nothing_starts_twice_while_a_job_waits_or_runs(Job.JobState state)
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var ruleId = await _addRuleAsync(client, userId, "/a", "/b");
            await _waitForJobsAsync(ruleId, Job.JobState.Ready);
            await _setStateAsync(ruleId, state);

            var response = await _runAsync(client, ruleId);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("already waiting or running");
            await _jobsStayAsync(ruleId, state);
        });
    }


    [SkippableFact]
    public async Task Requests_at_the_same_time_start_one_job()
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var ruleId = await _addRuleAsync(client, userId, "/a", "/b");
            await _finishJobAsync(client, ruleId, Job.JobState.DoneSuccess);

            var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _runAsync(client, ruleId)));

            responses.Select(r => r.StatusCode).Should()
                .OnlyContain(s => s == HttpStatusCode.OK || s == HttpStatusCode.Conflict)
                .And.Contain(HttpStatusCode.OK);
            await _waitForJobsAsync(ruleId, Job.JobState.DoneSuccess, Job.JobState.Ready);
            await _jobsStayAsync(ruleId, Job.JobState.DoneSuccess, Job.JobState.Ready);
        });
    }


    [SkippableFact]
    public async Task A_rule_that_reads_what_another_one_is_writing_runs_after_it()
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var writerId = await _addRuleAsync(client, userId, "/a", "/b");
            await _finishJobAsync(client, writerId, Job.JobState.DoneSuccess);
            var readerId = await _addRuleAsync(client, userId, "/b", "/c");
            await _finishJobAsync(client, readerId, Job.JobState.DoneSuccess);

            (await _runAsync(client, writerId)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _waitForJobsAsync(writerId, Job.JobState.DoneSuccess, Job.JobState.Ready);
            var writingJobId = await _setStateAsync(writerId, Job.JobState.Executing);
            (await _runAsync(client, readerId)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _waitForJobsAsync(readerId, Job.JobState.DoneSuccess, Job.JobState.Ready);
            (await _acquireAsync(client)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            await _reportAsync(client, writingJobId, Job.JobState.DoneSuccess);

            (await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>())!.FromRuleId.Should().Be(readerId);
        });
    }


    /// <summary>
    /// A job that fails goes back to waiting. It must not be the first in the queue again:
    /// one that fails every time would keep all others from ever running.
    /// </summary>
    [SkippableFact]
    public async Task A_rule_gets_its_turn_although_the_one_before_it_fails_again_and_again()
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var writerId = await _addRuleAsync(client, userId, "/a", "/b");
            await _waitForJobsAsync(writerId, Job.JobState.Ready);
            var failing = await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>();
            var readerId = await _addRuleAsync(client, userId, "/b", "/c");
            (await _runAsync(client, readerId)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _waitForJobsAsync(readerId, Job.JobState.Ready);

            await _reportAsync(client, failing!.Id, Job.JobState.DoneFailure, terminal: false);

            var next = await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>();
            next!.FromRuleId.Should().Be(readerId);
            await _reportAsync(client, next.Id, Job.JobState.DoneSuccess);
            (await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>())!.Id.Should().Be(failing.Id);
        });
    }


    /// <summary>
    /// All agents of a user ask at the same moment when they hear about a new job. Never
    /// may one of them write to the folder that another one reads.
    /// </summary>
    [SkippableFact]
    public async Task Agents_that_ask_at_the_same_time_do_not_get_the_writer_and_the_reader()
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var writerId = await _addRuleAsync(client, userId, "/a", "/b");
            await _waitForJobsAsync(writerId, Job.JobState.Ready);
            var readerId = await _addRuleAsync(client, userId, "/b", "/c");
            (await _runAsync(client, readerId)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _waitForJobsAsync(readerId, Job.JobState.Ready);

            for (var round = 0; round < 10; round++)
            {
                await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => _acquireAsync(client)));

                await using var context = Fixture.CreateContext();
                (await context.Jobs.CountAsync(j => j.State == Job.JobState.Executing)).Should().Be(1);
                await context.Jobs.ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.State, Job.JobState.Ready).SetProperty(j => j.Owner, ""));
            }
        });
    }


    /// <summary>The running transfer would go on in the old folder, which then nobody protects.</summary>
    [SkippableFact]
    public async Task An_endpoint_cannot_move_while_a_job_uses_it()
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var ruleId = await _addRuleAsync(client, userId, "/a", "/b");
            await _waitForJobsAsync(ruleId, Job.JobState.Ready);
            var job = await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>();

            foreach (var id in new[] { job!.SourceEndpointId, job.DestinationEndpointId })
            {
                (await _changeEndpointAsync(client, id, e => e.Path = "/elsewhere"))
                    .StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await _changeEndpointAsync(client, id, e => e.Comment = "new"))
                    .StatusCode.Should().Be(HttpStatusCode.OK);
            }

            await _reportAsync(client, job.Id, Job.JobState.DoneSuccess);
            (await _changeEndpointAsync(client, job.DestinationEndpointId, e => e.Path = "/elsewhere"))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        });
    }


    private async Task<HttpResponseMessage> _changeEndpointAsync(HttpClient client, int id, Action<Endpoint> change)
    {
        await using var context = Fixture.CreateContext();
        var stored = await context.Endpoints.AsNoTracking().SingleAsync(e => e.Id == id);
        var endpoint = new Endpoint
        {
            Id = id, UserId = stored.UserId, StorageId = stored.StorageId, Name = stored.Name, Path = stored.Path,
            Comment = stored.Comment, IsActive = true
        };
        change(endpoint);
        return await client.PutAsJsonAsync($"{V1}/endpoints/{id}", endpoint);
    }


    /// <summary>
    /// "Run now" pressed on two rules in a row. The second gets its job although the
    /// first has not started, but agents take them one after the other.
    /// </summary>
    [SkippableFact]
    public async Task Two_rules_started_in_a_row_are_carried_out_in_this_order()
    {
        await _withSchedulerAsync(async (client, userId) =>
        {
            var writerId = await _addRuleAsync(client, userId, "/a", "/b");
            await _finishJobAsync(client, writerId, Job.JobState.DoneSuccess);
            var readerId = await _addRuleAsync(client, userId, "b", "/c");
            await _finishJobAsync(client, readerId, Job.JobState.DoneSuccess);

            foreach (var ruleId in new[] { writerId, readerId })
            {
                (await _runAsync(client, ruleId)).StatusCode.Should().Be(HttpStatusCode.OK);
                await _waitForJobsAsync(ruleId, Job.JobState.DoneSuccess, Job.JobState.Ready);
            }

            var first = await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>();
            first!.FromRuleId.Should().Be(writerId);
            (await _acquireAsync(client)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            await _reportAsync(client, first.Id, Job.JobState.DoneSuccess);
            var second = await (await _acquireAsync(client)).Content.ReadFromJsonAsync<Job>();
            second!.FromRuleId.Should().Be(readerId);
        });
    }


    private async Task _withSchedulerAsync(Func<HttpClient, string, Task> test)
    {
        await ArrangeAsync();
        try
        {
            using var api = new BackerApiFactory(Fixture, SchedulerMode.Enabled);
            var email = UniqueEmail("run-rule");
            var token = await api.RegisterAndGetTokenAsync(email, Password);
            using var client = api.CreateApiClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await using var context = Fixture.CreateContext();
            var userId = await context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
            await test(client, userId);
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }


    private static Task<HttpResponseMessage> _runAsync(HttpClient client, int ruleId)
        => client.PostAsync($"{V1}/rules/{ruleId}/run", null);


    /// <summary>All paths are on one storage, so that rules can depend on each other.</summary>
    private async Task<int> _addRuleAsync(HttpClient client, string userId, string from, string to)
    {
        await using var context = Fixture.CreateContext();
        var storage = await context.Storages.FirstOrDefaultAsync(s => s.UserId == userId)
                      ?? new Storage { UserId = userId, Technology = "local", UriSchema = "disk", IsActive = true };
        var source = new Endpoint { Name = "from " + from, UserId = userId, Storage = storage, Path = from, IsActive = true };
        var destination = new Endpoint { Name = "to " + to, UserId = userId, Storage = storage, Path = to, IsActive = true };
        context.Endpoints.AddRange(source, destination);
        await context.SaveChangesAsync();

        // Through the Api, which tells the scheduler.
        var response = await client.PostAsJsonAsync($"{V1}/rules", new Rule
        {
            Name = $"{from} to {to}", Comment = "", UserId = userId, Operation = Rule.RuleOperation.Copy,
            SourceEndpointId = source.Id, DestinationEndpointId = destination.Id,
            MaxDestinationAge = TimeSpan.FromDays(1), MinRetryTime = TimeSpan.FromDays(1)
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CreateRuleResult>())!.Id;
    }


    /// <summary>Waits for the rule's job, then reports it as an agent does.</summary>
    private async Task _finishJobAsync(HttpClient client, int ruleId, Job.JobState finalState)
    {
        await _waitUntilAsync(async () => (await _statesAsync(ruleId)).Contains(Job.JobState.Ready), ruleId);
        await _reportAsync(client, await _setStateAsync(ruleId, Job.JobState.Executing), finalState);
    }


    private static Task<HttpResponseMessage> _acquireAsync(HttpClient client)
        => client.PostAsJsonAsync(
            $"{V1}/acquireNextJob", new AcquireParams { Capabilities = "rclone", Owner = Owner, Networks = "" });


    private static async Task _reportAsync(
        HttpClient client, int jobId, Job.JobState finalState, bool terminal = true)
    {
        var response = await client.PostAsJsonAsync($"{V1}/reportJob", new JobStatus
        {
            JobId = jobId, Owner = Owner, State = finalState, Terminal = terminal
        });
        response.EnsureSuccessStatusCode();
    }


    private async Task<int> _setStateAsync(int ruleId, Job.JobState state)
    {
        await using var context = Fixture.CreateContext();
        var job = await context.Jobs.SingleAsync(j => j.FromRuleId == ruleId && j.State == Job.JobState.Ready);
        job.State = state;
        job.Owner = Owner;
        job.LastReported = DateTime.UtcNow;
        await context.SaveChangesAsync();
        return job.Id;
    }


    private async Task<List<Job.JobState>> _statesAsync(int ruleId)
    {
        await using var context = Fixture.CreateContext();
        return await context.Jobs.Where(j => j.FromRuleId == ruleId)
            .OrderBy(j => j.Id).Select(j => j.State).ToListAsync();
    }


    private Task _waitForJobsAsync(int ruleId, params Job.JobState[] expected)
        => _waitUntilAsync(async () => (await _statesAsync(ruleId)).SequenceEqual(expected), ruleId);


    private async Task _jobsStayAsync(int ruleId, params Job.JobState[] expected)
    {
        for (var end = DateTime.UtcNow.AddMilliseconds(700); DateTime.UtcNow < end; await Task.Delay(50))
        {
            (await _statesAsync(ruleId)).Should().Equal(expected);
        }
    }


    private async Task _waitUntilAsync(Func<Task<bool>> condition, int ruleId)
    {
        for (var end = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < end; await Task.Delay(20))
        {
            if (await condition()) return;
        }

        throw new TimeoutException(
            $"The jobs of rule {ruleId} are: {string.Join(", ", await _statesAsync(ruleId))}");
    }
}
