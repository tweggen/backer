using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Hannibal;
using Hannibal.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TestSupport.Agent;
using WorkerRClone.Services;
using WorkerRClone.Services.Providers;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// BAK-130: the folder of a drive that is not mounted is usually there, and empty. rclone
/// takes it for a source whose files were all deleted, or fills the system disk.
/// </summary>
public sealed class UnmountedDriveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("backer-unmounted-").FullName;

    public void Dispose() => Directory.Delete(_root, true);


    /// <summary>What "operations/list" says for each kind of source without a file.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("a/|a:b/,c/|a/b:|a/c:")]
    [InlineData(null)]
    public async Task ASync_WithoutAnyFileInItsSource_IsNotStarted(string? folders)
    {
        using var agent = await AgentHostFactory.CreateAsync();
        _setFolders(agent, folders);

        var reports = await _runAsync(agent, _job(1, Rule.RuleOperation.Sync));

        _shouldHaveFailedUntilLater(agent, reports);
    }


    [Fact]
    public async Task ASync_Starts_OnceAFileIsFound_WithTheFilterOfItsSearch()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        _setFolders(agent, "a/,b/|a:|b:c/|b/c:file,d/");

        var reports = await _runAsync(agent, _job(1, Rule.RuleOperation.Sync));

        reports.Should().ContainSingle().Which.State.Should().Be(Job.JobState.DoneSuccess);
        var sync = agent.Stub.RequestsFor("/sync/sync").Should().ContainSingle().Subject;
        foreach (var listing in agent.Stub.RequestsFor("/operations/list"))
        {
            listing.GetString("fs").Should().Be(sync.GetString("srcFs"));
            listing.Json.GetProperty("_filter").GetRawText()
                .Should().Be(sync.Json.GetProperty("_filter").GetRawText()).And.Contain("desktop.ini");
        }

        agent.Stub.RequestsFor("/operations/list").Select(r => r.GetString("remote"))
            .Should().NotContain("b/c/d", "one file is enough");
    }


    /// <summary>The last listing was a success, and yet nothing may start.</summary>
    [Fact]
    public async Task AJobThatIsAbortedAfterTheSearch_DoesNotStart()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var isAborted = 0;
        agent.Stub.OnListed = () =>
        {
            if (Interlocked.Exchange(ref isAborted, 1) == 0)
            {
                agent.Service.AbortJobAsync(1, CancellationToken.None).Wait();
            }
        };

        var reports = await _runAsync(agent, _job(1, Rule.RuleOperation.Sync));
        await Task.Delay(TimeSpan.FromSeconds(1));

        reports.Should().ContainSingle().Which.State.Should().Be(Job.JobState.Cancelled);
        agent.Stub.RequestsFor("/sync/sync").Should().BeEmpty();
    }


    /// <summary>
    /// The agent looks at its jobs all the time, also in the moment in which rclone has listed
    /// one folder and not begun with the next. Only the transfer has a result.
    /// </summary>
    [Fact]
    public async Task AFinishedListing_IsNotTakenForAFinishedJob()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        agent.Stub.Folders[""] = ["a/"];
        for (var folder = "a"; folder.Length < 100; folder += "/a")
        {
            agent.Stub.Folders[folder] = folder.Length < 98 ? ["a/"] : ["file"];
        }

        agent.Stub.Script.EnqueueStall();
        _give(agent, _job(1, Rule.RuleOperation.Sync));
        var ends = new ConcurrentQueue<JobStatus>();
        agent.Hannibal.ReportJobAsync(
            Arg.Do<JobStatus>(status =>
            {
                if (status.State != Job.JobState.Executing) ends.Enqueue(status);
            }), Arg.Any<CancellationToken>()).Returns(new Result { Status = 0 });
        agent.Service._checkInterval = TimeSpan.FromMilliseconds(1);

        await agent.StartAgentAsync();
        await agent.Stub.WaitForRequestAsync("/sync/sync", 1, TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(1));

        ends.Should().BeEmpty("the transfer still runs");
        agent.Stub.RequestsFor("/operations/list").Should().HaveCount(51);
    }


    /// <summary>It deletes nothing, and the source may get its first file tomorrow.</summary>
    [Fact]
    public async Task ACopy_FromAnEmptyFolder_StillRuns()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        _setFolders(agent, "");

        var reports = await _runAsync(agent, _job(1, Rule.RuleOperation.Copy));

        reports.Should().ContainSingle().Which.State.Should().Be(Job.JobState.DoneSuccess);
        agent.Stub.RequestsFor("/operations/list").Should().BeEmpty();
    }


    [Theory]
    [InlineData(Rule.RuleOperation.Copy, true)]
    [InlineData(Rule.RuleOperation.Copy, false)]
    [InlineData(Rule.RuleOperation.Sync, false)]
    public async Task ABasePathThatDoesNotExist_IsNotCreated(Rule.RuleOperation operation, bool isSource)
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var usb = Path.Combine(_root, "usb");

        var reports = await _runAsync(agent, isSource
            ? _job(1, operation, sourceBasePath: usb)
            : _job(1, operation, destinationBasePath: usb));

        _shouldHaveFailedUntilLater(agent, reports);
    }


    [SkippableTheory]
    [InlineData(Rule.RuleOperation.Copy, true)]
    [InlineData(Rule.RuleOperation.Copy, false)]
    [InlineData(Rule.RuleOperation.Sync, true)]
    [InlineData(Rule.RuleOperation.Sync, false)]
    public async Task ADriveOfFstabThatIsNotMounted_StopsTheJob(Rule.RuleOperation operation, bool isSource)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        using var agent = await AgentHostFactory.CreateAsync();
        var drive = Directory.CreateDirectory(Path.Combine(_root, "drive")).FullName;
        agent.Service._localFolders._fstab = _write("fstab", $"UUID=1 {drive} ext4 noauto 0 2");

        var reports = await _runAsync(agent, isSource
            ? _job(1, operation, sourceBasePath: drive)
            : _job(1, operation, destinationBasePath: drive));

        _shouldHaveFailedUntilLater(agent, reports);
    }


    /// <summary>The files of a drive below the source would be missing. A destination does not need it.</summary>
    [SkippableFact]
    public async Task ADriveBelowTheFolder_OnlyCountsForASource()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        foreach (var (folderOfDrive, isStarted) in new[] { (source + "/from", false), (destination + "/to", true) })
        {
            using var agent = await AgentHostFactory.CreateAsync();
            agent.Service._localFolders._fstab = _write("fstab", $"UUID=1 {folderOfDrive}/drive ext4 defaults 0 2");

            var reports = await _runAsync(agent, _job(1, Rule.RuleOperation.Copy, source, destination));

            if (isStarted)
            {
                reports.Should().ContainSingle().Which.State.Should().Be(Job.JobState.DoneSuccess);
            }
            else
            {
                _shouldHaveFailedUntilLater(agent, reports);
            }
        }
    }


    /// <summary>A cloud whose files are gone is no reason to delete the backup either.</summary>
    [Fact]
    public async Task ASync_WithoutAnyFileInItsSource_IsNotStarted_WhateverTheStorage()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        _setFolders(agent, "");
        var job = _job(1, Rule.RuleOperation.Sync);
        job.SourceEndpoint.Storage = new Storage { Technology = "smb", UriSchema = "nas", Host = "nas" };

        var reports = await _runAsync(agent, job);

        _shouldHaveFailedUntilLater(agent, reports);
    }


    /// <summary>
    /// The connection to the server handles one event after the other, those of the git worker
    /// and of new logins too. None of them may wait for a drive.
    /// </summary>
    [SkippableFact]
    public async Task ADriveThatDoesNotAnswer_DoesNotHoldUpTheEventsOfTheServer()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        await using var hub = await TestHub.StartAsync();
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions { HubConnectionFactory = hub });
        var fstab = Path.Combine(_root, "fstab");
        using (var mkfifo = Process.Start("mkfifo", fstab))
        {
            await mkfifo.WaitForExitAsync();
        }

        agent.Service._localFolders._fstab = fstab;
        agent.Service._localFolders._timeLimit = TimeSpan.FromSeconds(10);
        var isEventHandled = new TaskCompletionSource();
        agent.HannibalConnection.On("AnythingElse", () => isEventHandled.TrySetResult());
        await agent.StartAgentAsync();
        await agent.WaitForHubStateAsync(HubConnectionState.Connected);
        var isAskedFor = new TaskCompletionSource();
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(_ => isAskedFor.TrySetResult() ? _job(1, Rule.RuleOperation.Copy) : null!);

        await hub.SendAsync("NewJobAvailable");
        await isAskedFor.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await hub.SendAsync("AnythingElse");

        await isEventHandled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await File.WriteAllTextAsync(fstab, "");
    }

    /// <summary>A server that has nothing but a hub.</summary>
    private sealed class TestHub(WebApplication app) : HubConnectionFactory, IAsyncDisposable
    {
        private sealed class EmptyHub : Hub;

        public static async Task<TestHub> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddSignalR();
            var app = builder.Build();
            app.MapHub<EmptyHub>("/hub");
            await app.StartAsync();
            return new TestHub(app);
        }

        public override HubConnection CreateConnection(string hubUrl, Func<Task<string?>> accessTokenProvider)
            => new HubConnectionBuilder().WithUrl(app.Urls.First() + "/hub").Build();

        public Task SendAsync(string name)
            => app.Services.GetRequiredService<IHubContext<EmptyHub>>().Clients.All.SendAsync(name);

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }


    /// <summary>
    /// A pipe that nobody writes to blocks its reader like a network drive that is gone. The
    /// job in the cloud comes after it and is done first.
    /// </summary>
    [SkippableFact]
    public async Task ADriveThatDoesNotAnswer_DoesNotHoldUpOtherJobs()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        using var agent = await AgentHostFactory.CreateAsync();
        var fstab = Path.Combine(_root, "fstab");
        using (var mkfifo = Process.Start("mkfifo", fstab))
        {
            await mkfifo.WaitForExitAsync();
        }

        agent.Service._localFolders._fstab = fstab;
        agent.Service._localFolders._timeLimit = TimeSpan.FromSeconds(8);
        var cloud = _job(2, Rule.RuleOperation.Sync);
        cloud.SourceEndpoint.Storage = cloud.DestinationEndpoint.Storage = new Storage
        {
            Technology = "smb", UriSchema = "nas", Host = "nas"
        };

        var reports = await _runAsync(agent, _job(1, Rule.RuleOperation.Copy), cloud);

        reports.Select(r => (r.JobId, r.State)).Should().Equal(
            (2, Job.JobState.DoneSuccess), (1, Job.JobState.DoneFailure));
        reports.Last().Terminal.Should().BeTrue();
        await File.WriteAllTextAsync(fstab, "");
    }


    [Fact]
    public async Task AJobThatIsStillLookingForAFile_DoesNotHoldUpOtherJobs()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        agent.Stub.ListingsHang = true;
        _give(agent, _job(1, Rule.RuleOperation.Sync), _job(2, Rule.RuleOperation.Copy));
        await agent.StartAgentAsync();
        await agent.Stub.WaitForRequestAsync("/operations/list", 1, TimeSpan.FromSeconds(30));

        _ = agent.Service._triggerFetchJobAsync(CancellationToken.None);

        await agent.Stub.WaitForRequestAsync("/sync/copy", 1, TimeSpan.FromSeconds(10));
    }


    /// <summary>Some clouds accept a refresh token only once, so the second job has to use what the first one got.</summary>
    [Fact]
    public async Task TwoJobsAtOnce_LogInToTheirCloudOnce()
    {
        var cloud = new SlowCloud();

        var reports = await _runTwoJobsAsync(cloud);

        reports.Should().HaveCount(2).And.OnlyContain(r => r.State == Job.JobState.DoneSuccess);
        cloud.Logins.Should().Be(1);
        cloud.Refreshes.Should().Be(1);
    }


    /// <summary>Or one expired login would end all backups of this computer until the next restart.</summary>
    [Fact]
    public async Task AFailedLogin_DoesNotKeepOtherJobsFromTheirs()
    {
        var reports = await _runTwoJobsAsync(new SlowCloud { FailsOnce = true });

        reports.Select(r => r.State).Should().BeEquivalentTo([Job.JobState.DoneFailure, Job.JobState.DoneSuccess]);
    }

    private async Task<IReadOnlyCollection<JobStatus>> _runTwoJobsAsync(SlowCloud cloud)
    {
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureServices = services => services.AddSingleton<IStorageProvider>(cloud)
        });
        var jobs = new[] { _job(1, Rule.RuleOperation.Copy), _job(2, Rule.RuleOperation.Copy) };
        foreach (var job in jobs)
        {
            job.SourceEndpoint.Storage = new Storage { Technology = cloud.Technology, UriSchema = "cloud" };
        }

        return await _runAsync(agent, jobs);
    }

    /// <summary>Slow enough for the other job to come meanwhile. Its token has expired.</summary>
    private sealed class SlowCloud() : StorageProviderBase(NullLogger.Instance)
    {
        private bool _isValid;
        public int Logins;
        public int Refreshes;
        public bool FailsOnce;

        public override string Technology => "slowcloud";
        public override bool RequiresOAuth => false;

        public override Task InitializeAsync(StorageState state, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Logins);
            return Task.Delay(500, cancellationToken);
        }

        public override async Task<TokenValidationResult> EnsureTokensValidAsync(
            StorageState state, TimeSpan? bufferTime = null, CancellationToken cancellationToken = default)
        {
            if (_isValid)
            {
                return TokenValidationResult.AlreadyValid();
            }

            Interlocked.Increment(ref Refreshes);
            await Task.Delay(500, cancellationToken);
            if (FailsOnce)
            {
                FailsOnce = false;
                throw new HttpRequestException("The cloud refuses the login.");
            }

            _isValid = true;
            return TokenValidationResult.RefreshedSuccessfully();
        }

        public override Task<Dictionary<string, string>> BuildRCloneParametersAsync(
            StorageState state, CancellationToken cancellationToken)
            => Task.FromResult(new Dictionary<string, string> { ["type"] = "slowcloud" });
    }


    /// <summary>HttpClient reports a timeout like a job that somebody stopped.</summary>
    [Fact]
    public async Task ATimeoutOfRClone_IsLoggedAsAnError()
    {
        var logger = Substitute.For<ILogger<RCloneService>>();
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureServices = services => services.AddSingleton(logger)
        });
        await agent.StartAgentAsync();
        var client = agent.Service._rcloneHttpClient!;
        using var impatient = new HttpClient { BaseAddress = client.BaseAddress, Timeout = TimeSpan.FromSeconds(1) };
        impatient.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
        agent.Service._rcloneHttpClient = impatient;
        agent.Stub.OnTransfer = () => Thread.Sleep(TimeSpan.FromSeconds(3));
        _give(agent, _job(1, Rule.RuleOperation.Copy));

        await agent.Service._triggerFetchJobAsync(CancellationToken.None);

        logger.ReceivedCalls().Select(call => call.GetArguments())
            .Should().Contain(a => LogLevel.Error.Equals(a[0]) && $"{a[2]}".Contains(nameof(TimeoutException)));
    }


    /// <summary>
    /// Listing a large folder in a cloud takes time. The server has to hear of the job
    /// meanwhile, and people can end it like any other.
    /// </summary>
    [Theory]
    [InlineData("abort", Job.JobState.Cancelled)]
    [InlineData("stop", Job.JobState.DoneFailure)]
    [InlineData("shutdown", Job.JobState.DoneFailure)]
    public async Task AJobThatIsStillLookingForAFile_IsReported_AndCanBeEnded(string how, Job.JobState expected)
    {
        using var agent = await AgentHostFactory.CreateAsync();
        agent.Stub.ListingsHang = true;
        var isReportedAsRunning = new TaskCompletionSource();
        var ended = new ConcurrentQueue<JobStatus>();
        _give(agent, _job(1, Rule.RuleOperation.Sync));
        agent.Hannibal.ReportJobAsync(
            Arg.Do<JobStatus>(status =>
            {
                if (status.State == Job.JobState.Executing) isReportedAsRunning.TrySetResult();
                else ended.Enqueue(status);
            }), Arg.Any<CancellationToken>()).Returns(new Result { Status = 0 });
        // This starts the agent. It asks for a job only once, so everything has to be ready before.
        agent.Service._checkInterval = TimeSpan.FromMilliseconds(200);
        await agent.StartAgentAsync();
        await isReportedAsRunning.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await (how switch
        {
            "abort" => agent.Service.AbortJobAsync(1, CancellationToken.None),
            "stop" => agent.Service.StopJobsAsync(CancellationToken.None),
            _ => agent.Service.StopAsync(CancellationToken.None)
        });
        // Long enough for whoever waits for the listing to notice.
        await Task.Delay(TimeSpan.FromSeconds(1));

        ended.Should().ContainSingle().Which.Should().Match<JobStatus>(s => s.State == expected && !s.Terminal);
        agent.Stub.IsAnyJobRunning.Should().BeFalse();
        agent.Stub.RequestsFor("/sync/sync").Should().BeEmpty();
    }


    /// <summary>
    /// Terminal means that the server waits for the retry time of the rule. Otherwise it hands
    /// out the same job again at once, for as long as the drive is missing.
    /// </summary>
    private static void _shouldHaveFailedUntilLater(AgentHostFactory agent, IReadOnlyCollection<JobStatus> reports)
    {
        reports.Should().ContainSingle().Which.Should().Match<JobStatus>(
            s => s.State == Job.JobState.DoneFailure && s.Terminal);
        agent.Stub.RequestsFor("/sync/sync").Should().BeEmpty();
        agent.Stub.RequestsFor("/sync/copy").Should().BeEmpty();
    }

    /// <summary>Such as "a/,file|a:other": folders end with a slash. Null: not even the source is there.</summary>
    private static void _setFolders(AgentHostFactory agent, string? folders)
    {
        agent.Stub.Folders.Clear();
        foreach (var folder in folders?.Split('|') ?? [])
        {
            var parts = folder.Contains(':') ? folder.Split(':') : ["", folder];
            agent.Stub.Folders[parts[0]] = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    private string _write(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private Job _job(int id, Rule.RuleOperation operation, string? sourceBasePath = null, string? destinationBasePath = null)
    {
        Endpoint EndpointIn(string? basePath, string path) => new()
        {
            Path = path, Storage = new Storage { Technology = "local", UriSchema = "mypc", Host = basePath ?? _root }
        };

        return new Job
        {
            Id = id, Operation = operation,
            SourceEndpoint = EndpointIn(sourceBasePath, "from"), DestinationEndpoint = EndpointIn(destinationBasePath, "to")
        };
    }

    private static void _give(AgentHostFactory agent, params Job[] jobs)
    {
        var waiting = new ConcurrentQueue<Job>(jobs);
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(_ => waiting.TryDequeue(out var job) ? job : null!);
    }

    /// <summary>Runs the jobs side by side. Returns their last reports in the order in which they came.</summary>
    private static async Task<IReadOnlyCollection<JobStatus>> _runAsync(AgentHostFactory agent, params Job[] jobs)
    {
        _give(agent, jobs);
        var reports = new ConcurrentQueue<JobStatus>();
        var all = new TaskCompletionSource();
        agent.Hannibal.ReportJobAsync(
            Arg.Do<JobStatus>(status =>
            {
                if (status.State == Job.JobState.Executing) return;
                reports.Enqueue(status);
                if (reports.Count == jobs.Length) all.TrySetResult();
            }), Arg.Any<CancellationToken>()).Returns(new Result { Status = 0 });

        agent.Service._checkInterval = TimeSpan.FromMilliseconds(200);
        await agent.StartAgentAsync();
        // The agent itself only asks for one after some seconds.
        for (int i = 0; i < jobs.Length; i++)
        {
            _ = agent.Service._triggerFetchJobAsync(CancellationToken.None);
        }

        await all.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return reports;
    }
}
