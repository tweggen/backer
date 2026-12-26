using System.Collections.Concurrent;
using FluentAssertions;
using Hannibal.Models;
using NSubstitute;
using TestSupport.Agent;
using TestSupport.RClone;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// What the agent reports about a finished rclone job. The numbers are those that
/// rclone 1.69.0 gives in these situations.
/// </summary>
public class RCloneJobResultTests
{
    private static readonly (string Name, string? Error, StubStats Stats, JobStatus Expected)[] _cases =
    {
        ("new files", null, new() { Transfers = 2 },
            new() { State = Job.JobState.DoneSuccess, Changed = true }),
        ("nothing new", null, new() { Checks = 2 },
            new() { State = Job.JobState.DoneSuccess, Changed = false }),
        ("a file deleted", null, new() { Checks = 2, Deletes = 1 },
            new() { State = Job.JobState.DoneSuccess, Changed = true }),
        ("an empty folder deleted", null, new() { DeletedDirs = 1 },
            new() { State = Job.JobState.DoneSuccess, Changed = true }),
        ("one file new, one unreadable", "failed to open source object", new() { Transfers = 1, Errors = 1 },
            new() { State = Job.JobState.DoneWithErrors, Changed = true }),
        ("nothing new, one file unreadable", "failed to open source object", new() { Checks = 1, Errors = 1 },
            new() { State = Job.JobState.DoneWithErrors, Changed = false }),
        ("no source", "directory not found", new() { Errors = 1 },
            new() { State = Job.JobState.DoneFailure, Terminal = true, Changed = false })
    };


    /// <summary>
    /// Every job is judged by its own numbers. The sum of all jobs, which the stub
    /// has as well, would call each of them changed.
    /// </summary>
    [Fact]
    public async Task EachJob_IsJudgedByItsOwnStatistics()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        agent.Stub.Stats.Transfers = 100;
        foreach (var c in _cases)
        {
            agent.Stub.Script.EnqueueJob(b => (b.Error, b.Stats) = (c.Error, c.Stats));
        }

        var reports = await _runAsync(agent, _cases.Length);

        foreach (var (c, id) in _cases.Select((c, i) => (c, i + 1)))
        {
            reports[id].Should().BeEquivalentTo(
                c.Expected, o => o.Including(s => s.State).Including(s => s.Terminal).Including(s => s.Changed), c.Name);
        }
    }


    [Fact]
    public async Task AJobWithoutStatistics_CountsAsChanged()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        agent.Stub.Script.EnqueueJob(b => b.StatsFail = true);

        var report = (await _runAsync(agent, 1))[1];

        report.State.Should().Be(Job.JobState.DoneSuccess);
        report.Changed.Should().BeTrue();
    }


    /// <summary>
    /// Runs jobs 1 to n and returns the final report of each. The agent asks once when
    /// it starts and then whenever the server has news, which is done here by hand.
    /// </summary>
    private static async Task<IReadOnlyDictionary<int, JobStatus>> _runAsync(AgentHostFactory agent, int nJobs)
    {
        var endpoint = new Endpoint
        {
            Path = "Documents", Storage = new Storage
            {
                Technology = "local", UriSchema = "mypc",
                Host = OperatingSystem.IsWindows() ? "C:/srv/data" : "/srv/data"
            }
        };
        int lastId = 0;
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(_ => lastId == nJobs
                ? null!
                : new Job
                {
                    Id = ++lastId, Operation = Rule.RuleOperation.Copy,
                    SourceEndpoint = endpoint, DestinationEndpoint = endpoint
                });

        var reports = new ConcurrentDictionary<int, JobStatus>();
        var all = new TaskCompletionSource();
        agent.Hannibal.ReportJobAsync(
                Arg.Do<JobStatus>(status =>
                {
                    if (status.State != Job.JobState.Executing && reports.TryAdd(status.JobId, status)
                                                               && reports.Count == nJobs)
                    {
                        all.TrySetResult();
                    }
                }), Arg.Any<CancellationToken>())
            .Returns(new Result { Status = 0 });

        await agent.StartAgentAsync();
        for (int i = 1; i <= nJobs; i++)
        {
            // One after the other, because the stub hands out its behaviours in this order.
            await agent.Stub.WaitForRequestAsync("/sync/copy", i, TimeSpan.FromSeconds(30));
            await agent.Service._triggerFetchJobAsync(CancellationToken.None);
        }

        await all.Task.WaitAsync(TimeSpan.FromSeconds(60));
        return reports;
    }
}
