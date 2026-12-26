using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Hannibal;
using Hannibal.Configuration;
using Hannibal.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OAuth2.Infrastructure;
using RestSharp;
using TestSupport.Agent;
using TestSupport.RClone;
using WorkerRClone.Models;
using WorkerRClone.Services;
using WorkerRClone.Services.Providers;
using Xunit;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// Step 3 of plan-multi-user-security.md: what others on the same computer or
/// network can get out of the agent, and out of its log.
/// </summary>
public class AgentHardeningTests
{
    // ------------------------------------------------------------ local port

    /// <summary>
    /// The test host does not open the ports, so this reads what Program.cs
    /// asks Kestrel for. That list is not public.
    /// </summary>
    [Fact]
    public async Task BothPorts_ListenOnThisComputerOnly()
    {
        using var agent = await AgentHostFactory.CreateAsync();

        var kestrel = agent.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        var listeners = (IEnumerable)typeof(KestrelServerOptions)
            .GetProperty("CodeBackedListenOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(kestrel)!;

        listeners.Cast<object>().Select(l => l.ToString())
            .Should().BeEquivalentTo("http://localhost:5931", "http://localhost:53682");
    }


    [Fact]
    public async Task OnlyRequestsFromThisComputerItself_AreAnswered()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        using var client = agent.CreateClient();

        foreach (var (url, origin, allowed) in new[]
                 {
                     ("http://localhost:5931/status", null, true),
                     ("http://127.0.0.1:5931/status", null, true),
                     ("http://[::1]:5931/status", null, true),
                     ("http://localhost:5931/status", "http://localhost:5931", true),
                     ("http://192.168.1.5:5931/status", null, false),
                     ("http://rebound.example.com:5931/status", null, false),
                     ("http://localhost.example.com:5931/status", null, false),
                     ("http://localhost:5931/status", "https://example.com", false),
                     ("http://localhost:5931/status", "http://localhost:3000", false),
                     ("http://localhost:5931/status", "null", false),
                     ("http://localhost:53682/status", "https://example.com", false),
                     ("http://rebound.example.com:53682/", (string?)null, false)
                 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (origin != null)
            {
                request.Headers.Add("Origin", origin);
            }

            var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(
                allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, $"of {url} with the origin {origin}");
        }
    }


    [Fact]
    public async Task AWebPage_CannotControlTheAgent()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        await agent.StartAgentAsync();
        using var client = agent.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://example.com");
        var body = new { UrlSignalR = "https://example.com", BackerUsername = "agent-test-user" };

        foreach (var response in new[]
                 {
                     await client.PostAsync("/stop", null),
                     await client.PostAsync("/quit", null),
                     await client.PutAsJsonAsync("/config", body),
                     await client.PostAsync("/backercontrolhub/negotiate?negotiateVersion=1", null)
                 })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        agent.CurrentState.Should().Be(RCloneServiceState.ServiceState.Running);
    }


    /// <summary>The provider's page sends the browser here, so an origin is no reason to refuse.</summary>
    [Fact]
    public async Task TheOAuth2ReturnPage_AcceptsAForeignOrigin()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        using var client = agent.CreateClient(new() { BaseAddress = new Uri("http://localhost:53682") });
        client.DefaultRequestHeaders.Add("Origin", "https://login.example.com");

