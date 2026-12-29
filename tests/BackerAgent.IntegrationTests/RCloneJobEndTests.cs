using System.Collections.Concurrent;
using FluentAssertions;
using Hannibal.Models;
using NSubstitute;
using TestSupport.Agent;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;
using Result = Hannibal.Models.Result;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// rclone jobs that the agent ends before they are finished. With its report the server
/// may give the folders to somebody else, so the transfer has to be over by then.
/// </summary>
public class RCloneJobEndTests
{
    private const int JobId = 7;

    /// <summary>"Stop" in YourBacker (BAK-108).</summary>
    [Fact]
    public async Task Stop_EndsTheTransfer_ThenReportsIt_AndStartAsksForItAgain()
    {
        using var world = await World.CreateAsync();
        await world.StartTransferAsync();

        await world.Agent.Service.StopJobsAsync(CancellationToken.None);

        // As interrupted, not as failed for good: how far it got says nothing about the rule.
        world.Log.Should().Equal("stopped", "DoneFailure");
        world.LastReport!.Terminal.Should().BeFalse();
        await Task.Delay(TimeSpan.FromSeconds(2));
        world.Log.Should().HaveCount(2, "the job must not be judged a second time");

        var nRequests = world.JobRequests;
        await world.Agent.Service.StartJobsAsync(CancellationToken.None);
        await world.WaitAsync(() => world.JobRequests > nRequests, "nobody asked for the interrupted job", 15);
    }


    /// <summary>Somebody presses "Stop" in the moment in which rclone starts the transfer.</summary>
    [Fact]
    public async Task Stop_WhileTheTransferStarts_EndsItAsWell()
    {
        using var world = await World.CreateAsync();
        world.Agent.Stub.OnTransfer = () => world.Agent.Service.StopJobsAsync(CancellationToken.None).Wait();
        await world.Agent.StartAgentAsync();
        world.GiveJob();

        await world.WaitAsync(() => world.Log.Contains("DoneFailure"), "the job was kept");
        world.Log.Should().Equal("stopped", "DoneFailure");
    }


    /// <summary>The server gives us a job in the moment in which somebody presses "Stop".</summary>
    [Fact]
    public async Task Stop_BeforeTheTransferStarts_KeepsItFromStarting()
    {
        using var world = await World.CreateAsync();
        await world.Agent.StartAgentAsync();
        await world.WaitAsync(() => world.JobRequests > 0, "the agent never asked for a job");

        await world.Agent.Service.StopJobsAsync(CancellationToken.None);
        world.GiveJob();

        await world.WaitAsync(() => world.Log.Contains("DoneFailure"), "the job was kept");
        world.Log.Should().Equal("DoneFailure");
        world.LastReport!.Terminal.Should().BeFalse("it was interrupted");
        world.Agent.Stub.RequestsFor("/sync/copy").Should().BeEmpty();
    }


    [Fact]
    public async Task Abort_EndsTheTransfer_ThenReportsIt()
    {
        using var world = await World.CreateAsync();
        await world.StartTransferAsync();

        await world.Agent.Service.AbortJobAsync(JobId, CancellationToken.None);

        world.Log.Should().Equal("stopped", "Cancelled");
    }


    /// <summary>rclone only removes its half-written files if it is told to stop.</summary>
    [Fact]
    public async Task Shutdown_EndsTheTransfer_ThenReportsIt()
    {
        using var world = await World.CreateAsync();
        await world.StartTransferAsync();

        await world.Agent.Service.StopAsync(CancellationToken.None);

        world.Log.Should().Equal("stopped", "DoneFailure");
    }


    /// <summary>
    /// The server cannot be reached, or refuses a password that has been changed (BAK-109).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATransferThatCannotBeReported_Ends_UnlessTheServerAnswersInTime(bool answersInTime)
    {
        using var world = await World.CreateAsync();
        world.Agent.Service._maxSilence = TimeSpan.FromSeconds(4);
        world.IsReachable = false;
        await world.StartTransferAsync();
        await world.WaitAsync(() => world.Refused > 0, "the agent never reported");
        world.Log.Should().BeEmpty("a short outage must not interrupt anything");

        if (answersInTime)
        {
            world.IsReachable = true;
            await world.WaitAsync(() => world.Accepted > 0, "the agent never reported again");
            world.IsReachable = false;
            await Task.Delay(TimeSpan.FromSeconds(2));
            world.Log.Should().BeEmpty("the time counts from the last report that was accepted");
        }

        await world.WaitAsync(() => world.Log.Count > 0, "the transfer went on", 30);
        world.Log.Should().Equal("stopped");
    }


