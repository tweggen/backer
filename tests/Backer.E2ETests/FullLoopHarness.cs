using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Hannibal;
using Hannibal.Client.Configuration;
using Hannibal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TestSupport.Agent;
using TestSupport.Api;
using TestSupport.RClone;
using WorkerGit.Configuration;
using WorkerRClone.Configuration;
using WorkerRClone.Models;

namespace Backer.E2ETests;

/// <summary>
/// Gate 3 of <c>plan-e2e-test-harness.md</c>: the real API and the real
/// agent in one process, joined by the API's <c>TestServer</c> handler, with a
/// stubbed rclone at the far end.
///
/// <code>
/// HTTP ─▶ Api ─▶ PostgreSQL
///          │
///          └─(RuleScheduler)─▶ Job ─▶ agent acquires ─▶ stub rclone
///                                          │
///                                          └─▶ reports ─▶ PostgreSQL
/// </code>
///
/// <para>The agent keeps its production client registration - including
/// <c>AutoAuthHandler</c> - and only its transport is redirected at the
/// in-memory server, so it registers, authenticates and polls for real. That is
/// the point of this layer: everything between the HTTP call and the rclone RC
/// call is the shipping code.</para>
///
/// <para>A host per test, rather than one shared for the run: the scheduler is
/// live here, and it caches rule state that a database reset would silently
/// invalidate.</para>
/// </summary>
public sealed class FullLoopHarness : IAsyncDisposable
{
    /// <summary>
    /// The API is reached over https because <c>Api/Program.cs</c> calls
    /// <c>UseHttpsRedirection()</c>; an http base address would earn a 307.
    /// </summary>
    private const string ApiBaseUrl = "https://localhost/";

    private const string HubUrl = ApiBaseUrl + "hannibal";

    private sealed class InMemoryHubConnectionFactory(BackerApiFactory api) : HubConnectionFactory
    {
        public override HubConnection CreateConnection(string hubUrl, Func<Task<string?>> accessTokenProvider)
            => new HubConnectionBuilder()
                .WithUrl(hubUrl, options =>
                {
                    options.AccessTokenProvider = accessTokenProvider;
                    options.HttpMessageHandlerFactory = _ => api.Server.CreateHandler();
                    options.Transports = HttpTransportType.LongPolling;
                })
                .Build();
    }

    private FullLoopHarness(BackerApiFactory api, AgentHostFactory agent, string userEmail)
    {
        Api = api;
        Agent = agent;
        UserEmail = userEmail;
    }

    public const string Password = "Full-Loop-Password-1!";

    public BackerApiFactory Api { get; }

    public AgentHostFactory Agent { get; }

    /// <summary>The rclone stand-in the agent talks to.</summary>
    public RCloneStub Stub => Agent.Stub;

    /// <summary>The identity both the REST calls and the agent use.</summary>
    public string UserEmail { get; }

    /// <summary>An API client carrying a bearer token for <see cref="UserEmail"/>.</summary>
    public HttpClient Client { get; private set; } = null!;

    /// <summary>
    /// <paramref name="configureGitWorkerOptions"/> is applied after the
    /// agent's own GitWorker defaults (a per-test cache directory, real
    /// "git" on PATH) - Gate D AC8's heartbeat test uses it to point
    /// <c>GitWorker:GitPath</c> at a stub that holds a job in flight well
    /// past the server's real 120s timeout.
    /// Without <paramref name="accountIsEntered"/> the agent starts like a new
    /// installation, until <see cref="EnterAccountAsync"/> is called.
    /// <paramref name="agentTokenLifetime"/> is how long the agent's logins last,
    /// an hour as in production if it is left out.
    /// </summary>
    public static async Task<FullLoopHarness> StartAsync(
        PostgresFixture fixture,
        Action<GitWorkerOptions>? configureGitWorkerOptions = null,
        bool accountIsEntered = true,
        TimeSpan? agentTokenLifetime = null)
    {
        /*
         * SchedulerMode.Enabled is what makes a Rule turn into a Job; HubMode.Real
         * so the agent's SignalR notifications are genuinely delivered rather
         * than merely recorded.
         */
        var api = new BackerApiFactory(fixture, SchedulerMode.Enabled, HubMode.Real);

        var email = $"agent-{Guid.NewGuid():N}@example.invalid";

        /*
         * Touching Services builds the host, which starts the scheduler. The
         * user has to exist before the agent's first login attempt.
         */
        _ = api.Services;
        var token = await api.RegisterAndGetTokenAsync(email, Password);
        api.DefaultTokenLifetime = agentTokenLifetime;

        var agent = await _createAgentAsync(api, accountIsEntered ? email : null, configureGitWorkerOptions);
        var harness = new FullLoopHarness(api, agent, email);

        harness.Client = api.CreateApiClient();
        harness.Client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);

