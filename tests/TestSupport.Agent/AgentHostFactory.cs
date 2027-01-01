using System.Text.Json;
using Hannibal;
using Hannibal.Client;
using Hannibal.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using TestSupport.RClone;
using Tools;
using WorkerGit.Configuration;
using WorkerGit.Services;
using WorkerRClone.Configuration;
using WorkerRClone.Models;
using WorkerRClone.Services;

namespace TestSupport.Agent;

/// <summary>
/// Where the hosted agent gets its Hannibal API from.
/// </summary>
public enum HannibalClientMode
{
    /// <summary>
    /// An NSubstitute double, configured through
    /// <see cref="AgentHostFactory.Hannibal"/>. The default: the agent-only
    /// suite has no API to talk to.
    /// </summary>
    Substitute,

    /// <summary>
    /// The production client registration is left in place, so the agent
    /// authenticates and calls for real. The caller is responsible for
    /// pointing its transport somewhere, via
    /// <see cref="AgentHostOptions.ConfigureServices"/>.
    /// </summary>
    Real
}

/// <summary>
/// How to build one agent host.
/// </summary>
public sealed class AgentHostOptions
{
    public HannibalClientMode HannibalClient { get; set; } = HannibalClientMode.Substitute;

    /// <summary>
    /// The computer this agent believes to run on. Null: its system has no id. Tests only: an
    /// installed agent has no setting for that, or two of them could pass for the same computer.
    /// </summary>
    public Guid? SystemId { get; set; } = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>
    /// Applied after the harness defaults, so a test can deviate from them -
    /// for instance to point the agent at a port nothing listens on.
    /// </summary>
    public Action<RCloneServiceOptions>? ConfigureRCloneOptions { get; set; }

    /// <summary>
    /// Applied after the harness's GitWorker defaults (a per-test cache
    /// directory, real "git" on PATH) - for instance to point GitPath at a
    /// nonexistent binary (Gate D AC10).
    /// </summary>
    public Action<GitWorkerOptions>? ConfigureGitWorkerOptions { get; set; }

    /// <summary>
    /// Applied after the harness's own service overrides.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }

    /// <summary>
    /// Makes the agent's connection to the Hannibal hub, which production code
    /// asks for with its own address and login.
    ///
    /// <para>Left null - the default - the agent gets a connection object that
    /// is never started, and <c>HubConnectionService</c> knows nothing of it. <c>RCloneService</c> still resolves
    /// <c>connections["hannibal"]</c> in its constructor
    /// (<c>RCloneService.cs:145</c>) and only ever subscribes to it.</para>
    ///
    /// <para>Set it, and the connection is started for real. That matters for
    /// more than notifications: without it the agent only notices new work on
    /// its 120-second safety-net poll
    /// (<c>_jobPollInterval</c>, <c>RCloneService.cs:64</c>).</para>
    /// </summary>
    public HubConnectionFactory? HubConnectionFactory { get; set; }
}

