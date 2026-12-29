using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Hannibal.Client;
using Hannibal.Client.Configuration;
using Hannibal.Models;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestSupport.Agent;
using Tools;
using WorkerRClone.Configuration;
using WorkerRClone.Models;
using Xunit;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// Step 2 of plan-computers.md: the agent says on which computer it runs, and which storages
/// wait until somebody has chosen theirs.
/// </summary>
public sealed class ComputerTests : IDisposable
{
    private static readonly Guid _system = Guid.Parse("0123456789abcdef0123456789abcdef");

    private readonly string _settings = Directory.CreateTempSubdirectory("backer-computer-").FullName;
    private readonly RecordingLogger _log = new();

    public void Dispose() => Directory.Delete(_settings, recursive: true);

    private string ConfigFile => Path.Combine(_settings, "config.json");


    // -------------------------------------------------------------------- id

    [Fact]
    public async Task TheIdOfTheSystem_IsUsedButNeverShown()
    {
        var computer = await _identifyAsync(() => _system);

        // This very value: with another one, every storage would have to be chosen again.
        computer.Should().Be(new ComputerIdentity("980e1dddc83fc00aefb45c02d4201dda", Environment.MachineName));
        (await _identifyAsync(() => _system)).Should().Be(computer, "a restart changes nothing");
        (await _identifyAsync(() => Guid.NewGuid()))!.Id.Should().NotBe(computer!.Id);

        File.Exists(ConfigFile).Should().BeFalse("only an id that the agent has made has to be kept");
        _log.Text.Should().Contain(computer.Id)
            .And.NotContainEquivalentOf(_system.ToString("N")).And.NotContainEquivalentOf(_system.ToString("D"));
    }


