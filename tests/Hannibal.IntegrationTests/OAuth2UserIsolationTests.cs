using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Hannibal.Configuration;
using Hannibal.Data;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Endpoint = Hannibal.Models.Endpoint;

namespace Hannibal.IntegrationTests;

/// <summary>
/// Step 2 of plan-multi-user-security.md: tokens end up with the user who
/// asked for them, and OAuth client credentials come from the server only.
/// </summary>
[Collection(PostgresCollection.Name)]
public class OAuth2UserIsolationTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string Callback = "/api/hannibal/v1/users/processOAuth2Result";
    private const string SharedEmail = "shared@example.com";

    public OAuth2UserIsolationTests(PostgresFixture fixture) : base(fixture)
    {
    }


    [SkippableFact]
    public async Task Two_users_with_the_same_cloud_account_each_get_their_own_tokens()
    {
        await ArrangeAsync();
        var first = await _createUserAsync("first");
        var second = await _createUserAsync("second");

        // Without a login, like an installed agent, and with the right one.
        using var anonymous = Api.CreateApiClient();
        await _deliverAsync(anonymous, await _startLoginAsync(second), "token-of-second");

        (await _accessTokenAsync(second)).Should().Be("token-of-second");
        (await _accessTokenAsync(first)).Should().Be("old-token");

        await _deliverAsync(first.Client, await _startLoginAsync(first), "token-of-first");

        (await _accessTokenAsync(first)).Should().Be("token-of-first");
        (await _accessTokenAsync(second)).Should().Be("token-of-second");
    }


    /// <summary>
    /// Somebody starts a login, sends the link to a victim, and the victim's
    /// agent delivers the code. The tokens would be the victim's.
    /// </summary>
    [SkippableFact]
    public async Task A_code_delivered_by_another_user_is_refused_before_it_is_used()
    {
        await ArrangeAsync();
        var attacker = await _createUserAsync("attacker");
        var victim = await _createUserAsync("victim");
        var stateId = await _startLoginAsync(attacker);
        Api.OAuth2Transport = _provider("token-of-victim");

        var response = await victim.Client.GetAsync($"{Callback}?code=code&state={stateId}");

        response.IsSuccessStatusCode.Should().BeFalse();
        Api.OAuth2Transport.Requests.Should().BeEmpty("the code must not be exchanged");
        (await _accessTokenAsync(attacker)).Should().Be("old-token");
        (await _accessTokenAsync(victim)).Should().Be("old-token");
        Api.Hub.Broadcasts.Should().BeEmpty();
    }


    [SkippableFact]
    public async Task A_state_from_before_the_update_is_refused()
    {
        await ArrangeAsync();
        var user = await _createUserAsync("user");
        var stateId = await _startLoginAsync(user);
        await Api.WithContextAsync(context => context.OAuthStates.ExecuteUpdateAsync(
            s => s.SetProperty(state => state.BackerUserId, (string?)null)));
        Api.OAuth2Transport = _provider("token");

        (await user.Client.GetAsync($"{Callback}?code=code&state={stateId}"))
            .IsSuccessStatusCode.Should().BeFalse();
        (await _accessTokenAsync(user)).Should().Be("old-token");
    }


    [SkippableFact]
    public async Task Client_credentials_sent_by_a_client_are_ignored()
    {
        await ArrangeAsync();
        var user = await _createUserAsync("user");

        // What an agent does after refreshing a token: it returns the whole storage.
        var storage = await user.Client.GetFromJsonAsync<Storage>($"/api/hannibal/v1/storages/{user.StorageId}");
        storage!.AccessToken = "refreshed";
        storage.ClientId = "client-id-of-a-client";
        storage.ClientSecret = "secret-of-a-client";
        (await user.Client.PutAsJsonAsync($"/api/hannibal/v1/storages/{user.StorageId}", storage))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var updated = await _storageAsync(user.StorageId);
        updated.AccessToken.Should().Be("refreshed");
        updated.ClientId.Should().Be(BackerApiFactory.OneDriveClientId);
        updated.ClientSecret.Should().Be("old-secret");

        storage.UriSchema = "another";
        var created = await user.Client.PostAsJsonAsync("/api/hannibal/v1/storages", storage);
        var createdId = (await created.Content.ReadFromJsonAsync<CreateStorageResult>())!.Id;
        (await _storageAsync(createdId)).ClientSecret.Should().BeEmpty();
        (await _storageAsync(createdId)).ClientId.Should().BeEmpty();
    }


    [SkippableFact]
    public async Task After_a_restart_connected_storages_carry_the_configured_secret_also_inside_a_job()
    {
        await ArrangeAsync();

        try
        {
            var user = await _createUserAsync("user");
            var foreignId = await _addStorageAsync(user.UserId, "foreign", "client-id-of-another-app");
            await _addReadyJobAsync(user);

            await using var restarted = new BackerApiFactory(Fixture);
            using var client = restarted.CreateApiClient();
            client.DefaultRequestHeaders.Authorization = user.Client.DefaultRequestHeaders.Authorization;

            (await client.GetFromJsonAsync<Storage>($"/api/hannibal/v1/storages/{user.StorageId}"))!
                .ClientSecret.Should().Be(BackerApiFactory.OneDriveClientSecret);

            var acquired = await client.PostAsJsonAsync("/api/hannibal/v1/acquireNextJob",
                new AcquireParams { Owner = "agent", Capabilities = "rclone", Networks = "" });
            using var job = JsonDocument.Parse(await acquired.Content.ReadAsStringAsync());
            job.RootElement.GetProperty("sourceEndpoint").GetProperty("storage").GetProperty("clientSecret")
                .GetString().Should().Be(BackerApiFactory.OneDriveClientSecret);

            (await _storageAsync(foreignId)).ClientSecret.Should().Be(
                "old-secret", "its tokens belong to another client id");
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }


    [SkippableTheory]
    [InlineData(BackerApiFactory.OneDriveClientId, null)]
    [InlineData(BackerApiFactory.OneDriveClientId, " ")]
    [InlineData(BackerApiFactory.OneDriveClientId, "${OAUTH2_ONEDRIVE_CLIENT_SECRET}")]
    [InlineData(null, "new-secret")]
    [InlineData("${OAUTH2_ONEDRIVE_CLIENT_ID}", "new-secret")]
    public async Task A_missing_setting_does_not_destroy_working_secrets(string? clientId, string? clientSecret)
    {
        await ArrangeAsync();
        var user = await _createUserAsync("user");
        var neverConnectedId = await _addStorageAsync(user.UserId, "never-connected", "");
        var options = new OAuthOptions();
        options.Providers["onedrive"] = new OAuthProviderOptions { ClientId = clientId!, ClientSecret = clientSecret! };

        await using var context = Fixture.CreateContext();
        await OAuthClientSecrets.ApplyAsync(context, options, NullLogger.Instance);

        (await _storageAsync(user.StorageId)).ClientSecret.Should().Be("old-secret");
        (await _storageAsync(neverConnectedId)).ClientSecret.Should().Be("old-secret");
    }


    #region Helpers

    private sealed record TestUser(string UserId, HttpClient Client, int StorageId);

    private async Task<TestUser> _createUserAsync(string name)
    {
        var email = UniqueEmail(name);
        var client = await CreateAuthenticatedClientAsync(email, Password);
        var userId = await Api.WithContextAsync(context =>
            context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync());
        return new TestUser(userId, client, await _addStorageAsync(userId, "onedrive", BackerApiFactory.OneDriveClientId));
    }

    private Task<int> _addStorageAsync(string userId, string uriSchema, string clientId) =>
        Api.WithContextAsync(async context =>
        {
            var storage = new Storage
            {
                UserId = userId, Technology = "onedrive", UriSchema = uriSchema, OAuth2Email = SharedEmail,
                ClientId = clientId, ClientSecret = "old-secret", AccessToken = "old-token",
                RefreshToken = "old-refresh-token", IsActive = true
            };
            context.Storages.Add(storage);
            await context.SaveChangesAsync();
            return storage.Id;
        });

    private Task _addReadyJobAsync(TestUser user) => Api.WithContextAsync(async context =>
    {
        var source = new Endpoint { UserId = user.UserId, Name = "src", StorageId = user.StorageId, Path = "/a", IsActive = true };
        var destination = new Endpoint { UserId = user.UserId, Name = "dst", StorageId = user.StorageId, Path = "/b", IsActive = true };
        var now = DateTime.UtcNow;
        context.Jobs.Add(new Job
        {
            UserId = user.UserId, Tag = "job", Operation = Rule.RuleOperation.Copy, Owner = "",
            State = Job.JobState.Ready, StartFrom = now, EndBy = now.AddDays(1), LastReported = now,
            SourceEndpoint = source, DestinationEndpoint = destination,
            FromRule = new Rule
            {
                UserId = user.UserId, Name = "rule", Operation = Rule.RuleOperation.Copy,
                SourceEndpoint = source, DestinationEndpoint = destination
            }
        });
        await context.SaveChangesAsync();
    });

    private async Task<Storage> _storageAsync(int id)
    {
        await using var context = Fixture.CreateContext();
        return await context.Storages.SingleAsync(s => s.Id == id);
    }

    private async Task<string> _accessTokenAsync(TestUser user) => (await _storageAsync(user.StorageId)).AccessToken;

    private async Task<Guid> _startLoginAsync(TestUser user)
    {
        // Building the login link needs the real request factory, no network.
        Api.OAuth2Transport = null;
        (await user.Client.PostAsJsonAsync("/api/hannibal/v1/users/triggerOAuth2", new OAuth2Params
        {
            Provider = "onedrive", UserLogin = SharedEmail, AfterAuthUri = "https://backer.example.com/"
        })).EnsureSuccessStatusCode();

        await using var context = Fixture.CreateContext();
        return await context.OAuthStates
            .Where(s => s.BackerUserId == user.UserId && !s.Used).Select(s => s.Id).SingleAsync();
    }

    private async Task _deliverAsync(HttpClient client, Guid stateId, string accessToken)
    {
        Api.OAuth2Transport = _provider(accessToken);
        var response = await client.GetAsync($"{Callback}?code=code&state={stateId}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonSerializer.Deserialize<ProcessOAuth2Result>(body, JsonSerializerOptions.Web)!.Error.Should().BeNull();
        body.Should().NotContain(accessToken).And.NotContain(BackerApiFactory.OneDriveClientSecret);
    }

    private static StubOAuth2Transport _provider(string accessToken) => new StubOAuth2Transport()
        .RespondTo("/token", HttpStatusCode.OK,
            $$"""{"token_type":"Bearer","expires_in":3600,"access_token":"{{accessToken}}","refresh_token":"new-refresh-token"}""")
        .RespondTo("/me", HttpStatusCode.OK, $$"""{"id":"1","displayName":"Shared","mail":"{{SharedEmail}}"}""");

    #endregion
}