/// <summary>
/// Gate 2 of <c>plan-e2e-test-harness.md</c>: hosts the real
/// <c>BackerAgent</c> in-process, wired to an <see cref="RCloneStub"/> instead
/// of an rclone process and to a substitute Hannibal client instead of a
/// server.
///
/// <para>Everything that would reach the network, spawn a process, or read the
/// developer's own configuration is replaced:</para>
/// <list type="bullet">
/// <item><c>RCloneService:RCloneUrl</c> points at the stub and
/// <c>SkipProcessStart</c> is set, so no rclone binary can ever be
/// launched;</item>
/// <item><see cref="IHannibalServiceClient"/> is an NSubstitute double - the
/// agent never talks to an API;</item>
/// <item><see cref="ConfigHelper{TOptions}"/> is rebuilt against a throwaway
/// directory, because the production registration in
/// <c>BackerAgent/Program.cs</c> layers in the user secrets and the config
/// files of whoever runs the tests;</item>
/// <item><c>HubConnectionService</c> gets no connections, so nothing tries to open
/// one. The connection object itself stays, because
/// <c>RCloneService</c> resolves <c>connections["hannibal"]</c> in its
/// constructor (<c>RCloneService.cs:145</c>) and only ever subscribes to it.
/// </item>
/// </list>
/// </summary>
public sealed class AgentHostFactory : WebApplicationFactory<BackerAgentHost>
{
    private readonly string _configDirectory =
        Path.Combine(Path.GetTempPath(), "backer-agent-tests", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Throwaway directory this agent writes <c>backer-rclone.conf</c> into.
    /// Per factory, so hosts running in parallel cannot race on one file.
    /// </summary>
    public string RCloneConfigDirectory => Path.Combine(_configDirectory, "rclone");

    /// <summary>
    /// Throwaway directory this agent's <c>GitWorkerService</c> uses as its
    /// bare mirror cache root - NEVER the real machine config dir a
    /// production agent defaults to (WorkerGit/DependencyInjection.cs).
    /// </summary>
    public string GitCacheDirectory => Path.Combine(_configDirectory, "git-cache");

    private readonly AgentHostOptions _options;

    private AgentHostFactory(RCloneStub stub, AgentHostOptions options)
    {
        Stub = stub;
        _options = options;
    }

    /// <summary>The rclone stand-in this agent talks to.</summary>
    public RCloneStub Stub { get; }

    /// <summary>The Hannibal API double. Configure it before touching <see cref="Services"/>.</summary>
    public IHannibalServiceClient Hannibal { get; } = Substitute.For<IHannibalServiceClient>();

    /// <summary>
    /// Starts a stub and builds an agent host pointed at it. The agent is not
    /// running yet - the host is built lazily on first access to
    /// <see cref="Services"/>, which is what <see cref="StartAgentAsync"/> does.
    /// </summary>
    public static Task<AgentHostFactory> CreateAsync(
        Action<RCloneServiceOptions>? configureRCloneOptions)
        => CreateAsync(new AgentHostOptions { ConfigureRCloneOptions = configureRCloneOptions });

    public static async Task<AgentHostFactory> CreateAsync(AgentHostOptions? options = null)
    {
        options ??= new AgentHostOptions();

        var stub = await RCloneStub.StartAsync();
        var factory = new AgentHostFactory(stub, options);

        if (options.HannibalClient == HannibalClientMode.Substitute)
        {
            /*
             * A user must exist or _checkOnlineImpl treats it as an
             * authentication failure and parks in WaitConfig
             * (RCloneService.cs:1104-1116).
             */
            factory.Hannibal
                .GetUserAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new Microsoft.AspNetCore.Identity.IdentityUser("agent-test-user"));

            factory.Hannibal
                .GetStoragesAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<Storage>().AsEnumerable());

            factory.Hannibal
                .GetComputersAsync(Arg.Any<CancellationToken>())
                .Returns(Array.Empty<Computer>().AsEnumerable());

            factory.Hannibal
                .AcquireNextJobAsync(Arg.Any<AcquireParams>(), Arg.Any<CancellationToken>())
                .Returns((Job?)null);
        }

