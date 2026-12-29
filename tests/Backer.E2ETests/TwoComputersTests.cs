using System.Net.Http.Json;
using Backer.E2ETests.TestSupport;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TestSupport.Agent;
using TestSupport.Api;
using Tools;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;

namespace Backer.E2ETests;

/// <summary>
/// Gate 2.3 of plan-computers.md: one account, two computers, and the same folders on both. The
/// wrong one would back up other files, and with a Sync delete the right ones.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class TwoComputersTests : IDisposable
{
    private readonly PostgresFixture _fixture;
    private readonly string _folder = Directory.CreateTempSubdirectory("backer-two-computers-").FullName;

    public TwoComputersTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
        {
            // git makes some of its files read-only, which Windows would not delete.
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_folder, recursive: true);
    }


    [SkippableFact]
    public async Task EachAgent_DoesOnlyTheJobsForFoldersOfItsComputer()
    {
        _fixture.SkipIfUnavailable();
        await _fixture.ResetAsync();
        await using var harness = await FullLoopHarness.StartAsync(_fixture);
        var pc = harness.Agent;
        using var laptop = await harness.StartOtherAgentAsync(Guid.NewGuid());
        await pc.WaitForHubStateAsync(HubConnectionState.Connected);
        await laptop.WaitForHubStateAsync(HubConnectionState.Connected);
        await harness.WaitForAsync(async context => await context.Computers.CountAsync() == 2 ? "" : null, "both computers");

        // Everything exists on both computers, at the same place.
        var source = _createRepository("from.git", withCommit: true);
        var destination = _createRepository("to.git", withCommit: false);
        var nas = await _createStorageAsync(harness, "nas", "smb", "nas");
        var ofPc = await _createStorageAsync(harness, "pc", "local", _folder);
        var ofLaptop = await _createStorageAsync(harness, "laptop", "local", _folder);
        var repositories = await _createStorageAsync(harness, "repositories", "git", _folder);
        await _createRuleAsync(harness, Rule.RuleOperation.Copy, (ofPc, ""), (nas, "pc"));
        await _createRuleAsync(harness, Rule.RuleOperation.Sync, (ofLaptop, ""), (nas, "laptop"));
        await _createRuleAsync(harness, Rule.RuleOperation.Copy, (repositories, "from.git"), (repositories, "to.git"));

        // Nobody has said yet whose folders these are.
        await _waitForJobsAsync(harness, Job.JobState.Ready);
        foreach (var agent in new[] { pc, laptop })
        {
            await _untilAsync(() => agent.Service.GetState().StoragesWithoutComputer
                .SequenceEqual(["laptop", "pc", "repositories"]));
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
        await _waitForJobsAsync(harness, Job.JobState.Ready);
        _transfersOf(pc).Concat(_transfersOf(laptop)).Should().BeEmpty();

        await _chooseAsync(harness, ofPc, pc);
        await _chooseAsync(harness, ofLaptop, laptop);
        await _chooseAsync(harness, repositories, laptop);

        await _waitForJobsAsync(harness, Job.JobState.DoneSuccess);
        _transfersOf(pc).Should().ContainSingle().Which.Should().StartWith("/sync/copy pc:").And.EndWith(" nas:/pc");
        _transfersOf(laptop).Should().ContainSingle().Which.Should().StartWith("/sync/sync laptop:").And.EndWith(" nas:/laptop");
        GitFixtureRepo.ForEachRef(destination).Should().Contain(GitFixtureRepo.ForEachRef(source));
        _hasMirrored(laptop).Should().BeTrue();
        _hasMirrored(pc).Should().BeFalse();
        foreach (var agent in new[] { pc, laptop })
        {
            await _untilAsync(() => agent.Service.GetState().StoragesWithoutComputer.Count == 0);
        }
    }


    private static IEnumerable<string> _transfersOf(AgentHostFactory agent) => agent.Stub.Requests
        .Where(r => r.Path is "/sync/copy" or "/sync/sync")
        .Select(r => $"{r.Path} {r.GetString("srcFs")} {r.GetString("dstFs")}");

    private static bool _hasMirrored(AgentHostFactory agent)
        // Looking for the version of git also leaves something there.
        => Directory.EnumerateDirectories(agent.GitCacheDirectory).Any(d => Path.GetFileName(d) != ".runs");

    private string _createRepository(string name, bool withCommit)
    {
        var bare = Path.Combine(_folder, name);
        GitFixtureRepo.InitBare(bare);
        if (withCommit)
        {
            var work = Path.Combine(_folder, "work");
            GitFixtureRepo.CloneToWorkdir(bare, work);
            GitFixtureRepo.CreateOrphanBranch(work, "main");
            GitFixtureRepo.Commit(work, "a.txt", "hello", "init");
            GitFixtureRepo.Push(work, "refs/heads/*:refs/heads/*");
        }

        return bare;
    }

    private static async Task _waitForJobsAsync(FullLoopHarness harness, Job.JobState state)
        => await harness.WaitForAsync(async context =>
        {
            var states = await context.Jobs.Select(j => j.State).ToListAsync();
            return states.Count == 3 && states.All(s => s == state) ? "" : null;
        }, $"three jobs to be {state}");

    /// <summary>As the website does.</summary>
    private static async Task _chooseAsync(FullLoopHarness harness, int storageId, AgentHostFactory agent)
    {
        var route = $"/api/hannibal/v1/storages/{storageId}";
        var storage = (await harness.Client.GetFromJsonAsync<Storage>(route))!;
        storage.ComputerId = (await agent.Services.GetRequiredService<IComputerIdentifier>().GetAsync(default))!.Id;
        (await harness.Client.PutAsJsonAsync(route, storage)).EnsureSuccessStatusCode();
    }

    private static async Task<int> _createStorageAsync(
        FullLoopHarness harness, string name, string technology, string host)
        => (await _postAsync<CreateStorageResult>(harness, "storages",
            new Storage { Technology = technology, UriSchema = name, Host = host, IsActive = true })).Id;

    private static async Task _createRuleAsync(FullLoopHarness harness, Rule.RuleOperation operation,
        (int StorageId, string Path) source, (int StorageId, string Path) destination)
    {
        async Task<int> EndpointAsync((int StorageId, string Path) at) =>
            (await _postAsync<CreateEndpointResult>(harness, "endpoints", new Endpoint
            {
                Name = $"{at.StorageId}-{at.Path}", StorageId = at.StorageId, Path = at.Path, IsActive = true
            })).Id;

        await _postAsync<CreateRuleResult>(harness, "rules", new Rule
        {
            Name = $"{source}", Operation = operation,
            SourceEndpointId = await EndpointAsync(source), DestinationEndpointId = await EndpointAsync(destination),
            MaxDestinationAge = TimeSpan.FromHours(1), MinRetryTime = TimeSpan.FromMinutes(15),
            DailyTriggerTime = TimeSpan.FromHours(3)
        });
    }

    private static async Task<T> _postAsync<T>(FullLoopHarness harness, string route, object content)
    {
        var response = await harness.Client.PostAsJsonAsync("/api/hannibal/v1/" + route, content);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task _untilAsync(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(end, "this should have happened by now");
            await Task.Delay(50);
        }
    }
}