        if (accountIsEntered)
        {
            await agent.StartAgentAsync();
        }
        else
        {
            _ = agent.Services;
        }

        return harness;
    }

    /// <summary>
    /// The same account on another computer. The caller disposes it, before the harness.
    /// </summary>
    public async Task<AgentHostFactory> StartOtherAgentAsync(Guid systemId)
    {
        var agent = await _createAgentAsync(Api, UserEmail, null, systemId);
        await agent.StartAgentAsync();
        return agent;
    }

    private static Task<AgentHostFactory> _createAgentAsync(
        BackerApiFactory api, string? email, Action<GitWorkerOptions>? configureGitWorkerOptions, Guid? systemId = null)
    {
        var agentOptions = new AgentHostOptions
        {
            HannibalClient = HannibalClientMode.Real,

            /*
             * A genuine SignalR connection over the TestServer. Long polling
             * rather than WebSockets: TestServer supports it without extra
             * plumbing, and the transport is not what is under test.
             *
             * This is load bearing, not decoration. Without it the agent only
             * learns about work on its 120-second safety-net poll, so anything
             * that requeues a job - a failed transfer, for instance - would take
             * two minutes to be picked up again.
             */
            HubConnectionFactory = new InMemoryHubConnectionFactory(api),

            ConfigureRCloneOptions = options =>
            {
                options.BackerUsername = email;
                options.BackerPassword = email != null ? Password : null;
            },
            ConfigureGitWorkerOptions = configureGitWorkerOptions,
            ConfigureServices = services =>
            {
                services.PostConfigure<HannibalServiceClientOptions>(
                    options => options.BaseUrl = ApiBaseUrl);
                services.PostConfigure<IdentityApiServiceOptions>(
                    options => options.BaseUrl = ApiBaseUrl);

                /*
                 * Typed clients are named after their interface, so naming them
                 * again here appends to the existing registration rather than
                 * replacing it: the AutoAuthHandler stays in the chain and only
                 * the transport underneath it changes.
                 */
                services.AddHttpClient(nameof(Hannibal.Client.IHannibalServiceClient))
                    .ConfigurePrimaryHttpMessageHandler(() => api.Server.CreateHandler());
                services.AddHttpClient(nameof(Hannibal.Client.IIdentityApiService))
                    .ConfigurePrimaryHttpMessageHandler(() => api.Server.CreateHandler());
            }
        };
        if (systemId != null)
        {
            agentOptions.SystemId = systemId;
        }

        return AgentHostFactory.CreateAsync(agentOptions);
    }

    /// <summary>
    /// The computer of <see cref="Agent"/>, once the server knows it. Without it, nobody gets the jobs of a
    /// storage that is a folder.
    /// </summary>
    public async Task<string> GetComputerIdAsync() =>
        (await WaitForAsync(context => context.Computers.SingleOrDefaultAsync(), "the agent to ask for a job")).Id;

    /// <summary>Configures the account in the running agent, as YourBacker does.</summary>
    /// <returns>What the agent wants the user to know.</returns>
    public async Task<string> EnterAccountAsync(string email)
    {
        using var client = Agent.CreateClient();
        var response = await client.PutAsJsonAsync("/config", new RCloneServiceOptions
        {
            BackerUsername = email, BackerPassword = Password, UrlSignalR = ApiBaseUrl
        });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>A connection to the hub like the agent's, but the test's own.</summary>
    public async Task<HubConnection> ConnectToHubAsync(string? token, Action<HubConnection> subscribe)
    {
        var connection = new InMemoryHubConnectionFactory(Api).CreateConnection(HubUrl, () => Task.FromResult(token));
        subscribe(connection);
        await connection.StartAsync();
        return connection;
    }

    /// <summary>The state the agent's rclone service is in right now.</summary>
    public RCloneServiceState.ServiceState AgentState => Agent.CurrentState;

    /// <summary>
    /// Runs <paramref name="work"/> against the same database the API writes
    /// to, so assertions are on real rows.
    /// </summary>
    public Task<T> WithContextAsync<T>(Func<HannibalContext, Task<T>> work) =>
        Api.WithContextAsync(work);

    /// <summary>
    /// Polls <paramref name="condition"/> against the database until it holds.
    /// A ceiling on a condition, not a sleep - it returns as soon as the
    /// condition is true, and names what it last saw when it does not.
    /// </summary>
    public async Task<T> WaitForAsync<T>(
        Func<HannibalContext, Task<T?>> condition,
        string describe,
        TimeSpan? timeout = null)
        where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));

        while (DateTime.UtcNow < deadline)
        {
            var found = await WithContextAsync(condition);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for {describe}.");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        /*
         * The agent first: it polls the API, and tearing the API down under it
         * produces noisy failures on the way out.
         */
        Agent.Dispose();
        await Api.DisposeAsync();
    }
}
