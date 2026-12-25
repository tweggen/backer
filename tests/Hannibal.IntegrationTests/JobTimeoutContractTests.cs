using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Data;
using Hannibal.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TestSupport.Api;

namespace Hannibal.IntegrationTests;

/// <summary>
/// plan-e2e-test-harness.md Gate 5 AC5 - the server times out silent jobs.
/// The scheduler does that, see <see cref="SchedulerDeterminismTests"/>: a job
/// that has not been reported for 120 seconds becomes DoneFailure, which frees
/// its endpoints. Here is the agents' side: reporting keeps a job alive, and an
/// agent that comes back may keep its job.
///
/// This is the contract the upcoming git engine's heartbeat
/// (plan-git-repo-storage.md §6 "Heartbeat") exists to satisfy: keep
/// LastReported fresh, or the server declares the job dead and frees its
/// endpoints out from under you.
/// </summary>
[Collection(PostgresCollection.Name)]
public class JobTimeoutContractTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string AcquireRoute = "/api/hannibal/v1/acquireNextJob";

    public JobTimeoutContractTests(PostgresFixture fixture) : base(fixture)
    {
    }

    /// <summary>
    /// An Executing job with a fresh
    /// LastReported (now) is NOT timed out by an acquire call: it stays
    /// Executing, stays owned by the same owner, and - because it is still
    /// alive as far as _gatherEndpointAccess is concerned - it still blocks a
    /// Ready job on the same endpoints (acquire returns not-found). This is
    /// the half of the contract the heartbeat exists to satisfy: reporting
    /// keeps you alive.
    /// </summary>
    [SkippableFact]
    public async Task Fresh_executing_job_is_not_timed_out_and_still_blocks_its_endpoints()
    {
        await ArrangeAsync();
        var email = UniqueEmail("timeout-fresh");
        using var client = await CreateAuthenticatedClientAsync(email, Password);
        var userId = await _userIdAsync(email);

        int freshJobId;
        int blockedJobId;

        await using (var context = Fixture.CreateContext())
        {
            var source = new Storage
            {
                UserId = userId, Technology = "local", UriSchema = $"fresh-src-{Guid.NewGuid():N}", IsActive = true
            };
            var destination = new Storage
            {
                UserId = userId, Technology = "smb", UriSchema = $"fresh-dst-{Guid.NewGuid():N}", IsActive = true
            };
            context.Storages.AddRange(source, destination);

            var sourceEndpoint = new Endpoint
            {
                Name = $"fresh-src-ep-{Guid.NewGuid():N}", UserId = userId, Storage = source,
                Path = "/source", IsActive = true
            };
            var destinationEndpoint = new Endpoint
            {
                Name = $"fresh-dst-ep-{Guid.NewGuid():N}", UserId = userId, Storage = destination,
                Path = "/destination", IsActive = true
            };
            context.Endpoints.AddRange(sourceEndpoint, destinationEndpoint);

            var now = DateTime.UtcNow;

            // Fresh: Executing, LastReported = now - well under the 120s
            // threshold.
            var freshJob = new Job
            {
                UserId = userId, Tag = "timeout-fresh", Operation = Rule.RuleOperation.Copy,
                FromRule = _buildRule(userId, "timeout-fresh", sourceEndpoint, destinationEndpoint),
                Owner = "live-agent", State = Job.JobState.Executing,
                StartFrom = now.AddMinutes(-1), EndBy = now.AddDays(1), LastReported = now,
                SourceEndpoint = sourceEndpoint, DestinationEndpoint = destinationEndpoint
            };

            // A second Ready job on the SAME endpoints, which the fresh job
            // should keep blocked.
            var blockedJob = new Job
            {
                UserId = userId, Tag = "timeout-blocked", Operation = Rule.RuleOperation.Copy,
                FromRule = _buildRule(userId, "timeout-blocked", sourceEndpoint, destinationEndpoint),
                Owner = "", State = Job.JobState.Ready,
                StartFrom = now.AddMinutes(-1), EndBy = now.AddDays(1), LastReported = now,
                SourceEndpoint = sourceEndpoint, DestinationEndpoint = destinationEndpoint
            };

            context.Jobs.AddRange(freshJob, blockedJob);
            await context.SaveChangesAsync();
            freshJobId = freshJob.Id;
            blockedJobId = blockedJob.Id;
        }

        var acquire = await _acquireAsync(client, "agent-blocked-by-fresh");
        acquire.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the fresh job is still alive as far as the server knows, so it must keep blocking its endpoints");

        await using (var context = Fixture.CreateContext())
        {
            var freshRow = await context.Jobs.FindAsync(freshJobId);
            freshRow!.State.Should().Be(Job.JobState.Executing,
                "a job reporting within the 120s window must never be timed out");
            freshRow.Owner.Should().Be("live-agent");

            var blockedRow = await context.Jobs.FindAsync(blockedJobId);
            blockedRow!.State.Should().Be(Job.JobState.Ready);
            blockedRow.Owner.Should().Be("");
        }

        await Fixture.ResetAsync();
    }

    /// <summary>
    /// An agent that comes back with its transfer still running keeps the job,
    /// as long as no other job of the rule has been taken since.
    /// </summary>
    [SkippableTheory]
    [InlineData(null, Job.JobState.Executing, Job.JobState.Executing)]
    [InlineData(null, Job.JobState.DoneSuccess, Job.JobState.DoneSuccess)]
    [InlineData(Job.JobState.Ready, Job.JobState.Executing, Job.JobState.Executing)]
    [InlineData(Job.JobState.Executing, Job.JobState.Executing, Job.JobState.DoneFailure)]
    [InlineData(Job.JobState.DoneSuccess, Job.JobState.DoneSuccess, Job.JobState.DoneFailure)]
    public async Task A_late_report_revives_the_job_unless_a_later_one_was_taken(
        Job.JobState? laterJob, Job.JobState reported, Job.JobState expected)
    {
        await _withFailedJobAsync(laterJob, async (client, jobId, laterId) =>
        {
            await _reportAsync(client, jobId, "sleeping-agent", reported);

            await using var context = Fixture.CreateContext();
            (await context.Jobs.FindAsync(jobId))!.State.Should().Be(expected);
            if (laterJob != null)
            {
                (await context.Jobs.FindAsync(laterId))!.State.Should().Be(laterJob, "it belongs to another agent");
            }
        });
    }

    [SkippableFact]
    public async Task Only_a_report_of_the_same_owner_revives_a_job()
    {
        await _withFailedJobAsync(laterState: null, async (client, jobId, _) =>
        {
            await _reportAsync(client, jobId, "some-other-agent", Job.JobState.Executing);

            await using var context = Fixture.CreateContext();
            (await context.Jobs.FindAsync(jobId))!.State.Should().Be(Job.JobState.DoneFailure);
        });
    }

    /// <summary>With the real scheduler: it must not add a job when one comes back.</summary>
    [SkippableFact]
    public async Task The_repetition_waits_for_a_revived_job_and_then_runs()
    {
        await _withFailedJobAsync(Job.JobState.Ready, async (client, jobId, laterId) =>
        {
            await _reportAsync(client, jobId, "sleeping-agent", Job.JobState.Executing);
            (await _acquireAsync(client, "other-agent")).StatusCode.Should().Be(HttpStatusCode.NotFound,
                "the transfer is still running");

            await _reportAsync(client, jobId, "sleeping-agent", Job.JobState.DoneSuccess);
            var acquired = await _acquireAsync(client, "other-agent");
            acquired.StatusCode.Should().Be(HttpStatusCode.OK);
            (await acquired.Content.ReadFromJsonAsync<Job>())!.Id.Should().Be(laterId);

            await Task.Delay(500);
            await using var context = Fixture.CreateContext();
            (await context.Jobs.CountAsync()).Should().Be(2);
        });
    }

    /// <summary>Runs the test against an Api with its real scheduler.</summary>
    private async Task _withFailedJobAsync(Job.JobState? laterState, Func<HttpClient, int, int, Task> test)
    {
        await ArrangeAsync();
        try
        {
            var email = UniqueEmail("late-report");
            using var client = await CreateAuthenticatedClientAsync(email, Password);
            var (jobId, laterId) = await _seedFailedJobAsync(await _userIdAsync(email), laterState);

            using var api = new BackerApiFactory(Fixture, SchedulerMode.Enabled);
            using var schedulingClient = api.CreateApiClient();
            schedulingClient.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            await test(schedulingClient, jobId, laterId);
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }

    private static async Task _reportAsync(HttpClient client, int jobId, string owner, Job.JobState state)
        => (await client.PostAsJsonAsync("/api/hannibal/v1/reportJob",
            new JobStatus { JobId = jobId, Owner = owner, State = state })).EnsureSuccessStatusCode();

    /// <summary>A job as the timeout leaves it, and optionally the rule's next one.</summary>
    private async Task<(int JobId, int LaterId)> _seedFailedJobAsync(string userId, Job.JobState? laterState)
    {
        await using var context = Fixture.CreateContext();
        var storage = new Storage { UserId = userId, Technology = "local", UriSchema = "disk", IsActive = true };
        var source = new Endpoint { Name = "from", UserId = userId, Storage = storage, Path = "/a", IsActive = true };
        var destination = new Endpoint { Name = "to", UserId = userId, Storage = storage, Path = "/b", IsActive = true };
        var rule = _buildRule(userId, "late-report", source, destination);
        rule.MinRetryTime = rule.MaxDestinationAge = TimeSpan.FromDays(1);
        var now = DateTime.UtcNow;

        var ruleState = new RuleState { Rule = rule, ExpiredAfter = now };
        context.RuleStates.Add(ruleState);

        async Task<int> addAsync(Job.JobState state, string owner, DateTime lastReported)
        {
            var job = new Job
            {
                UserId = userId, Tag = "late-report", Operation = Rule.RuleOperation.Copy, FromRule = rule,
                Owner = owner, State = state, StartFrom = now, EndBy = now.AddDays(1), LastReported = lastReported,
                SourceEndpoint = source, DestinationEndpoint = destination
            };
            ruleState.RecentJob = job;
            await context.SaveChangesAsync();
            return job.Id;
        }

        var jobId = await addAsync(Job.JobState.DoneFailure, "sleeping-agent", now.AddMinutes(-3));
        var laterId = laterState switch
        {
            null => 0,
            Job.JobState.Executing => await addAsync(Job.JobState.Executing, "other-agent", now),
            _ => await addAsync(laterState.Value, "", now)
        };
        return (jobId, laterId);
    }

    // ------------------------------------------------------------------
    // Shared helpers (mirrors ConcurrencySafetyTests' private helpers)
    // ------------------------------------------------------------------

    private static async Task<HttpResponseMessage> _acquireAsync(
        HttpClient client, string owner, string capabilities = "rclone", string networks = "")
    {
        var acquireParams = new AcquireParams
        {
            Username = "timeout-test-agent",
            Capabilities = capabilities,
            Owner = owner,
            Networks = networks
        };
        return await client.PostAsJsonAsync(AcquireRoute, acquireParams);
    }

    /// <summary>
    /// Resolves the Identity user id (a GUID string) behind an e-mail that
    /// was just registered through <see cref="ApiIntegrationTestBase.CreateAuthenticatedClientAsync"/>,
    /// exactly like <see cref="ConcurrencySafetyTests"/>'s helper of the same
    /// name - acquisition (and _gatherEndpointAccess) filters by the real
    /// Identity user id, so a placeholder UserId would never be seen.
    /// </summary>
    private async Task<string> _userIdAsync(string email)
    {
        using var scope = Api.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = await userManager.FindByEmailAsync(email);
        user.Should().NotBeNull();
        return user!.Id;
    }

    private static Rule _buildRule(string userId, string tagPrefix, Endpoint source, Endpoint destination) => new()
    {
        Name = $"{tagPrefix}-rule-{Guid.NewGuid():N}", Comment = "", UserId = userId,
        SourceEndpoint = source, DestinationEndpoint = destination,
        Operation = Rule.RuleOperation.Copy
    };
}
