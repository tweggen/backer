using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using TestSupport.Api;

namespace Hannibal.IntegrationTests;

/// <summary>Rules and their jobs, against the Api with its real scheduler.</summary>
public abstract class RuleTestBase : ApiIntegrationTestBase
{
    protected const string Password = "Passw0rd!";
    protected const string Owner = "rule-agent";
    protected const string V1 = "/api/hannibal/v1";

    protected RuleTestBase(PostgresFixture fixture) : base(fixture)
    {
    }


    protected Task _withSchedulerAsync(Func<HttpClient, string, Task> test, bool reset = true)
        => _withSchedulerAsync((client, userId, _) => test(client, userId), reset);

    protected async Task _withSchedulerAsync(Func<HttpClient, string, IServiceProvider, Task> test, bool reset = true)
    {
        await ArrangeAsync();
        try
        {
            using var api = new BackerApiFactory(Fixture, SchedulerMode.Enabled);
            var email = UniqueEmail("rules");
            var token = await api.RegisterAndGetTokenAsync(email, Password);
            using var client = api.CreateApiClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await using var context = Fixture.CreateContext();
            var userId = await context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
            await test(client, userId, api.Services);
        }
        finally
        {
            if (reset)
            {
                await Fixture.ResetAsync();
            }
        }
    }


    protected static Task<HttpResponseMessage> _runAsync(HttpClient client, int ruleId)
        => client.PostAsync($"{V1}/rules/{ruleId}/run", null);


    /// <summary>All paths are on one storage, so that rules can depend on each other.</summary>
    protected async Task<int> _addRuleAsync(
        HttpClient client, string userId, string from, string to,
        Rule.RuleOperation operation = Rule.RuleOperation.Copy)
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
            Name = $"{from} to {to}", Comment = "", UserId = userId, Operation = operation,
            SourceEndpointId = source.Id, DestinationEndpointId = destination.Id,
            MaxDestinationAge = TimeSpan.FromDays(1), MinRetryTime = TimeSpan.FromDays(1)
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CreateRuleResult>())!.Id;
    }


    /// <summary>Waits for the rule's job, then reports it as an agent does.</summary>
    protected async Task _finishJobAsync(
        HttpClient client, int ruleId, Job.JobState finalState, bool? changed = null, bool terminal = true)
    {
        await _waitUntilAsync(async () => (await _statesAsync(ruleId)).Contains(Job.JobState.Ready), ruleId);
        await _reportAsync(client, await _setStateAsync(ruleId, Job.JobState.Executing), finalState, terminal, changed);
    }


    protected static Task<HttpResponseMessage> _acquireAsync(HttpClient client)
        => client.PostAsJsonAsync(
            $"{V1}/acquireNextJob", new AcquireParams { Capabilities = "rclone", Owner = Owner, Networks = "" });


    protected static async Task<int> _reportAsync(
        HttpClient client, int jobId, Job.JobState state, bool terminal = true, bool? changed = null)
    {
        var response = await client.PostAsJsonAsync($"{V1}/reportJob", new JobStatus
        {
            JobId = jobId, Owner = Owner, State = state, Terminal = terminal, Changed = changed
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Result>())!.Status;
    }


    protected async Task<int> _setStateAsync(int ruleId, Job.JobState state)
    {
        await using var context = Fixture.CreateContext();
        var job = await context.Jobs.SingleAsync(j => j.FromRuleId == ruleId && j.State == Job.JobState.Ready);
        job.State = state;
        job.Owner = Owner;
        job.LastReported = DateTime.UtcNow;
        await context.SaveChangesAsync();
        return job.Id;
    }


    protected async Task<List<Job.JobState>> _statesAsync(int ruleId)
    {
        await using var context = Fixture.CreateContext();
        return await context.Jobs.Where(j => j.FromRuleId == ruleId)
            .OrderBy(j => j.Id).Select(j => j.State).ToListAsync();
    }


    protected Task _waitForJobsAsync(int ruleId, params Job.JobState[] expected)
        => _waitUntilAsync(async () => (await _statesAsync(ruleId)).SequenceEqual(expected), ruleId);


    protected async Task _jobsStayAsync(int ruleId, params Job.JobState[] expected)
    {
        for (var end = DateTime.UtcNow.AddMilliseconds(700); DateTime.UtcNow < end; await Task.Delay(50))
        {
            (await _statesAsync(ruleId)).Should().Equal(expected);
        }
    }


    protected async Task _waitUntilAsync(Func<Task<bool>> condition, int ruleId)
    {
        for (var end = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < end; await Task.Delay(20))
        {
            if (await condition()) return;
        }

        throw new TimeoutException(
            $"The jobs of rule {ruleId} are: {string.Join(", ", await _statesAsync(ruleId))}");
    }
}
