using Microsoft.AspNetCore.SignalR.Client;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using TestSupport.Api;
using TestSupport.RClone;
using Xunit;

namespace Backer.E2ETests;

/// <summary>
/// Gate 3 acceptance: a rule created over REST becomes a job, the agent
/// acquires it, rclone is asked to do the transfer, and the result lands back
/// in PostgreSQL - all asserted on real rows and real recorded RC calls.
/// </summary>
[Collection(PostgresCollection.Name)]
public class FullLoopTests
{
    private readonly PostgresFixture _fixture;

    public FullLoopTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<FullLoopHarness> ArrangeAsync()
    {
        _fixture.SkipIfUnavailable();
        await _fixture.ResetAsync();
        return await FullLoopHarness.StartAsync(_fixture);
    }

    /// <summary>
    /// Creates two local storages, an endpoint on each, and a rule between
    /// them. Returns the rule id.
    /// </summary>
    private static async Task<int> CreateCopyRuleAsync(
        FullLoopHarness harness,
        string sourcePath = "Documents/Work",
        string destinationPath = "Backups/Daily",
        string sourceBasePath = "",
        string destinationBasePath = "",
        TimeSpan? minRetryTime = null)
    {
        var source = await CreateStorageAsync(harness, "e2esource", sourceBasePath);
        var destination = await CreateStorageAsync(harness, "e2edest", destinationBasePath);

        var sourceEndpoint = await CreateEndpointAsync(harness, source, sourcePath);
        var destinationEndpoint = await CreateEndpointAsync(harness, destination, destinationPath);

        var response = await harness.Client.PostAsJsonAsync(
            "/api/hannibal/v1/rules",
            new Rule
            {
                Name = "e2e copy rule",
                SourceEndpointId = sourceEndpoint,
                DestinationEndpointId = destinationEndpoint,
                Operation = Rule.RuleOperation.Copy,
                MaxDestinationAge = TimeSpan.FromHours(1),
                MinRetryTime = minRetryTime ?? TimeSpan.FromMinutes(15),
                MaxTimeAfterSourceModification = TimeSpan.FromMinutes(30),
                DailyTriggerTime = TimeSpan.FromHours(3)
            });

        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<CreateRuleResult>();
        return created!.Id;
    }

    private static async Task<int> CreateStorageAsync(
        FullLoopHarness harness, string uriSchema, string basePath)
    {
        var response = await harness.Client.PostAsJsonAsync(
            "/api/hannibal/v1/storages",
            new Storage
            {
                Technology = "local",
                UriSchema = uriSchema,
                Host = basePath,
                ComputerId = await harness.GetComputerIdAsync(),
                IsActive = true
            });

        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<CreateStorageResult>();
        return created!.Id;
    }

    private static async Task<int> CreateEndpointAsync(
        FullLoopHarness harness, int storageId, string path)
    {
        var response = await harness.Client.PostAsJsonAsync(
            "/api/hannibal/v1/endpoints",
            new Endpoint
            {
                Name = $"e2e-{storageId}-{path.Replace('/', '-')}",
                StorageId = storageId,
                Path = path,
                IsActive = true
            });

        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<CreateEndpointResult>();
        return created!.Id;
    }

    /// <summary>rclone distinguishes upper and lower case, so the second one is a new name too.</summary>
    [SkippableFact]
    public async Task ARenamedStorage_ReachesTheRunningAgent()
    {
        await using var harness = await ArrangeAsync();
        // Only then it hears of changes. Otherwise it learns the name with the next job.
        await harness.Agent.WaitForHubStateAsync(HubConnectionState.Connected);
        var id = await CreateStorageAsync(harness, "before", "");
        var configFile = Path.Combine(harness.Agent.RCloneConfigDirectory, "backer-rclone.conf");

        foreach (var name in new[] { "renamed", "Renamed" })
        {
            var storage = (await harness.Client.GetFromJsonAsync<Storage>($"/api/hannibal/v1/storages/{id}"))!;
            storage.UriSchema = name;
            (await harness.Client.PutAsJsonAsync($"/api/hannibal/v1/storages/{id}", storage)).EnsureSuccessStatusCode();

            var end = DateTime.UtcNow.AddSeconds(20);
            string[] remotes;
            do
            {
                await Task.Delay(100);
                remotes = (await File.ReadAllLinesAsync(configFile)).Where(line => line.StartsWith('[')).ToArray();
            } while (!remotes.Contains($"[{name}]") && DateTime.UtcNow < end);

            remotes.Should().Equal($"[{name}]");
        }

        await harness.Agent.WaitForStateAsync(WorkerRClone.Models.RCloneServiceState.ServiceState.Running);
    }