    /// <summary>Like a server that cannot be reached, only that it does not say so.</summary>
    [Fact]
    public async Task ATransferEnds_AlsoWhenTheServerDoesNotAnswerAtAll()
    {
        using var world = await World.CreateAsync();
        world.Agent.Service._maxSilence = TimeSpan.FromSeconds(3);
        world.IsHanging = true;
        await world.StartTransferAsync();
        await world.WaitAsync(() => world.Attempts > 0, "the agent never reported");

        var seconds = (JobReporting.ReportTimeout + TimeSpan.FromSeconds(12)).TotalSeconds;
        await world.WaitAsync(() => world.Log.Count > 0, "the agent waits for the server", (int)seconds);
        world.Log.Should().Equal("stopped");
    }


    /// <summary>The server has given up on the job and may have given it to another agent.</summary>
    [Fact]
    public async Task ATransferThatIsNoLongerOurs_Ends_WithoutAReport()
    {
        using var world = await World.CreateAsync();
        world.IsJobOurs = false;
        await world.StartTransferAsync();

        await world.WaitAsync(() => world.Log.Count > 0, "the transfer went on");
        await Task.Delay(TimeSpan.FromSeconds(1));
        world.Log.Should().Equal("stopped");
    }


    /// <summary>rclone is about to be restarted with new tokens.</summary>
    [Fact]
    public async Task NewTokens_EndTheTransfer_ThenReportIt()
    {
        using var world = await World.CreateAsync();
        await world.StartTransferAsync();

        await world.Agent.Service._handleStorageReauthImpl();

        world.Log.Take(2).Should().Equal("stopped", "DoneFailure");
    }


    /// <summary>
    /// The transfer is over and harms nobody. Its result is worth another attempt, also after
    /// rclone has forgotten the job, and also if the report of another job fails first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFinishedTransfer_IsReported_AsSoonAsTheServerCanBeReached(bool isBesideAnother)
    {
        using var world = await World.CreateAsync(isStalled: false);
        world.Agent.Service._maxSilence = TimeSpan.FromSeconds(1);
        world.IsReachable = false;
        if (isBesideAnother)
        {
            world.Agent.Stub.Script.EnqueueStall();
            world.JobsBefore.Enqueue(World.JobWithId(JobId - 1));
        }

        world.Agent.Stub.Script.EnqueueJob(b => b.ForgetAfterPolls = 1);
        await world.StartTransferAsync();
        if (isBesideAnother)
        {
            await world.Agent.Service._triggerFetchJobAsync(CancellationToken.None);
        }

        await world.WaitAsync(() => world.Refused > (isBesideAnother ? 2 : 1), "the agent did not try again");
        world.IsReachable = true;
        if (isBesideAnother)
        {
            await world.WaitAsync(() => world.Log.Contains("DoneSuccess"), "the result was lost");
            return;
        }

        await world.WaitAsync(() => world.Log.Count > 0, "the result was lost");
        world.Log.Should().Equal("DoneSuccess");
    }


    /// <summary>It says nothing about the others, which the server hears of as usual.</summary>
    [Fact]
    public async Task AResultThatTheServerAlwaysRefuses_DoesNotEndOtherTransfers()
    {
        using var world = await World.CreateAsync(isStalled: false);
        world.Agent.Service._maxSilence = TimeSpan.FromSeconds(3);
        world.BrokenJob = JobId - 1;
        world.JobsBefore.Enqueue(World.JobWithId(JobId - 1));
        world.Agent.Stub.Script.EnqueueJob(_ => { }).EnqueueStall();
        await world.StartTransferAsync();
        await world.Agent.Service._triggerFetchJobAsync(CancellationToken.None);
        await world.WaitAsync(() => world.Accepted > 0, "the other job was never reported");

        await Task.Delay(TimeSpan.FromSeconds(6));

        world.Refused.Should().BeGreaterThan(5);
        world.Log.Should().BeEmpty("the other transfer goes on");
    }


    /// <summary>
    /// It may still be writing, so the folder must not be given away. After some time without
    /// a report, the server does that by itself.
    /// </summary>
    [Fact]
    public async Task ATransferThatDoesNotStop_IsNotReportedAsEnded()
    {
        using var world = await World.CreateAsync(isStalled: false);
        world.Agent.Stub.Script.EnqueueJob(b => { b.NeverFinish = true; b.StopAfterPolls = int.MaxValue; });
        await world.StartTransferAsync();

        await world.Agent.Service.AbortJobAsync(JobId, CancellationToken.None);

        world.Agent.Stub.RequestsFor("/job/stop").Should().NotBeEmpty();
        world.Log.Should().BeEmpty();
    }


