using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Models;
using Hannibal.Services;
using Microsoft.EntityFrameworkCore;
using TestSupport.Api;
using Xunit;

namespace Hannibal.IntegrationTests;

/// <summary>
/// Nobody reads a folder that is being written to. Asking for a job is not the only way
/// into it: agents also come back to a job, and people move endpoints.
/// </summary>
[Collection(PostgresCollection.Name)]
public class FoldersInUseTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string V1 = "/api/hannibal/v1";

    public FoldersInUseTests(PostgresFixture fixture) : base(fixture)
    {
    }


    /// <summary>
    /// The server gave up on an agent, and another job got the folder. When the agent
    /// comes back with its transfer still running, that has to stop.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_silent_agent_does_not_get_back_into_a_folder_in_use(bool isWriterSilent) => _runAsync(async world =>
    {
        var (silent, running) = isWriterSilent ? (world.WriterId, world.ReaderId) : (world.ReaderId, world.WriterId);
        await _setJobAsync(silent, Job.JobState.DoneFailure, "silent-agent");
        await _setJobAsync(running, Job.JobState.Executing, "other-agent");

        (await _reportAsync(world.Client, silent, "silent-agent", Job.JobState.Executing)).Should().Be(-1);
        (await _jobAsync(silent)).State.Should().Be(Job.JobState.DoneFailure);

        // As soon as the folder is free again, nothing speaks against it.
        await _reportAsync(world.Client, running, "other-agent", Job.JobState.DoneSuccess);
        (await _reportAsync(world.Client, silent, "silent-agent", Job.JobState.Executing)).Should().Be(0);
        (await _jobAsync(silent)).State.Should().Be(Job.JobState.Executing);
    });


    [SkippableFact]
    public Task A_silent_agent_coming_back_while_another_asks_does_not_meet_it() => _runAsync(async world =>
    {
        for (var round = 0; round < 40; round++)
        {
            await _setJobAsync(world.WriterId, Job.JobState.DoneFailure, "silent-agent");
            await _setJobAsync(world.ReaderId, Job.JobState.Ready, "");

            var acquiring = _acquireAsync(world.Client);
            await Task.Delay(round % 8);
            await Task.WhenAll(acquiring,
                _reportAsync(world.Client, world.WriterId, "silent-agent", Job.JobState.Executing));

            new[] { await _jobAsync(world.WriterId), await _jobAsync(world.ReaderId) }
                .Count(j => j.State == Job.JobState.Executing).Should().Be(1, $"this is round {round}");
        }
    });


    /// <summary>
    /// An agent can report the same failure twice. By the second time somebody else may
    /// have the job, and it must not be handed out once more.
    /// </summary>
    [SkippableTheory]
    [InlineData(Job.JobState.DoneFailure)]
    [InlineData(Job.JobState.DoneSuccess)]
    [InlineData(Job.JobState.Executing)]
    public Task A_former_owner_cannot_report_a_job(Job.JobState reported) => _runAsync(async world =>
    {
        await _setJobAsync(world.WriterId, Job.JobState.Executing, "new-agent");

        (await _reportAsync(world.Client, world.WriterId, "old-agent", reported)).Should().Be(-1);

        var job = await _jobAsync(world.WriterId);
        job.State.Should().Be(Job.JobState.Executing);
        job.Owner.Should().Be("new-agent");
    });


    [SkippableFact]
    public Task An_import_does_not_move_an_endpoint_in_use() => _runAsync(async world =>
    {
        var config = await world.Client.GetStringAsync(V1 + "/config/export?includePasswords=false&includeInactive=false");
        config.Should().Contain("\"/shared\"");
        var moved = config.Replace("\"/shared\"", "\"/elsewhere\"");

        await _setJobAsync(world.WriterId, Job.JobState.Executing, "an-agent");
        (await _importAsync(world.Client, moved)).Warnings.Should().ContainSingle(w => w.Contains("in use"));
        (await _sharedPathAsync(world)).Should().Be("/shared");

        await _reportAsync(world.Client, world.WriterId, "an-agent", Job.JobState.DoneSuccess);
        (await _importAsync(world.Client, moved)).Warnings.Should().BeEmpty();
        (await _sharedPathAsync(world)).Should().Be("/elsewhere");
    });


    /// <summary>Whatever comes first, agent and server mean the same folder.</summary>
    [SkippableFact]
    public Task An_endpoint_moved_while_an_agent_takes_the_job_is_the_same_for_both() => _runAsync(async world =>
    {
        var endpoint = (await world.Client.GetFromJsonAsync<List<Endpoint>>(V1 + "/endpoints"))!
            .Single(e => e.Id == world.SharedEndpointId);
        await _setJobAsync(world.ReaderId, Job.JobState.DoneSuccess, "");

        for (var round = 0; round < 40; round++)
        {
            await _setJobAsync(world.WriterId, Job.JobState.Ready, "");
            endpoint.Path = $"/moved-{round}";

            var acquiring = _acquireAsync(world.Client);
            await Task.Delay(round % 8);
            var moving = world.Client.PutAsJsonAsync($"{V1}/endpoints/{endpoint.Id}", endpoint);
            await Task.WhenAll(acquiring, moving);

            var job = await (await acquiring).Content.ReadFromJsonAsync<Job>();
            job!.DestinationEndpoint.Path.Should().Be(await _sharedPathAsync(world), $"this is round {round}");
        }
    });


    private sealed record World(HttpClient Client, int WriterId, int ReaderId, int SharedEndpointId);

    /// <summary>One job that writes to /shared, and one that reads it.</summary>
    private async Task _runAsync(Func<World, Task> test)
    {
        await ArrangeAsync();
        try
        {
            var email = UniqueEmail("folders-in-use");
            using var client = await CreateAuthenticatedClientAsync(email, Password);

            await using var context = Fixture.CreateContext();
            var userId = await context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();

            Endpoint EndpointOf(string name) => new()
            {
                UserId = userId, Name = name, Path = "/" + name, IsActive = true,
                Storage = new Storage { UserId = userId, Technology = "smb", UriSchema = name, IsActive = true }
            };

            Job JobOf(string name, Endpoint source, Endpoint destination) => new()
            {
                UserId = userId, Tag = name, Operation = Rule.RuleOperation.Copy, Owner = "", State = Job.JobState.Ready,
                StartFrom = DateTime.UtcNow, EndBy = DateTime.UtcNow.AddDays(1), LastReported = DateTime.UtcNow,
                SourceEndpoint = source, DestinationEndpoint = destination,
                FromRule = new Rule
                {
                    UserId = userId, Name = name, Comment = "", Operation = Rule.RuleOperation.Copy,
                    SourceEndpoint = source, DestinationEndpoint = destination
                }
            };

            var shared = EndpointOf("shared");
            var writer = JobOf("writer", EndpointOf("source"), shared);
            var reader = JobOf("reader", shared, EndpointOf("destination"));
            context.Jobs.AddRange(writer, reader);
            await context.SaveChangesAsync();

            await test(new World(client, writer.Id, reader.Id, shared.Id));
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }

    private async Task _setJobAsync(int id, Job.JobState state, string owner)
    {
        await using var context = Fixture.CreateContext();
        await context.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(set => set
            .SetProperty(j => j.State, state).SetProperty(j => j.Owner, owner)
            .SetProperty(j => j.LastReported, DateTime.UtcNow));
    }

    private async Task<Job> _jobAsync(int id)
    {
        await using var context = Fixture.CreateContext();
        return await context.Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
    }

    private async Task<string> _sharedPathAsync(World world)
    {
        await using var context = Fixture.CreateContext();
        return await context.Endpoints.Where(e => e.Id == world.SharedEndpointId).Select(e => e.Path).SingleAsync();
    }

    private static Task<HttpResponseMessage> _acquireAsync(HttpClient client) => client.PostAsJsonAsync(
        V1 + "/acquireNextJob", new AcquireParams { Owner = "an-agent", Capabilities = "rclone", Networks = "" });

    private static async Task<int> _reportAsync(HttpClient client, int jobId, string owner, Job.JobState state)
    {
        var response = await client.PostAsJsonAsync(V1 + "/reportJob",
            new JobStatus { JobId = jobId, Owner = owner, State = state });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Result>())!.Status;
    }

    private static async Task<ImportResult> _importAsync(HttpClient client, string config)
    {
        var response = await client.PostAsJsonAsync(V1 + "/config/import",
            new ConfigImportRequest { ConfigJson = config, MergeStrategy = MergeStrategy.UpdateExisting });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ImportResult>())!;
    }
}