        var response = await client.GetAsync("/");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("No temporary code");
    }


    // --------------------------------------------------------- configuration

    [Fact]
    public async Task TheConfiguration_IsShownWithoutThePassword()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        using var client = agent.CreateClient();

        var answer = await client.GetFromJsonAsync<Dictionary<string, object>>("/config");

        answer!.Keys.Should().BeEquivalentTo("urlSignalR", "backerUsername", "autostart", "hasPassword");
        answer["hasPassword"].ToString().Should().Be("True");
        answer["backerUsername"].ToString().Should().Be("agent-test-user");
    }


    [Theory]
    [InlineData("", "not-a-real-password")]
    [InlineData(null, "not-a-real-password")]
    [InlineData("a new one", "a new one")]
    public async Task SavingWithoutAPassword_KeepsTheStoredOne(string? password, string expected)
    {
        using var agent = await AgentHostFactory.CreateAsync();
        using var client = agent.CreateClient();

        // With what a caller might add to have the credentials written elsewhere.
        var response = await client.PutAsJsonAsync("/config", new
        {
            UrlSignalR = "https://backer.example.com", BackerUsername = "Agent-Test-User", BackerPassword = password,
            Autostart = true, ConfigDirectory = "/tmp/elsewhere", RCloneUrl = "http://example.com",
            RClonePath = "/tmp/program"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = agent.StoredOptions();
        stored.BackerPassword.Should().Be(expected);
        stored.UrlSignalR.Should().Be("https://backer.example.com");
        stored.Autostart.Should().BeTrue();
        stored.ConfigDirectory.Should().BeNull();
        stored.RCloneUrl.Should().BeNull();
        stored.RClonePath.Should().BeNull();
    }


    [Fact]
    public async Task AnotherAccount_NeedsItsPassword()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        using var client = agent.CreateClient();

        var response = await client.PutAsJsonAsync("/config",
            new { UrlSignalR = "https://backer.example.com", BackerUsername = "somebody-else", BackerPassword = "" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        agent.StoredOptions().BackerUsername.Should().Be("agent-test-user");
    }


    // ------------------------------------------------------------------- log

    /// <summary>
    /// Runs through everything that handles a secret, and then reads the file
    /// the agent logs to.
    /// </summary>
    [Fact]
    public async Task NoCredential_ReachesTheLog()
    {
        string Secret(string name) => $"{name}-{Guid.NewGuid():N}";
        var user = $"user-{Guid.NewGuid():N}";
        var password = Secret("password");
        var newPassword = Secret("new-password");
        var code = Secret("code");
        var legacyLogin = Secret("legacy-rc-pass");
        var dropbox = _dropboxStorage(Secret);
        var smb = new Storage
        {
            Technology = "smb", UriSchema = "nas", Host = "nas.example.com",
            Username = "nas-user", Password = Secret("nas-password")
        };
        var before = _logFiles().ToDictionary(f => f.FullName, f => f.Length);

        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureRCloneOptions = options =>
            {
                _startAStandIn(options);
                options.BackerUsername = user;
                options.BackerPassword = password;
                options.RCloneOptions = $"--log-level DEBUG --rc-user \"who\" --rc-pass \"{legacyLogin}\" rcd";
            },
            ConfigureServices = services => _answerTokenRequests(services, dropbox, Secret, out _)
        });
        agent.Hannibal.GetStoragesAsync(Arg.Any<CancellationToken>()).Returns(new[] { dropbox, smb });
        await agent.StartAgentAsync();
        using var client = agent.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret("bearer"));
        (await client.PutAsJsonAsync("/config", new
        {
            UrlSignalR = "https://backer.example.com", BackerUsername = user, BackerPassword = newPassword
        })).EnsureSuccessStatusCode();
        await client.GetAsync("/config");
        await client.GetAsync($"http://localhost:53682/?code={code}&state={code}");
        // The new configuration arrives when the file watcher notices it.
        await _waitUntilAsync(() => _newLogText(before).Contains($"options changed to BackerUsername = {user}"));
        var rclone = RCloneStandIn.ReadStarted(agent.RCloneConfigDirectory);

        var log = _newLogText(before);

        log.Should().Contain(agent.RCloneConfigDirectory, "otherwise this is not the log of this agent");
        foreach (var secret in new[]
                 {
                     password, newPassword, code, legacyLogin, rclone.Password!, dropbox.ClientSecret,
                     dropbox.AccessToken, dropbox.RefreshToken, smb.Password, "Bearer bearer-"
                 })
        {
            secret.Should().NotBeNullOrEmpty();
            log.Contains(secret).Should().BeFalse($"{secret} must not be in the log");
        }
    }


    // ---------------------------------------------------------------- rclone

    /// <summary>
    /// With the options of an earlier version, which still contain its login,
    /// and with an rclone left over on the port that version used.
    /// </summary>
    [Fact]
    public async Task TheAgentStartsItsOwnRclone_WithALoginOnlyItKnows()
    {
        await using var leftover = await _tryStartLeftoverAsync();
        var logins = new List<string>();

        for (var run = 0; run < 2; run++)
        {
            Process process;
            using (var agent = await AgentHostFactory.CreateAsync(options =>
                   {
                       _startAStandIn(options);
                       options.RCloneOptions =
                           "--log-level info --rc-addr=0.0.0.0:5572 --rc-user \"who\" --rc-pass \"how\" rcd";
                   }))
            {
                await agent.StartAgentAsync();

                var rclone = RCloneStandIn.ReadStarted(agent.RCloneConfigDirectory);
                process = Process.GetProcessById(rclone.ProcessId);
                rclone.Address.Should().StartWith("http://127.0.0.1:").And.NotEndWith(":5572");
                rclone.Arguments.Skip(1).Should().Equal("--log-level", "info", "rcd");
                logins.Add(rclone.Password!);

                (await _askRcloneAsync(rclone, "who", "how")).Should().Be(HttpStatusCode.Unauthorized);
                (await _askRcloneAsync(rclone, rclone.Username!, rclone.Password!)).Should().Be(HttpStatusCode.OK);

                using var client = agent.CreateClient();
                foreach (var path in new[] { "/config", "/status", "/jobtransfers", "/version" })
                {
                    (await client.GetStringAsync(path)).Should().NotContain(rclone.Password);
                }
            }

            process.WaitForExit(TimeSpan.FromSeconds(10)).Should().BeTrue("it must not outlive the agent");
        }

        logins.Should().OnlyHaveUniqueItems().And.OnlyContain(login => login.Length >= 32);
        leftover?.Requests.Should().BeEmpty();
    }


    [Theory]
    [InlineData("--log-level info --rc-user \"who\" --rc-pass \"how\" rcd", "--log-level info rcd")]
    [InlineData("--rc-user=who --rc-pass='how' rcd", "rcd")]
    [InlineData("--rc-pass=\"with a space\" rcd", "rcd")]
    [InlineData("rcd --rc-addr :5572 --rc-no-auth --rc-htpasswd /etc/x", "rcd")]
    [InlineData("--rc-no-auth=true rcd --rc-web-gui", "rcd --rc-web-gui")]
    [InlineData("--transfers 4 rcd", "--transfers 4 rcd")]
    [InlineData(null, "")]
    public void ConfiguredRcloneOptions_DoNotDecideWhoMayUseIt(string? configured, string expected)
        => string.Join(' ', RCloneService._withoutRemoteControlFlags(configured)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Should().Be(expected);


    [Fact]
    public async Task TheRcloneConfiguration_HoldsOnlyTheStoragesOfThisAccount()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        agent.Hannibal.GetStoragesAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { new Storage { Technology = "local", UriSchema = "mine" } });
        Directory.CreateDirectory(agent.RCloneConfigDirectory);
        var file = Path.Combine(agent.RCloneConfigDirectory, "backer-rclone.conf");
        await File.WriteAllTextAsync(file, "[previous-account]\ntype = dropbox\ntoken = previous\n\n[mine]\nold = value\n");

        await agent.StartAgentAsync();

        (await File.ReadAllTextAsync(file)).Should()
            .Contain("[mine]").And.NotContain("previous").And.NotContain("old");
    }


    // ---------------------------------------------------------------- tokens

    [Theory]
    [InlineData("onedrive")]
    [InlineData("dropbox")]
    public async Task Tokens_AreRefreshedWithTheCredentialsOfTheStorage(string technology)
    {
        using (var untouched = await AgentHostFactory.CreateAsync())
        {
            var ownCredentials = () => untouched.Services.GetRequiredService<IOAuth2ClientFactory>()
                .CreateOAuth2Client(Guid.Empty, technology);
            ownCredentials.Should().Throw<KeyNotFoundException>("the agent has no credentials of its own");
        }

        var storage = _dropboxStorage(name => $"the-{name}");
        storage.Technology = technology;
        List<IRestRequest> requests = null!;
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureServices = services => _answerTokenRequests(services, storage, name => $"new-{name}", out requests)
        });
        var provider = agent.Services.GetRequiredService<IStorageProviderFactory>().GetProvider(technology);
        // The user has renamed it since the agent read it.
        agent.Hannibal.GetStorageAsync(storage.Id, Arg.Any<CancellationToken>())
            .Returns(new Storage(storage) { UriSchema = "renamed" });

        await provider.InitializeAsync(new StorageState { Storage = storage }, CancellationToken.None);

        await agent.Hannibal.Received(1).UpdateStorageAsync(
            storage.Id,
            Arg.Is<Storage>(s => s.UriSchema == "renamed" && s.AccessToken == "new-access-token"
                                 && s.RefreshToken == storage.RefreshToken && s.ExpiresAt == storage.ExpiresAt),
            Arg.Any<CancellationToken>());

        storage.AccessToken.Should().Be("new-access-token");
        var sent = requests.Should().ContainSingle().Subject.Parameters
            .ToDictionary(p => p.Name!, p => p.Value?.ToString());
        sent.Should().Contain("client_id", "the-client-id").And.Contain("client_secret", "the-client-secret")
            .And.Contain("refresh_token", "the-refresh-token");
    }


    /// <summary>
    /// There is no older rclone configuration to fall back to, so a cloud that
    /// cannot be reached for a moment must not stay unusable.
    /// </summary>
    [Fact]
    public async Task AStorageThatFailed_IsTriedAgain()
    {
        var storage = _dropboxStorage(name => name);
        var calls = 0;
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureServices = services => _answerTokenRequests(
                services, storage, name => ++calls == 1 ? throw new HttpRequestException("offline") : name, out _)
        });
        var storages = agent.Services.GetRequiredService<RCloneStorages>();

        var first = await storages.FindStorageState(storage, CancellationToken.None);
        var second = await storages.FindStorageState(storage, CancellationToken.None);

        first.RCloneParameters.Should().BeEmpty();
        second.RCloneParameters.Should().ContainKey("token");
    }


    // --------------------------------------------------------------- helpers

    private static void _startAStandIn(WorkerRClone.Configuration.RCloneServiceOptions options)
    {
        options.RCloneUrl = null;
        options.SkipProcessStart = false;
        options.RClonePath = RCloneStandIn.ExecutablePath;
    }


    private static Storage _dropboxStorage(Func<string, string> secret) => new()
    {
        Technology = "dropbox", UriSchema = "cloud", ClientId = "the-client-id",
        ClientSecret = secret("client-secret"), AccessToken = secret("access-token"),
        RefreshToken = secret("refresh-token"), ExpiresAt = DateTime.UtcNow.AddHours(-1)
    };


    /// <summary>The factory as the agent registers it, but no request leaves this computer.</summary>
    private static void _answerTokenRequests(
        IServiceCollection services, Storage storage, Func<string, string> secret, out List<IRestRequest> requests)
    {
        var sent = requests = new List<IRestRequest>();
        var client = Substitute.For<IRestClient>();
        client.ExecuteAsync(Arg.Any<IRestRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.Add(call.Arg<IRestRequest>());
            return new RestResponse
            {
                StatusCode = HttpStatusCode.OK, ResponseStatus = ResponseStatus.Completed,
                Content = $$"""{"access_token":"{{secret("access-token")}}","expires_in":3600}"""
            };
        });
        var transport = Substitute.For<IRequestFactory>();
        transport.CreateClient().Returns(client);
        transport.CreateRequest().Returns(_ => new RestRequest());
        services.RemoveAll<IOAuth2ClientFactory>();
        services.AddSingleton<IOAuth2ClientFactory>(new OAuth2ClientFactory(new OAuthOptions(), () => transport));
    }


    /// <summary>Null when something else, a real rclone for instance, has the port already.</summary>
    private static async Task<RCloneStub?> _tryStartLeftoverAsync()
    {
        try
        {
            return await RCloneStub.StartAsync(url: "http://127.0.0.1:5572");
        }
        catch (IOException)
        {
            return null;
        }
    }


    private static async Task<HttpStatusCode> _askRcloneAsync(
        RCloneStandIn.Started rclone, string username, string password)
    {
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        return (await client.PostAsync($"{rclone.Address}/config/listremotes", null)).StatusCode;
    }


    private static FileInfo[] _logFiles()
        => new DirectoryInfo(Tools.EnvironmentDetector.GetLogDir("Backer")) is { Exists: true } directory
            ? directory.GetFiles("service-*.log")
            : [];


    /// <summary>
    /// What was logged since. Other agents of this test run write to the same
    /// file; the secrets are unique, so that does not matter.
    /// </summary>
    private static string _newLogText(Dictionary<string, long> before)
    {
        var text = new StringBuilder();
        foreach (var file in _logFiles())
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            stream.Position = before.GetValueOrDefault(file.FullName);
            text.Append(new StreamReader(stream).ReadToEnd());
        }

        return text.ToString();
    }


    private static async Task _waitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException();
            }

            await Task.Delay(50);
        }
    }
}
