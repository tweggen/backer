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
        using var agent = await _startAsync("local", JobSlots.MaxJobs + 2, null);
        await agent.Stub.WaitForRequestAsync("/sync/copy", JobSlots.MaxJobs, TimeSpan.FromSeconds(30));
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

        await agent.Stub.WaitForRequestAsync("/sync/copy", 1, TimeSpan.FromSeconds(30));
    }


    /// <summary>An agent with that many jobs waiting for it, and as many events.</summary>
    private static async Task<AgentHostFactory> _startAsync(
        string destination, int nJobs, int? maxConnections, int nBroken = 0)
    {
        var agent = await AgentHostFactory.CreateAsync(
            new AgentHostOptions { ConfigureRCloneOptions = o => o.MaxSmbConnections = maxConnections });
        for (var i = 0; i < nJobs; i++)
        {
            agent.Stub.Script.EnqueueStall();
        }

        var waiting = new ConcurrentQueue<Job>(Enumerable.Range(1, nJobs).Select(i => new Job
        {
            Id = i, Operation = Rule.RuleOperation.Copy,
            SourceEndpoint = new Endpoint
            {
                // Without a folder there, the agent does not start the job.
                Path = i <= nBroken ? "not-there" : "", Storage = new Storage
                {
                    Technology = "local", UriSchema = "mypc", Host = Path.GetTempPath()
                }
            },
            DestinationEndpoint = new Endpoint
            {
                Path = $"{i}", Storage = new Storage
                {
                    Technology = destination, UriSchema = "there",
                    Host = destination == "local" ? Path.GetTempPath() : "nas"
                }
            }
        }));
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(_ => waiting.TryDequeue(out var job) ? job : null!);
        agent.Hannibal.ReportJobAsync(Arg.Any<JobStatus>(), Arg.Any<CancellationToken>())
            .Returns(new Result { Status = 0 });

        agent.Service._checkInterval = TimeSpan.FromMilliseconds(200);
        agent.Service._jobSlots._smbTimeToClose = TimeSpan.FromMilliseconds(100);
        await agent.StartAgentAsync();
        for (var i = 0; i < nJobs; i++)
        {
            _ = agent.Service._triggerFetchJobAsync(CancellationToken.None);
        }

        return agent;
    }


    private static string? _configOf(RecordedRequest transfer)
    {
        var config = transfer.Json.GetProperty("_config");
        return config.TryGetProperty("transfers", out var transfers)
            ? $"{config.GetProperty("checkers")} checker, {transfers} transfers, {config.GetProperty("multiThreadStreams")} stream"
            : null;
    }
}
