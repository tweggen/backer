using System.Net;
using System.Text.Json;
using FluentAssertions;
using Hannibal;
using Hannibal.Client;
using Hannibal.Configuration;
using Hannibal.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using OAuth2.Infrastructure;
using RestSharp;
using TestSupport.Agent;
using WorkerRClone.Services;
using Xunit;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// People have two accounts with the same cloud, or two NAS. With one login for both, a
/// backup for the second account goes to the first one, and a Sync deletes files there (BAK-91).
/// </summary>
public class StoragesOfOneTypeTests
{
    [Fact]
    public async Task TwoAccountsWithOneCloud_KeepTheirLogins()
    {
        var first = _cloud(1, "first");
        var second = _cloud(2, "second");
        var job = new TaskCompletionSource<Job?>();
        using var agent = await _startAsync([first, second], job.Task);

        var before = await _remotesAsync(agent);
        _tokensOf(before["first"]).Should().Be(("access-1-of-first", "refresh-of-first"));
        _tokensOf(before["second"]).Should().Be(("access-1-of-second", "refresh-of-second"));

        // Meanwhile the login of the second one has expired, see _answerLogins.
        agent.Hannibal.ClearReceivedCalls();
        await _runJobAsync(agent, job, first, second);

        var after = await _remotesAsync(agent);
        after["first"].Should().BeEquivalentTo(before["first"]);
        _tokensOf(after["second"]).Should().Be(("access-2-of-second", "refresh-of-second"));

        var saved = agent.Hannibal.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IHannibalServiceClient.UpdateStorageAsync))
            .Should().ContainSingle().Subject.GetArguments();
        saved[0].Should().Be(2);
        saved[1].Should().BeOfType<Storage>().Which.AccessToken.Should().Be("access-2-of-second");
    }


    [Theory]
    [InlineData("smb", "host")]
    [InlineData("nextcloud", "url")]
    public async Task TwoServersOfOneType_KeepTheirLogins(string technology, string address)
    {
        Storage[] storages = [_server(1, "attic"), _server(2, "cellar")];
        var job = new TaskCompletionSource<Job?>();
        using var agent = await _startAsync(storages, job.Task);
        await _shouldBeApartAsync();

        await _runJobAsync(agent, job, storages[0], storages[1]);
        await _shouldBeApartAsync();

        async Task _shouldBeApartAsync()
        {
            var remotes = await _remotesAsync(agent);
            foreach (var name in new[] { "attic", "cellar" })
            {
                remotes[name][address].Should().Contain($"{name}.example.com");
                remotes[name]["user"].Should().Be($"user-of-{name}");
            }
        }

        Storage _server(int id, string name) => new()
        {
            Id = id, Technology = technology, UriSchema = name, Host = $"{name}.example.com",
            Username = $"user-of-{name}", Password = "secret"
        };
    }


    [Fact]
    public async Task AStorageThatGetsAnotherType_GetsAnotherState()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var storages = agent.Services.GetRequiredService<RCloneStorages>();
        var storage = new Storage { Id = 1, Technology = "smb", UriSchema = "nas", Host = "nas" };
        await storages.FindStorageState(storage, CancellationToken.None);

        var state = await storages.FindStorageState(
            new Storage(storage) { Technology = "local", Host = "" }, CancellationToken.None);

        state.RCloneParameters.Should().Contain("type", "local");
    }


    [Fact]
    public async Task ManyJobsAtOnce_GetTheLoginsOfTheirStorages()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var storages = agent.Services.GetRequiredService<RCloneStorages>();

        var states = await Task.WhenAll(Enumerable.Range(0, 4000).Select(i => Task.Run(async () =>
        {
            var host = $"nas-{i % 1000}";
            var state = await storages.FindStorageState(
                new Storage { Id = i % 1000, Technology = "smb", UriSchema = host, Host = host }, CancellationToken.None);
            return (Expected: host, Actual: state.RCloneParameters["host"]);
        }))).WaitAsync(TimeSpan.FromSeconds(15)); // Without a lock, the map may break and search for ever.

        states.Should().OnlyContain(s => s.Actual == s.Expected);
    }


    #region Helpers

    private static Storage _cloud(int id, string name) => new()
    {
        Id = id, Technology = "dropbox", UriSchema = name, ClientId = "id", ClientSecret = "secret",
        AccessToken = "old", RefreshToken = $"refresh-of-{name}", ExpiresAt = DateTime.UtcNow.AddHours(-1)
    };


    private static async Task<AgentHostFactory> _startAsync(Storage[] storages, Task<Job?> job)
    {
        var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions { ConfigureServices = _answerLogins });
        agent.Hannibal.GetStoragesAsync(Arg.Any<CancellationToken>()).Returns(storages.AsEnumerable());
        agent.Hannibal.GetStorageAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new Storage(storages.Single(s => s.Id == call.Arg<int>())));
        // The agent asks as soon as it runs, and then waits for this one.
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities.StartsWith("rclone")), Arg.Any<CancellationToken>())
            .Returns(_ => job, _ => Task.FromResult<Job?>(null));
        await agent.StartAgentAsync();
        return agent;
    }


    /// <summary>
    /// A cloud that gives everybody a new access token for the refresh token. The first one of
    /// "second" expires at once. No request leaves this computer.
    /// </summary>
    private static void _answerLogins(IServiceCollection services)
    {
        var counts = new Dictionary<string, int>();
        var client = Substitute.For<IRestClient>();
        client.ExecuteAsync(Arg.Any<IRestRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var account = call.Arg<IRestRequest>().Parameters.Single(p => p.Name == "refresh_token")
                .Value!.ToString()!["refresh-of-".Length..];
            var count = counts[account] = counts.GetValueOrDefault(account) + 1;
            var seconds = account == "second" && count == 1 ? 0 : 3600;
            return new RestResponse
            {
                StatusCode = HttpStatusCode.OK, ResponseStatus = ResponseStatus.Completed,
                Content = $$"""{"access_token":"access-{{count}}-of-{{account}}","expires_in":{{seconds}}}"""
            };
        });
        var transport = Substitute.For<IRequestFactory>();
        transport.CreateClient().Returns(client);
        transport.CreateRequest().Returns(_ => new RestRequest());
        services.RemoveAll<IOAuth2ClientFactory>();
        services.AddSingleton<IOAuth2ClientFactory>(new OAuth2ClientFactory(new OAuthOptions(), () => transport));
    }


    /// <summary>Returns when rclone was told to copy, from when on it uses its configuration.</summary>
    private static async Task _runJobAsync(
        AgentHostFactory agent, TaskCompletionSource<Job?> job, Storage source, Storage destination)
    {
        // As the server sends them: other objects than those that the agent has read before.
        job.SetResult(new Job
        {
            Id = 1, Operation = Rule.RuleOperation.Copy,
            SourceEndpoint = new Endpoint { Path = "a", Storage = new Storage(source) },
            DestinationEndpoint = new Endpoint { Path = "b", Storage = new Storage(destination) }
        });
        await agent.Stub.WaitForRequestAsync("/sync/copy", 1, TimeSpan.FromSeconds(30));
    }


    /// <summary>What rclone reads.</summary>
    private static async Task<Dictionary<string, Dictionary<string, string>>> _remotesAsync(AgentHostFactory agent)
    {
        var text = await File.ReadAllTextAsync(Path.Combine(agent.RCloneConfigDirectory, "backer-rclone.conf"));
        return text.Split('[', StringSplitOptions.RemoveEmptyEntries).ToDictionary(
            section => section[..section.IndexOf(']')],
            section => section.Split('\n').Skip(1).Where(line => line.Contains(" = "))
                .Select(line => line.Trim().Split(" = ", 2)).ToDictionary(pair => pair[0], pair => pair[1]));
    }


    private static (string?, string?) _tokensOf(Dictionary<string, string> remote)
    {
        var token = JsonDocument.Parse(remote["token"]).RootElement;
        return (token.GetProperty("access_token").GetString(), token.GetProperty("refresh_token").GetString());
    }

    #endregion
}
