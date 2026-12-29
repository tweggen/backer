using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal;
using Hannibal.Client;
using Hannibal.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TestSupport.Api;
using Tools;
using WorkerRClone.Models;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;

namespace Backer.E2ETests;

/// <summary>
/// Step 2 of plan-multi-user-security.md with everything real but rclone: the
/// scheduler and the hub serve two users, the agent works for one of them.
/// </summary>
[Collection(PostgresCollection.Name)]
public class TwoUsersTests
{
    private readonly PostgresFixture _fixture;

    public TwoUsersTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }


    [SkippableFact]
    public async Task TheAgentOfOneUser_GetsNothingOfTheOther()
    {
        _fixture.SkipIfUnavailable();
        await _fixture.ResetAsync();
        await using var harness = await FullLoopHarness.StartAsync(_fixture);

        var otherEmail = _uniqueEmail();
        var otherToken = await harness.Api.RegisterAndGetTokenAsync(otherEmail, FullLoopHarness.Password);
        using var otherClient = harness.Api.CreateApiClient();
        otherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherToken);

        var seenByOther = new ConcurrentQueue<string>();
        var seenByAnonymous = new ConcurrentQueue<string>();
        await using var other = await harness.ConnectToHubAsync(otherToken, c => _record(c, seenByOther));
        await using var anonymous = await harness.ConnectToHubAsync(null, c => _record(c, seenByAnonymous));
        await harness.Agent.WaitForHubStateAsync(HubConnectionState.Connected);

        // Everybody is told to look for work once when connecting.
        await _untilAsync(() => seenByOther.Count == 1 && seenByAnonymous.Count == 1, "the first event");
        seenByOther.Concat(seenByAnonymous).Should().OnlyContain(e => e == "NewJobAvailable");
        seenByOther.Clear();
        seenByAnonymous.Clear();

        // The other user's rule comes first, so its job is there when the agent asks.
        var otherRuleId = await _createRuleAsync(otherClient, "other", null);
        var otherJob = await harness.WaitForAsync(
            context => context.Jobs.FirstOrDefaultAsync(j => j.FromRuleId == otherRuleId), "the other user's job");
        var ownRuleId = await _createRuleAsync(harness.Client, "own", await harness.GetComputerIdAsync());
        var ownJob = await harness.WaitForAsync(
            context => context.Jobs.FirstOrDefaultAsync(
                j => j.FromRuleId == ownRuleId && j.State == Job.JobState.DoneSuccess), "the own job to be done");

        // The scheduler gives each job to the owner of its rule.
        otherJob.UserId.Should().Be(await _userIdAsync(harness, otherEmail));
        ownJob.UserId.Should().Be(await _userIdAsync(harness, harness.UserEmail));

        // Only one of the two was run, and only one user's storages reached rclone.
        (await harness.WithContextAsync(context => context.Jobs.SingleAsync(j => j.Id == otherJob.Id)))
            .State.Should().Be(Job.JobState.Ready);
        var config = await File.ReadAllTextAsync(
            Path.Combine(harness.Agent.RCloneConfigDirectory, "backer-rclone.conf"));
        config.Should().Contain("[ownsource]").And.NotContain("other");
        using (var scope = harness.Agent.Services.CreateScope())
        {
            var storages = await scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>()
                .GetStoragesAsync(CancellationToken.None);
            storages.Select(s => s.UriSchema).Should().BeEquivalentTo("ownsource", "owndest");
        }

        // Events: an agent without a login hears of every job, a user only of their own.
        var done = $"JobUpdated {ownJob.Id} DoneSuccess";
        await _untilAsync(() => seenByAnonymous.Contains(done), "the anonymous connection to hear of the job");
        seenByAnonymous.Should().Contain("NewJobAvailable");
        seenByOther.Should().Contain("NewJobAvailable").And.NotContain(e => e.StartsWith("JobUpdated"));
    }


    /// <summary>
    /// rclone runs with the storages of the account the agent started with, so
    /// another one takes effect only after a restart.
    /// </summary>
    [SkippableFact]
    public async Task ANewAgent_IsOnTheHubOnceItsAccountIsEntered_AndKeepsThatAccount()
    {
        _fixture.SkipIfUnavailable();
        await _fixture.ResetAsync();
        await using var harness = await FullLoopHarness.StartAsync(_fixture, accountIsEntered: false);
        var otherEmail = _uniqueEmail();
        await harness.Api.RegisterAndGetTokenAsync(otherEmail, FullLoopHarness.Password);

        var probes = new ConcurrentQueue<string>();
        harness.Agent.HannibalConnection.On<string>("Probe", email => probes.Enqueue(email));
        async Task ProbeAsync(string email) => await harness.Api.Services
            .GetRequiredService<IHubContext<HannibalHub>>()
            .Clients.User(await _userIdAsync(harness, email)).SendAsync("Probe", email);
        async Task<string> AgentsUserAsync()
        {
            using var scope = harness.Agent.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>()
                .GetUserAsync(-1, CancellationToken.None))!.Email!;
        }

        await Task.Delay(500);
        harness.Agent.HannibalConnection.State.Should().NotBe(
            HubConnectionState.Connected, "without an account there is no login");

        (await harness.EnterAccountAsync(harness.UserEmail)).Should().BeEmpty();
        await harness.Agent.WaitForStateAsync(RCloneServiceState.ServiceState.Running);
        await _untilAsync(async () =>
        {
            await ProbeAsync(harness.UserEmail);
            return probes.Contains(harness.UserEmail);
        }, "the agent to connect as the entered account");

        (await harness.EnterAccountAsync(otherEmail)).Should().Contain("Restart");
        await _untilAsync(
            () => harness.Agent.Services.GetRequiredService<IConfiguration>()["RCloneService:BackerUsername"] == otherEmail,
            "the agent to read its new configuration");

        // Even when it has to log in again, both for the API and for the hub.
        harness.Agent.Services.GetRequiredService<IStaticTokenProvider>().SetToken("");
        (await AgentsUserAsync()).Should().Be(harness.UserEmail);
        await harness.Agent.HannibalConnection.StopAsync();
        probes.Clear();
        await _untilAsync(async () =>
        {
            await ProbeAsync(otherEmail);
            await ProbeAsync(harness.UserEmail);
            return probes.Contains(harness.UserEmail);
        }, "the agent to connect again");
        probes.Should().NotContain(otherEmail);
    }


    private static void _record(HubConnection connection, ConcurrentQueue<string> events)
    {
        connection.On("NewJobAvailable", () => events.Enqueue("NewJobAvailable"));
        connection.On<int, string>("JobUpdated", (id, state) => events.Enqueue($"JobUpdated {id} {state}"));
    }

    private static string _uniqueEmail() => $"other-{Guid.NewGuid():N}@example.invalid";

    private static Task<string> _userIdAsync(FullLoopHarness harness, string email) => harness.WithContextAsync(
        context => context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync());

    private static Task _untilAsync(Func<bool> condition, string describe)
        => _untilAsync(() => Task.FromResult(condition()), describe);

    private static async Task _untilAsync(Func<Task<bool>> condition, string describe)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {describe}.");
            }

            await Task.Delay(100);
        }
    }


    private static async Task<int> _createRuleAsync(HttpClient client, string name, string? computerId)
    {
        async Task<T> PostAsync<T>(string route, object content)
        {
            var response = await client.PostAsJsonAsync("/api/hannibal/v1/" + route, content);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }

        async Task<int> EndpointAsync(string role)
        {
            var storage = await PostAsync<CreateStorageResult>("storages",
                new Storage { Technology = "local", UriSchema = name + role, ComputerId = computerId, IsActive = true });
            return (await PostAsync<CreateEndpointResult>("endpoints",
                new Endpoint { Name = name + role, StorageId = storage.Id, Path = role, IsActive = true })).Id;
        }

        return (await PostAsync<CreateRuleResult>("rules", new Rule
        {
            Name = name,
            SourceEndpointId = await EndpointAsync("source"),
            DestinationEndpointId = await EndpointAsync("dest"),
            Operation = Rule.RuleOperation.Copy,
            MaxDestinationAge = TimeSpan.FromHours(1),
            MinRetryTime = TimeSpan.FromMinutes(15),
            DailyTriggerTime = TimeSpan.FromHours(3)
        })).Id;
    }
}
