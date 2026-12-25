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
            (await _runAsync(client, readerId)).StatusCode.Should().Be(HttpStatusCode.OK);
            await _jobsStayAsync(readerId, Job.JobState.DoneSuccess);

            await _finishJobAsync(client, writerId, Job.JobState.DoneSuccess);

            await _waitForJobsAsync(readerId, Job.JobState.DoneSuccess, Job.JobState.Ready);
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
        var jobId = await _setStateAsync(ruleId, Job.JobState.Executing);
        var response = await client.PostAsJsonAsync($"{V1}/reportJob", new JobStatus
        {
            JobId = jobId, Owner = Owner, State = finalState, Terminal = true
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