        return factory;
    }

    /// <summary>
    /// Builds the host and waits for the service to reach
    /// <see cref="RCloneServiceState.ServiceState.Running"/>.
    /// </summary>
    public async Task StartAgentAsync(TimeSpan? timeout = null)
    {
        _ = Services;
        await WaitForStateAsync(RCloneServiceState.ServiceState.Running, timeout);
    }

    /// <summary>The hosted <see cref="RCloneService"/> instance.</summary>
    public RCloneService Service =>
        Services.GetServices<IHostedService>().OfType<RCloneService>().Single();

    /// <summary>The hosted <see cref="GitWorkerService"/> instance.</summary>
    public GitWorkerService GitService =>
        Services.GetServices<IHostedService>().OfType<GitWorkerService>().Single();

    /// <summary>What this agent's <c>config.json</c> holds, which is all <c>PUT /config</c> writes.</summary>
    public RCloneServiceOptions StoredOptions() =>
        Services.GetRequiredService<ConfigHelper<RCloneServiceOptions>>().Load();

    /// <summary>The state the service is in right now.</summary>
    public RCloneServiceState.ServiceState CurrentState => Service._state.State;

    /// <summary>
    /// The agent's connection to the Hannibal hub - the one
    /// <c>RCloneService</c> subscribes to for <c>NewJobAvailable</c>.
    /// </summary>
    public HubConnection HannibalConnection =>
        Services.GetRequiredService<Dictionary<string, HubConnection>>()["hannibal"];

    /// <summary>
    /// Waits for the hub connection to reach <paramref name="state"/>.
    /// </summary>
    public async Task WaitForHubStateAsync(
        HubConnectionState state,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));

        while (DateTime.UtcNow < deadline)
        {
            if (HannibalConnection.State == state)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException(
            $"The hub connection did not reach {state}; it is {HannibalConnection.State}.");
    }

    /// <summary>
    /// Waits for the service to reach a state. A ceiling on a condition, not a
    /// sleep: it returns as soon as the state is reached.
    /// </summary>
    public async Task WaitForStateAsync(
        RCloneServiceState.ServiceState state,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var service = Service;

        while (DateTime.UtcNow < deadline)
        {
            if (service._state.State == state)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException(
            $"Agent did not reach {state} within the timeout; it is in {service._state.State}.");
    }


    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        /*
         * No logging provider is added here on purpose. BackerAgent/Program.cs:59
         * calls builder.Host.UseSerilog(), whose parameterless form replaces the
         * logger factory outright, so any provider a test adds receives nothing.
         * Assertions therefore use state and recorded stub requests, never logs.
         */

        var effective = _effectiveOptions();
        var effectiveGit = _effectiveGitWorkerOptions(effective);

        /*
         * The same values have to reach raw configuration as well, not only the
         * options pipeline, for code that binds IConfiguration itself. The
         * account goes into config.json, where an installed agent has it.
         */
        if (effective.BackerUsername != null)
        {
            Directory.CreateDirectory(_configDirectory);
            File.WriteAllText(
                Path.Combine(_configDirectory, "config.json"),
                JsonSerializer.Serialize(new
                {
                    RCloneService = new
                    {
                        effective.BackerUsername, effective.BackerPassword,
                        // A mistyped address: BackerControl offers this very word.
                        UrlSignalR = "nothing"
                    }
                }));
        }

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RCloneService:UrlSignalR"] = effective.UrlSignalR,
                ["RCloneService:RClonePath"] = effective.RClonePath,
                ["RCloneService:RCloneOptions"] = effective.RCloneOptions,
                ["RCloneService:RCloneUrl"] = effective.RCloneUrl,
                ["RCloneService:ConfigDirectory"] = effective.ConfigDirectory,
                ["RCloneService:SkipProcessStart"] = effective.SkipProcessStart ? "true" : "false",
                ["RCloneService:SkipJobAcquisition"] = effective.SkipJobAcquisition ? "true" : "false",
                ["RCloneService:MaxSmbConnections"] = effective.MaxSmbConnections?.ToString(),
                ["RCloneService:Autostart"] = effective.Autostart ? "true" : "false",

                ["GitWorker:GitPath"] = effectiveGit.GitPath,
                ["GitWorker:CacheRoot"] = effectiveGit.CacheRoot,
                ["GitWorker:SkipJobAcquisition"] = effectiveGit.SkipJobAcquisition ? "true" : "false"
            });
        });

        builder.ConfigureServices(services =>
        {
            if (_options.HannibalClient == HannibalClientMode.Substitute)
            {
                services.RemoveAll<IHannibalServiceClient>();
                services.AddSingleton(Hannibal);
            }

            services.RemoveAll<SystemId>();
            services.AddSingleton<SystemId>(new FixedSystemId(_options.SystemId));

            services.RemoveAll<ConfigHelper<RCloneServiceOptions>>();
            services.AddSingleton(sp =>
            {
                Directory.CreateDirectory(_configDirectory);
                var helper = new ConfigHelper<RCloneServiceOptions>(
                    sp.GetRequiredService<ILogger<ConfigHelper<RCloneServiceOptions>>>(),
                    b => b,
                    "BackerTests",
                    _configDirectory);

                // As in BackerAgent/Program.cs.
                ((IConfigurationBuilder)sp.GetRequiredService<IConfiguration>())
                    .AddConfiguration(helper.Configuration);
                return helper;
            });

            if (_options.HubConnectionFactory is not null)
            {
                services.RemoveAll<HubConnectionFactory>();
                services.AddSingleton(_options.HubConnectionFactory);
            }
            else
            {
                services.RemoveAll<Dictionary<string, HubConnection>>();
                services.AddSingleton(new Dictionary<string, HubConnection>
                {
                    ["hannibal"] = new HubConnectionBuilder()
                        .WithUrl("http://127.0.0.1:1/hannibal")
                        .Build()
                });

                // Nothing to connect to, so it gets no connection to keep open.
                services.RemoveAll<HubConnectionService>();
                services.AddSingleton(new HubConnectionService(new Dictionary<string, HubConnection>()));
            }

            /*
             * PostConfigure runs after every Configure, so this wins over the
             * configuration binding regardless of the order in which
             * BackerAgent/Program.cs assembled its sources.
             */
            services.PostConfigure<RCloneServiceOptions>(options => _apply(effective, options));
            services.PostConfigure<GitWorkerOptions>(options => _applyGit(effectiveGit, options));

            _options.ConfigureServices?.Invoke(services);
        });
    }


    /// <summary>
    /// The options this agent should run with: harness defaults, then whatever
    /// the test asked for.
    /// </summary>
    private RCloneServiceOptions _effectiveOptions()
    {
        var options = new RCloneServiceOptions
        {
            BackerUsername = "agent-test-user",
            BackerPassword = "not-a-real-password",

            /*
             * _checkConfig (RCloneService.cs:1762-1771) refuses to start unless
             * all of these are non-empty. RClonePath is deliberately a path
             * that does not exist: with SkipProcessStart honoured, nothing may
             * try to run it.
             */
            RClonePath = "no-such-rclone-binary",
            RCloneOptions = "rcd",
            UrlSignalR = "http://127.0.0.1:1",

            RCloneUrl = Stub.AddressWithLogin,
            SkipProcessStart = true,
            Autostart = true,

            /*
             * Without this the agent rewrites the real backer-rclone.conf of
             * the machine running the tests: it is written on every StartAsync
             * and again after every backend login. Two hosts in parallel also raced on that one file.
             */
            ConfigDirectory = RCloneConfigDirectory
        };

        _options.ConfigureRCloneOptions?.Invoke(options);
        return options;
    }


    private static void _apply(RCloneServiceOptions source, RCloneServiceOptions target)
    {
        target.RClonePath = source.RClonePath;
        target.RCloneOptions = source.RCloneOptions;
        target.RCloneUrl = source.RCloneUrl;
        target.SkipProcessStart = source.SkipProcessStart;
        target.SkipJobAcquisition = source.SkipJobAcquisition;
        target.MaxSmbConnections = source.MaxSmbConnections;
        target.ConfigDirectory = source.ConfigDirectory;
        target.UrlSignalR = source.UrlSignalR;
        target.Autostart = source.Autostart;
    }

    /// <summary>
    /// The GitWorker options this agent should run with: a per-test cache
    /// directory (never WorkerGit/DependencyInjection.cs's machine-wide
    /// default) and real "git" on PATH, then whatever the test asked for -
    /// same dual mechanism (in-memory configuration + PostConfigure) as
    /// <see cref="_effectiveOptions"/>, for the same reason.
    ///
    /// <para><c>SkipJobAcquisition</c> defaults to whatever the rclone side
    /// resolved to, so a test that only calls
    /// <c>AgentHostFactory.CreateAsync(o =&gt; o.SkipJobAcquisition = true)</c>
    /// (the RCloneServiceOptions overload) still gets an agent that never
    /// acquires anything on either engine - matching that switch's
    /// documented, agent-wide intent (CLAUDE.md). A test wanting the two
    /// engines to disagree sets <see cref="AgentHostOptions.ConfigureGitWorkerOptions"/>
    /// explicitly, which runs after this default and wins.</para>
    /// </summary>
    private GitWorkerOptions _effectiveGitWorkerOptions(RCloneServiceOptions rcloneEffective)
    {
        var options = new GitWorkerOptions
        {
            GitPath = "git",
            CacheRoot = GitCacheDirectory,
            SkipJobAcquisition = rcloneEffective.SkipJobAcquisition
        };

        _options.ConfigureGitWorkerOptions?.Invoke(options);
        return options;
    }

    private static void _applyGit(GitWorkerOptions source, GitWorkerOptions target)
    {
        target.GitPath = source.GitPath;
        target.CacheRoot = source.CacheRoot;
        target.JobTimeout = source.JobTimeout;
        target.StallTimeout = source.StallTimeout;
        target.MinFreeDiskBytes = source.MinFreeDiskBytes;
        target.SkipJobAcquisition = source.SkipJobAcquisition;
    }

    private sealed class FixedSystemId(Guid? id) : SystemId
    {
        public override Guid? Read() => id;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing)
        {
            return;
        }

        Stub.DisposeAsync().AsTask().GetAwaiter().GetResult();

        try
        {
            if (Directory.Exists(_configDirectory))
            {
                _deleteDirectoryEvenIfReadOnly(_configDirectory);
            }
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// A plain recursive delete refuses on Windows once
    /// <see cref="GitCacheDirectory"/> has real git objects/pack files under
    /// it - git marks them read-only, and .NET's <c>Directory.Delete</c>
    /// does not clear that first. Same technique as
    /// <c>WorkerGit.Tests/TestSupport/GitTestRepo.CorruptOnePackFile</c> and
    /// <c>WorkerGit/Services/GitCacheManager._deleteDirectory</c>.
    /// </summary>
    private static void _deleteDirectoryEvenIfReadOnly(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        Directory.Delete(path, recursive: true);
    }
}
