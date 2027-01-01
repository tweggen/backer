using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Hannibal.Models;
using NSubstitute;
using TestSupport.Agent;
using TestSupport.RClone;
using WorkerRClone.Services;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;
using Result = Hannibal.Models.Result;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// The agent once took all jobs there were, and the connections of their transfers took a NAS down (BAK-144).
/// </summary>
public class ParallelJobsTests
{
    [Theory]
    [InlineData(null, 2)]
    [InlineData(15, 3)]
    public async Task JobsWithSmb_WaitUntilOthersHaveEnded(int? maxConnections, int atOnce)
    {
        using var agent = await _startAsync("smb", atOnce + 2, maxConnections);
        await agent.Stub.WaitForRequestAsync("/sync/copy", atOnce, TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(2));

        var transfers = agent.Stub.RequestsFor("/sync/copy");
        transfers.Should().HaveCount(atOnce);
        transfers.Should().OnlyContain(t => _configOf(t) == "1 checker, 2 transfers, 1 stream");

        for (var i = 1; i <= 2; i++)
        {
            await agent.Service.AbortJobAsync(i, CancellationToken.None);
            await agent.Stub.WaitForRequestAsync("/sync/copy", atOnce + i, TimeSpan.FromSeconds(30));
        }
    }


    [Fact]
    public async Task JobsWithoutSmb_HaveTheSpeedOfRClone_UpToTheLimitOfJobs()
    {
        // So long that only the events can start them, not the next look at the running jobs.
        using var agent = await _startAsync("local", JobSlots.MaxJobs + 2, null, checkInterval: TimeSpan.FromMinutes(1));
        await agent.Stub.WaitForRequestAsync("/sync/copy", JobSlots.MaxJobs, TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromSeconds(1));

        var transfers = agent.Stub.RequestsFor("/sync/copy");
        transfers.Should().HaveCount(JobSlots.MaxJobs);
        transfers.Should().OnlyContain(t => _configOf(t) == null);
    }


    /// <summary>The place of a job that never started must not be lost.</summary>
    [Fact]
    public async Task JobsThatFailToStart_MakeRoomForOthers()
    {
        using var agent = await _startAsync("smb", 4, null, nBroken: 3);

        var transfer = await agent.Stub.WaitForRequestAsync("/sync/copy", 1, TimeSpan.FromSeconds(30));
        transfer.GetString("dstFs").Should().EndWith("4");
    }


    [Fact]
    public async Task JobsThatFinish_MakeRoomForOthers()
    {
        using var agent = await _startAsync("smb", 5, null, isStalled: false);

        await agent.Stub.WaitForRequestAsync("/sync/copy", 5, TimeSpan.FromSeconds(30));
    }


    /// <summary>Most of the time there is no job, and sometimes no server.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AskingInVain_TakesNoRoom(bool isServerDown)
    {
        using var agent = await _startAsync("smb", 0, null);
        var isInVain = true;
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(_ => !isInVain ? _job(1, "smb", false)
                : isServerDown ? throw new HttpRequestException("503") : null!);
        for (var i = 0; i <= JobSlots.MaxJobs; i++)
        {
            await agent.Service._triggerFetchJobAsync(CancellationToken.None);
        }

        isInVain = false;
        await agent.Service._triggerFetchJobAsync(CancellationToken.None);

        agent.Stub.RequestsFor("/sync/copy").Should().HaveCount(1);
    }


    /// <summary>An agent with that many jobs waiting for it, and as many events.</summary>
    private static async Task<AgentHostFactory> _startAsync(
        string destination, int nJobs, int? maxConnections, int nBroken = 0, bool isStalled = true,
        TimeSpan? checkInterval = null)
    {
        var agent = await AgentHostFactory.CreateAsync(
            new AgentHostOptions { ConfigureRCloneOptions = o => o.MaxSmbConnections = maxConnections });
        for (var i = 0; isStalled && i < nJobs; i++)
        {
            agent.Stub.Script.EnqueueStall();
        }

        var waiting = new ConcurrentQueue<Job>(Enumerable.Range(1, nJobs).Select(i => _job(i, destination, i <= nBroken)));
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                // Like a real server: all ask before the first one has its answer.
                await Task.Delay(50);
                return waiting.TryDequeue(out var job) ? job : null;
            });
        agent.Hannibal.ReportJobAsync(Arg.Any<JobStatus>(), Arg.Any<CancellationToken>())
            .Returns(new Result { Status = 0 });

        agent.Service._checkInterval = checkInterval ?? TimeSpan.FromMilliseconds(200);
        agent.Service._jobSlots._smbTimeToClose = TimeSpan.FromMilliseconds(100);
        await agent.StartAgentAsync();
        for (var i = 0; i < nJobs; i++)
        {
            _ = agent.Service._triggerFetchJobAsync(CancellationToken.None);
        }

        return agent;
    }


    private static Job _job(int id, string destination, bool isBroken) => new()
    {
        Id = id, Operation = Rule.RuleOperation.Copy,
        SourceEndpoint = new Endpoint
        {
            Path = "", Storage = new Storage
            {
                // The agent does not start a job without its base path.
                Technology = "local", UriSchema = "mypc",
                Host = isBroken ? Path.Combine(Path.GetTempPath(), "bak144-not-there") : Path.GetTempPath()
            }
        },
        DestinationEndpoint = new Endpoint
        {
            Path = $"{id}", Storage = new Storage
            {
                Technology = destination, UriSchema = "there",
                Host = destination == "local" ? Path.GetTempPath() : "nas"
            }
        }
    };


    private static string? _configOf(RecordedRequest transfer)
    {
        var config = transfer.Json.GetProperty("_config");
        return config.TryGetProperty("transfers", out var transfers)
            ? $"{config.GetProperty("checkers")} checker, {transfers} transfers, {config.GetProperty("multiThreadStreams")} stream"
            : null;
    }
}