    [SkippableFact]
    public async Task ARuleCreatedOverRest_BecomesAJobTheAgentRunsAndReports()
    {
        await using var harness = await ArrangeAsync();

        var ruleId = await CreateCopyRuleAsync(harness);

        /*
         * The scheduler creates the job; the agent acquires it and asks rclone
         * to copy. The recorded RC call is the contract between Backer and
         * rclone, so it is asserted directly.
         */
        var copy = await harness.Stub.WaitForRequestAsync(
            "/sync/copy", timeout: TimeSpan.FromSeconds(60));

        copy.GetString("srcFs").Should().Be("e2esource:/Documents/Work");
        copy.GetString("dstFs").Should().Be("e2edest:/Backups/Daily");

        var job = await harness.WaitForAsync(
            async context => await context.Jobs
                .Where(j => j.FromRuleId == ruleId && j.State == Job.JobState.DoneSuccess)
                .FirstOrDefaultAsync(),
            "the job to be reported as DoneSuccess");

        job.Operation.Should().Be(Rule.RuleOperation.Copy);
        job.Owner.Should().BeEmpty(
            "ReportJobAsync releases the job when it completes (HannibalServiceJobs.cs:376-377)");
    }

    /// <summary>
    /// BAK-97: the paths of endpoints are relative to the base path of their
    /// local storage. <c>LocalStorageTests</c> has the other forms of paths.
    /// </summary>
    [SkippableFact]
    public async Task TheBasePathOfALocalStorage_IsPartOfWhatRcloneGets()
    {
        await using var harness = await ArrangeAsync();

        // The agent only uses base paths that exist.
        var root = Directory.CreateTempSubdirectory("backer-e2e-");
        try
        {
            var source = root.CreateSubdirectory("Büro Daten").FullName.Replace('\\', '/');
            var destination = root.CreateSubdirectory("backup").FullName.Replace('\\', '/');
            await CreateCopyRuleAsync(harness, "Fotos 2024/Äpfel", "Backups/Daily", source + "/", destination);

            var copy = await harness.Stub.WaitForRequestAsync("/sync/copy", timeout: TimeSpan.FromSeconds(60));

            copy.GetString("srcFs").Should().Be($"e2esource:{source}/Fotos 2024/Äpfel");
            copy.GetString("dstFs").Should().Be($"e2edest:{destination}/Backups/Daily");
        }
        finally
        {
            root.Delete(true);
        }
    }