    [Fact]
    public async Task Stop_ReportsTheResultOfATransferThatHasFinished()
    {
        using var world = await World.CreateAsync(isStalled: false);
        world.BrokenJob = JobId;
        await world.StartTransferAsync();
        await world.WaitAsync(() => world.Refused > 0, "the agent never reported");

        world.BrokenJob = null;
        await world.Agent.Service.StopJobsAsync(CancellationToken.None);

        world.Log.Should().Contain("DoneSuccess").And.NotContain("DoneFailure");
    }


    /// <summary>One agent, one job, and what happens to it in order.</summary>
    private sealed class World : IDisposable
    {
        private readonly TaskCompletionSource<Job?> _job = new();
        private readonly ConcurrentQueue<string> _log = new();
        private volatile bool _isStopSeen;

        public required AgentHostFactory Agent { get; init; }
        public volatile bool IsReachable = true, IsHanging, IsJobOurs = true;
        public readonly ConcurrentQueue<Job> JobsBefore = new();

        /// <summary>The server fails at each of its reports.</summary>
        public int? BrokenJob;
        public volatile int JobRequests, Attempts, Refused, Accepted;
        public JobStatus? LastReport;

        public IReadOnlyCollection<string> Log
        {
            get
            {
                _noteStop();
                return _log.ToArray();
            }
        }

        public static async Task<World> CreateAsync(bool isStalled = true)
        {
            var world = new World { Agent = await AgentHostFactory.CreateAsync() };
            if (isStalled)
            {
                world.Agent.Stub.Script.EnqueueStall();
            }

            world.Agent.Hannibal.AcquireNextJobAsync(
                    Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
                .Returns(_ => world.JobsBefore.TryDequeue(out var job) ? Task.FromResult<Job?>(job)
                    : ++world.JobRequests == 1 ? world._job.Task : Task.FromResult<Job?>(null));
            world.Agent.Hannibal.ReportJobAsync(Arg.Any<JobStatus>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    world.Attempts++;
                    if (world.IsHanging)
                    {
                        await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                    }

                    return world._report(call.Arg<JobStatus>());
                });

            // Starts the agent, which may ask for its first job at once.
            world.Agent.Service._checkInterval = TimeSpan.FromMilliseconds(500);
            return world;
        }

        public async Task StartTransferAsync()
        {
            await Agent.StartAgentAsync();
            GiveJob();
            await Agent.Stub.WaitForRequestAsync("/job/status", 1, TimeSpan.FromSeconds(30));
        }

        public void GiveJob() => _job.SetResult(JobWithId(JobId));

        public static Job JobWithId(int id)
        {
            var endpoint = new Endpoint
            {
                Path = "Documents", Storage = new Storage
                {
                    Technology = "local", UriSchema = "mypc",
                    Host = Path.GetTempPath()
                }
            };
            return new Job
            {
                Id = id, Operation = Rule.RuleOperation.Copy, SourceEndpoint = endpoint, DestinationEndpoint = endpoint
            };
        }

        public async Task WaitAsync(Func<bool> condition, string because, int seconds = 30)
        {
            for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(20))
            {
                if (condition()) return;
            }

            throw new TimeoutException(because);
        }

        private Result _report(JobStatus status)
        {
            if (!IsReachable)
            {
                Refused++;
                throw new HttpRequestException("Response status code does not indicate success: 401");
            }

            if (status.JobId == BrokenJob)
            {
                Refused++;
                throw new HttpRequestException("500", null, System.Net.HttpStatusCode.InternalServerError);
            }

            Accepted++;
            if (status.State != Job.JobState.Executing)
            {
                _noteStop();
                LastReport = status;
                _log.Enqueue(status.State.ToString());
            }

            return new Result { Status = IsJobOurs ? 0 : -1 };
        }

        private void _noteStop()
        {
            if (!_isStopSeen && Agent.Stub.RequestsFor("/job/stop").Count > 0 && !Agent.Stub.IsAnyJobRunning)
            {
                _isStopSeen = true;
                _log.Enqueue("stopped");
            }
        }

        public void Dispose() => Agent.Dispose();
    }
}