    [Fact]
    public async Task WithoutAnIdOfTheSystem_TheAgentKeepsItsOwn()
    {
        await File.WriteAllTextAsync(ConfigFile, """
            { // written by hand
              "gitWorker": {"GitPath": "/opt/git"},
              "rcloneService": {"BackerUsername": "me@example.com"},
            }
            """);

        using var helper = _configHelper();
        var identifier = _identifier(() => null, helper);
        var computers = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => Task.Run(() => identifier.GetAsync(CancellationToken.None))));

        var computer = computers.Distinct().Should().ContainSingle().Subject!;
        computer.Id.Should().MatchRegex("^[0-9a-f]{32}$");
        helper.Load().BackerUsername.Should().Be("me@example.com");
        using (var reread = _configHelper())
        {
            reread.Configuration["GitWorker:GitPath"].Should().Be("/opt/git", "nobody asked the agent to change that");
        }
        (await _identifyAsync(() => null)).Should().Be(computer, "a restart changes nothing");

        // The settings of this computer were copied to another one, which has an id.
        var other = await _identifyAsync(() => _system);
        File.Delete(ConfigFile);
        other.Should().Be(await _identifyAsync(() => _system)).And.NotBe(computer);
    }


    /// <summary>With an id of its own it would be a second computer, and nobody can remove one.</summary>
    [Fact]
    public async Task ASystemIdThatCannotBeRead_IsNotReplaced()
    {
        var expected = await _identifyAsync(() => _system);
        var failures = 2;
        using var helper = _configHelper();
        var identifier = _identifier(() => failures-- > 0 ? throw new IOException("busy") : _system, helper);

        (await identifier.GetAsync(CancellationToken.None)).Should().BeNull();
        (await identifier.GetAsync(CancellationToken.None)).Should().BeNull();
        File.Exists(ConfigFile).Should().BeFalse();
        _log.Lines.Count(l => l.Contains("cannot be read")).Should().Be(1, "the user has to know why the folders wait");

        (await identifier.GetAsync(CancellationToken.None)).Should().Be(expected, "that needs no restart");
    }


    /// <summary>Otherwise it would be a new computer at every start.</summary>
    [Fact]
    public async Task AnIdThatCannotBeKept_IsNotUsed()
    {
        // In the way of whoever writes config.json.
        var obstacle = Directory.CreateDirectory(ConfigFile + ".tmp");
        using var helper = _configHelper();
        var identifier = _identifier(() => null, helper);

        (await identifier.GetAsync(CancellationToken.None)).Should().BeNull();
        (await identifier.GetAsync(CancellationToken.None)).Should().BeNull();
        _log.Lines.Count(l => l.Contains("cannot save")).Should().Be(1);

        obstacle.Delete();
        (await identifier.GetAsync(CancellationToken.None)).Should().NotBeNull();
    }


    // ----------------------------------------------------------------- agent

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothWorkers_NameTheSameComputer(bool hasSystemId)
    {
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions { SystemId = hasSystemId ? _system : null });
        await agent.StartAgentAsync();
        await _untilAsync(() => _requests(agent).Select(p => p.Capabilities == "git").Distinct().Count() == 2);

        var computer = _requests(agent).Select(p => (p.ComputerId, p.ComputerName)).Distinct()
            .Should().ContainSingle().Subject;
        computer.ComputerName.Should().Be(Environment.MachineName);
        computer.ComputerId.Should().NotBeNullOrEmpty();
        agent.StoredOptions().ComputerId.Should().Be(hasSystemId ? null : computer.ComputerId);

        // A new password in YourBacker.
        using var client = agent.CreateClient();
        (await client.PutAsJsonAsync("/config", new AgentConfigUpdate("http://x", "agent-test-user", "new", true)))
            .EnsureSuccessStatusCode();
        agent.StoredOptions().Should().Match<RCloneServiceOptions>(
            o => o.BackerPassword == "new" && o.ComputerId == (hasSystemId ? null : computer.ComputerId));
        (await client.GetStringAsync("/config")).Should().NotContain(computer.ComputerId);
    }


    /// <summary>
    /// Saving its own id changes the settings while the agent is starting. If the service is made but
    /// not started, an exception there ends the whole program, here that of the tests.
    /// </summary>
    [Fact]
    public async Task SettingsThatChangeDuringTheStart_AreUsed()
    {
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureServices = services => services.AddSingleton<IOptionsMonitor<RCloneServiceOptions>>(
                sp => new ChangedAtOnce(ActivatorUtilities.CreateInstance<OptionsMonitor<RCloneServiceOptions>>(sp)))
        });

        await agent.StartAgentAsync();
    }


    /// <summary>Such an agent can be tried out beside others: their folders must not start to wait.</summary>
    [Fact]
    public async Task AnAgentThatLeavesTheJobsToOthers_DoesNotMakeItsComputerKnown()
    {
        using var agent = await AgentHostFactory.CreateAsync(options => options.SkipJobAcquisition = true);
        await agent.StartAgentAsync();
        await _untilAsync(() => Volatile.Read(ref agent.Service._skippedJobFetchCount) > 0
                                && Volatile.Read(ref agent.GitService._skippedJobFetchCount) > 0);

        _requests(agent).Should().BeEmpty();
    }


    /// <summary>What a server before step 1 answers: it knows neither the fields nor the route.</summary>
    [Fact]
    public async Task ANewAgent_WorksWithAnOldServer()
    {
        var server = new OldServer();
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            HannibalClient = HannibalClientMode.Real,
            ConfigureServices = services =>
            {
                services.PostConfigure<HannibalServiceClientOptions>(o => o.BaseUrl = "http://old.example.com/");
                services.AddHttpClient(nameof(IHannibalServiceClient)).ConfigurePrimaryHttpMessageHandler(() => server);
                var identity = Substitute.For<IIdentityApiService>();
                identity.TokenAsync(Arg.Any<LoginRequest>(), Arg.Any<CancellationToken>()).Returns(
                    TypedResults.Ok(new AccessTokenResponse { AccessToken = "token", ExpiresIn = 3600, RefreshToken = "" }));
                services.RemoveAll<IIdentityApiService>();
                services.AddSingleton(identity);
            }
        });
        await agent.StartAgentAsync();
        await agent.Stub.WaitForRequestAsync("/sync/copy", timeout: TimeSpan.FromSeconds(30));
        await _untilAsync(() => server.Paths.Count(p => p.EndsWith("/computers")) >= 2);

        await agent.Services.GetRequiredService<StoragesWithoutComputer>().CheckAsync();
        agent.Service.GetState().StoragesWithoutComputer.Should().BeEmpty();
    }


    // -------------------------------------------------- storages without one

    [Fact]
    public async Task YourBacker_HearsOfStoragesThatWait_AndWhenTheyDoNoLonger()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var folder = new Storage { Id = 1, Technology = "local", UriSchema = "mypc", Password = "secret" };
        agent.Hannibal.GetStoragesAsync(Arg.Any<CancellationToken>()).Returns(_ => new[]
        {
            folder,
            new Storage { Id = 2, Technology = "git", UriSchema = "repos", Host = "/srv/git", ComputerId = "other" },
            new Storage { Id = 3, Technology = "smb", UriSchema = "nas", Host = "nas" }
        });
        Computer[] computers = [];
        agent.Hannibal.GetComputersAsync(Arg.Any<CancellationToken>()).Returns(_ => computers);
        await agent.StartAgentAsync();
        using var client = agent.CreateClient();
        (await client.GetFromJsonAsync<RCloneServiceState>("/status"))!.StoragesWithoutComputer.Should().BeEmpty();
        // Only now, as the first request makes the agent set its own.
        var states = new ConcurrentQueue<RCloneServiceState>();
        agent.Service.OnStateChanged = states.Enqueue;

        computers = [new Computer { Id = "this" }];
        _ = agent.Service._triggerFetchJobAsync(CancellationToken.None);
        await _untilAsync(() => states.LastOrDefault()?.StoragesWithoutComputer.Count == 1);
        var answer = await client.GetStringAsync("/status");
        answer.Should().Contain("mypc").And.NotContain("secret").And.NotContain("repos").And.NotContain("nas");

        // The server tells the agents to ask for jobs then.
        folder.ComputerId = "this";
        _ = agent.Service._triggerFetchJobAsync(CancellationToken.None);
        await _untilAsync(() => states.Last().StoragesWithoutComputer.Count == 0);
        (await client.GetFromJsonAsync<RCloneServiceState>("/status"))!.StoragesWithoutComputer.Should().BeEmpty();
    }


    [Fact]
    public async Task TheLog_SaysItOncePerChange()
    {
        var a = new Storage { Technology = "local", UriSchema = "a" };
        var b = new Storage { Technology = "local", UriSchema = "b" };
        Computer[] computers = [];
        Exception? failure = null;
        var hannibal = Substitute.For<IHannibalServiceClient>();
        hannibal.GetStoragesAsync(Arg.Any<CancellationToken>()).Returns(_ => new[] { b, a });
        hannibal.GetComputersAsync(Arg.Any<CancellationToken>()).Returns(_ => failure == null ? computers : throw failure);
        var storages = new StoragesWithoutComputer(_log.For<StoragesWithoutComputer>(),
            new ServiceCollection().AddSingleton(hannibal).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

        async Task _checkAsync(params string[] expected)
        {
            await Task.WhenAll(storages.CheckAsync(), storages.CheckAsync());
            await storages.CheckAsync();
            storages.Names.Should().Equal(expected);
        }

        await _checkAsync();
        _log.Lines.Should().BeEmpty("without a known computer nothing waits");

        computers = [new Computer { Id = "this" }];
        await _checkAsync("a", "b");
        _log.Lines.Should().ContainSingle().Which.Should().Contain("a, b").And.Contain(Environment.MachineName);

        failure = new HttpRequestException("away", null, HttpStatusCode.BadGateway);
        await _checkAsync("a", "b");
        failure = null;
        a.ComputerId = "this";
        await _checkAsync("b");
        b.ComputerId = "this";
        await _checkAsync();
        _log.Lines.Should().HaveCount(3).And.EndWith("The computers of all storages are chosen.");
    }


    // --------------------------------------------------------------- helpers

    private ConfigHelper<RCloneServiceOptions> _configHelper()
        => new(NullLogger<ConfigHelper<RCloneServiceOptions>>.Instance, b => b, configDirectory: _settings);

    private ComputerIdentifier _identifier(Func<Guid?> system, ConfigHelper<RCloneServiceOptions> helper)
        => new(new SystemIdFrom(system), helper, _log.For<ComputerIdentifier>());

    private async Task<ComputerIdentity?> _identifyAsync(Func<Guid?> system)
    {
        using var helper = _configHelper();
        return await _identifier(system, helper).GetAsync(CancellationToken.None);
    }

    private static IEnumerable<AcquireParams> _requests(AgentHostFactory agent)
        => agent.Hannibal.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IHannibalServiceClient.AcquireNextJobAsync))
            .Select(c => (AcquireParams)c.GetArguments()[0]!);

    private static async Task _untilAsync(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(end, "this should have happened by now");
            await Task.Delay(20);
        }
    }

    private sealed class SystemIdFrom(Func<Guid?> read) : SystemId
    {
        public override Guid? Read() => read();
    }

    /// <summary>Has no user name until somebody listens, and tells the listener at once.</summary>
    private sealed class ChangedAtOnce(IOptionsMonitor<RCloneServiceOptions> real) : IOptionsMonitor<RCloneServiceOptions>
    {
        private bool _isChanged;

        public RCloneServiceOptions CurrentValue => Get(null);

        public RCloneServiceOptions Get(string? name)
        {
            var options = new RCloneServiceOptions(real.Get(name));
            if (!_isChanged) options.BackerUsername = null;
            return options;
        }

        public IDisposable? OnChange(Action<RCloneServiceOptions, string?> listener)
        {
            _isChanged = true;
            listener(CurrentValue, null);
            return real.OnChange(listener);
        }
    }

    private sealed class RecordingLogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public string Text => string.Join('\n', Lines);
        public ILogger<T> For<T>() => new Typed<T>(Lines);

        private sealed class Typed<T>(ConcurrentQueue<string> lines) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) lines.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class OldServer : HttpMessageHandler
    {
        private int _nJobs;
        public ConcurrentQueue<string> Paths { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Enqueue(path);
            object storage = new { id = 1, technology = "local", uriSchema = "mypc", host = "" };
            object? answer = path switch
            {
                "/api/hannibal/v1/storages" => new[] { storage },
                "/api/hannibal/v1/storages/1" => storage,
                "/api/hannibal/v1/reportJob" => new { status = 0 },
                "/api/hannibal/v1/acquireNextJob" =>
                    (await request.Content!.ReadAsStringAsync(cancellationToken)).Contains("rclone")
                    && Interlocked.Increment(ref _nJobs) == 1
                        ? new
                        {
                            id = 7, operation = Rule.RuleOperation.Copy, state = Job.JobState.Executing,
                            sourceEndpoint = new { path = "from", storage }, destinationEndpoint = new { path = "to", storage }
                        }
                        : null,
                _ when path.Contains("/users/") => new { id = "u", email = "agent-test-user" },
                _ => null
            };
            return answer == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer) };
        }
    }
}