    /// <summary>
    /// The first test in the codebase to exercise SignalR end to end rather
    /// than against a recording fake: the API runs its real hub
    /// (<c>Api/Program.cs:167</c>) and the agent genuinely connects to it.
    ///
    /// <para>This is how the agent hears about work promptly. Its own polling
    /// safety net only fires every 120 seconds
    /// (<c>RCloneService.cs:64</c>).</para>
    /// </summary>
    [SkippableFact]
    public async Task TheAgentIsConnectedToTheRealSignalRHub()
    {
        await using var harness = await ArrangeAsync();

        await harness.Agent.WaitForHubStateAsync(HubConnectionState.Connected);

        harness.Agent.HannibalConnection.State.Should().Be(HubConnectionState.Connected);

        /*
         * And the notification actually moves work: the copy must arrive well
         * inside the 120-second poll interval, so it cannot have come from the
         * safety net.
         */
        await CreateCopyRuleAsync(harness);

        await harness.Stub.WaitForRequestAsync("/sync/copy", timeout: TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// How a storage reaches rclone: the agent writes <c>backer-rclone.conf</c>
    /// itself (<c>RCloneService.cs:691</c>) and never calls the RC
    /// <c>config/create</c>. The section name is the storage's
    /// <c>UriSchema</c>, which is what makes the <c>remote:/path</c> URIs
    /// resolve.
    /// </summary>
    [SkippableFact]
    public async Task EachStorageBecomesASectionOfTheRcloneConfigFile()
    {
        await using var harness = await ArrangeAsync();

        await CreateCopyRuleAsync(harness);

        await harness.Stub.WaitForRequestAsync("/sync/copy", timeout: TimeSpan.FromSeconds(60));

        var configFile = Path.Combine(
            harness.Agent.RCloneConfigDirectory, "backer-rclone.conf");
        var config = await File.ReadAllTextAsync(configFile);

        config.Should().Contain("[e2esource]").And.Contain("[e2edest]");
        config.Should().Contain("type = local", "the local provider declares type=local");

        harness.Stub.RequestsFor("/config/create").Should().BeEmpty(
            "the agent configures rclone through the file, not the RC API");
    }

    /// <summary>
    /// A transfer that fails as a whole is recorded, and its rule tries again after
    /// MinRetryTime with a new job. The same job would otherwise come back at once,
    /// and forever if the source does not exist.
    /// </summary>
    [SkippableFact]
    public async Task AFailedTransferIsTriedAgain_AfterTheMinimumRetryTime()
    {
        await using var harness = await ArrangeAsync();
        harness.Stub.Script.EnqueueJob(
            b => (b.Error, b.Stats) = ("directory not found", new StubStats { Errors = 1 }));

        var ruleId = await CreateCopyRuleAsync(harness, minRetryTime: TimeSpan.FromSeconds(10));

        var second = await harness.WaitForAsync(
            async context => await context.Jobs
                .Where(j => j.FromRuleId == ruleId && j.State == Job.JobState.DoneSuccess)
                .FirstOrDefaultAsync(),
            "the second attempt to succeed");

        var first = await harness.WithContextAsync(
            context => context.Jobs.SingleAsync(j => j.FromRuleId == ruleId && j.Id != second.Id));
        first.State.Should().Be(Job.JobState.DoneFailure);
        second.StartFrom.Should().BeOnOrAfter(first.LastReported.AddSeconds(10));
        harness.Stub.RequestsFor("/sync/copy").Should().HaveCount(2);
    }

    /// <summary>
    /// While this agent was away, its job was given up and the repetition went to
    /// another computer. It must stop its transfer, two of them would write to the
    /// same destination.
    /// </summary>
    [SkippableFact]
    public async Task ATransferIsStopped_WhenItsJobWasGivenToAnotherAgent()
    {
        await using var harness = await ArrangeAsync();
        harness.Stub.Script.EnqueueStall();
        var ruleId = await CreateCopyRuleAsync(harness);
        await harness.Stub.WaitForRequestAsync("/sync/copy", timeout: TimeSpan.FromSeconds(60));

        await harness.WithContextAsync(async context =>
        {
            var job = await context.Jobs.SingleAsync(j => j.FromRuleId == ruleId);
            job.State = Job.JobState.DoneFailure;
            context.Jobs.Add(new Job
            {
                UserId = job.UserId, Tag = job.Tag, Operation = job.Operation, FromRuleId = ruleId,
                Owner = "another-computer", State = Job.JobState.Executing,
                StartFrom = job.StartFrom, EndBy = job.EndBy, LastReported = DateTime.UtcNow,
                SourceEndpointId = job.SourceEndpointId, DestinationEndpointId = job.DestinationEndpointId
            });
            return await context.SaveChangesAsync();
        });

        await harness.Stub.WaitForRequestAsync("/job/stop", timeout: TimeSpan.FromSeconds(30));
        harness.Stub.RequestsFor("/sync/copy").Should().ContainSingle();
    }

    /// <summary>
    /// The agent's login ends every two seconds here: while it transfers, while its
    /// connection to the hub is open, and before it connects again. It logs in anew each
    /// time and nobody notices.
    /// </summary>
    [SkippableFact]
    public async Task AnAgentWhoseLoginExpires_CarriesOn()
    {
        _fixture.SkipIfUnavailable();
        await _fixture.ResetAsync();
        var lifetime = TimeSpan.FromSeconds(2);
        await using var harness = await FullLoopHarness.StartAsync(_fixture, agentTokenLifetime: lifetime);
        var behaviour = harness.Stub.Script.Default;
        behaviour.NeverFinish = true;

        var ruleId = await CreateCopyRuleAsync(harness);
        await harness.Stub.WaitForRequestAsync("/sync/copy", timeout: TimeSpan.FromSeconds(60));
        var firstReport = (await harness.WaitForAsync(
            context => context.Jobs.FirstOrDefaultAsync(j => j.State == Job.JobState.Executing),
            "the job to run")).LastReported;

        await harness.WaitForAsync(
            context => context.Jobs.FirstOrDefaultAsync(j =>
                j.State == Job.JobState.Executing && j.LastReported > firstReport + 2 * lifetime),
            "a report made after the login has expired");

        await harness.Agent.HannibalConnection.StopAsync();
        await harness.Agent.WaitForHubStateAsync(HubConnectionState.Connected);

        harness.Stub.RequestsFor("/sync/copy").Should().ContainSingle("the transfer was not interrupted");
        (await harness.WithContextAsync(context => context.Jobs.SingleAsync()))
            .FromRuleId.Should().Be(ruleId);
    }
}
