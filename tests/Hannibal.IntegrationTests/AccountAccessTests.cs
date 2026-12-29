using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Api;
using FluentAssertions;
using Hannibal.Data;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Tools;
using Endpoint = Hannibal.Models.Endpoint;

namespace Hannibal.IntegrationTests;

/// <summary>
/// Step 1 of plan-multi-user-security.md: what somebody without an account, or
/// with somebody else's, must not be able to do.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AccountAccessTests : ApiIntegrationTestBase
{
    private const string Password = "Passw0rd!";
    private const string DeleteUserRoute = "/api/authb/v1/deleteUser?userId=";
    private const string RegistrationRoute = "/api/authb/v1/registration";

    public AccountAccessTests(PostgresFixture fixture) : base(fixture)
    {
    }


    #region Signing key

    [Theory]
    [InlineData(null, "No JWT signing key")]
    [InlineData("", "No JWT signing key")]
    [InlineData("   ", "No JWT signing key")]
    [InlineData("only-thirty-one-characters-long", "shorter than 32 bytes")]
    public void An_unusable_signing_key_is_refused(string? key, string reason)
    {
        var act = () => JwtKeyValidator.Validate(key);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*Jwt:Key*Jwt__Key*");
    }


    [Fact]
    public void The_published_signing_key_is_refused_by_its_hash()
    {
        const string key = "stands-in-for-the-published-key-0123456789";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

        var refused = () => JwtKeyValidator.Validate(key, hash);
        var accepted = () => JwtKeyValidator.Validate(key);

        refused.Should().Throw<InvalidOperationException>().WithMessage("*published*Jwt:Key*");
        accepted.Should().NotThrow();
        JwtKeyValidator.PublishedKeyHash.Should().MatchRegex("^[0-9A-F]{64}$");
    }


    [SkippableFact]
    public void The_Api_does_not_start_without_a_signing_key()
    {
        Fixture.SkipIfUnavailable();

        using var api = new BackerApiFactory(
            Fixture, configuration: new Dictionary<string, string?> { ["Jwt:Key"] = null });

        var act = () => api.Services;

        act.Should().Throw<InvalidOperationException>().WithMessage("*No JWT signing key*");
    }


    [SkippableFact]
    public async Task A_token_signed_with_another_key_is_rejected()
    {
        await ArrangeAsync();

        var email = UniqueEmail("forged");
        await Api.RegisterAndGetTokenAsync(email, Password);
        var userId = await _userIdAsync(email);

        using var client = _clientWith(_forgeToken(userId, email));

        (await client.GetAsync("/api/hannibal/v1/storages"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.DeleteAsync(DeleteUserRoute + userId))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _userIdAsync(email)).Should().Be(userId);
    }


    /// <summary>
    /// Replacing the key invalidates the token every running agent holds. The
    /// handler the agent uses has to get a new one by itself.
    /// </summary>
    [SkippableFact]
    public async Task An_agent_holding_a_token_of_the_old_key_logs_in_again()
    {
        await ArrangeAsync();

        var email = UniqueEmail("relogin");
        var validToken = await Api.RegisterAndGetTokenAsync(email, Password);
        var tokenProvider = new ConstantTokenProvider(null!);
        tokenProvider.SetToken(_forgeToken(await _userIdAsync(email), email));

        var logins = 0;
        using var client = new HttpClient(new AutoAuthHandler(
            Api.Services, tokenProvider, (_, _) =>
            {
                logins++;
                return Task.FromResult(validToken);
            })
        {
            InnerHandler = Api.Server.CreateHandler()
        });
        client.BaseAddress = new Uri("https://localhost");

        (await client.GetAsync("/api/hannibal/v1/storages")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/hannibal/v1/storages")).StatusCode.Should().Be(HttpStatusCode.OK);
        logins.Should().Be(1, "the new token has to be kept");
    }

    #endregion


    #region Deleting

    [SkippableFact]
    public async Task Deleting_needs_a_login()
    {
        await ArrangeAsync();

        var email = UniqueEmail("anonymous-delete");
        await Api.RegisterAndGetTokenAsync(email, Password);
        var userId = await _userIdAsync(email);
        using var anonymous = Api.CreateApiClient();

        (await anonymous.DeleteAsync(DeleteUserRoute + userId))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.DeleteAsync("/api/hannibal/v1/jobs"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await _userIdAsync(email)).Should().Be(userId);
    }


    [SkippableFact]
    public async Task Another_users_account_is_not_found_and_stays()
    {
        await ArrangeAsync();

        try
        {
            var victimEmail = UniqueEmail("victim");
            await Api.RegisterAndGetTokenAsync(victimEmail, Password);
            var victimId = await _userIdAsync(victimEmail);
            await _seedAsync(victimId);

            var callerEmail = UniqueEmail("caller");
            using var caller = await CreateAuthenticatedClientAsync(callerEmail, Password);

            (await caller.DeleteAsync(DeleteUserRoute + victimId))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await caller.DeleteAsync(DeleteUserRoute + "no-such-user"))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);

            (await _userIdAsync(victimEmail)).Should().Be(victimId);
            (await _userIdAsync(callerEmail)).Should().NotBeNull();
            (await _countRowsAsync(victimId)).Should().Be(_seededRows);
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }


    [SkippableFact]
    public async Task Deleting_the_own_account_removes_all_its_data_and_nobody_elses()
    {
        await ArrangeAsync();

        try
        {
            var email = UniqueEmail("leaving");
            using var client = await CreateAuthenticatedClientAsync(email, Password);
            var userId = (await _userIdAsync(email))!;
            await _seedAsync(userId);

            var otherEmail = UniqueEmail("staying");
            await Api.RegisterAndGetTokenAsync(otherEmail, Password);
            var otherId = (await _userIdAsync(otherEmail))!;
            await _seedAsync(otherId);

            (await client.DeleteAsync(DeleteUserRoute + userId))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            (await _userIdAsync(email)).Should().BeNull();
            (await _countRowsAsync(userId)).Should().Be(0);

            (await _userIdAsync(otherEmail)).Should().Be(otherId);
            (await _countRowsAsync(otherId)).Should().Be(_seededRows);

            (await client.DeleteAsync(DeleteUserRoute + userId))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the user of the token is gone");
        }
        finally
        {
            await Fixture.ResetAsync();
        }
    }

    #endregion


    #region Registration

    [SkippableFact]
    public async Task Registration_is_closed_unless_it_is_enabled()
    {
        await ArrangeAsync();

        using var api = new BackerApiFactory(
            Fixture, configuration: new Dictionary<string, string?> { ["Registration:Enabled"] = null });
        using var client = api.CreateApiClient();
        var email = UniqueEmail("uninvited");

        foreach (var path in new[]
                 {
                     "/api/auth/v1/register", "/API/Auth/V1/REGISTER", "/api/auth/v1/register/",
                     "/api/auth/v1/%72egister", "/api/auth/v1/register?x=1"
                 })
        {
            (await client.PostAsJsonAsync(path, new { email, password = Password }))
                .StatusCode.Should().Be(HttpStatusCode.NotFound, "of {0}", path);
        }

        (await _userIdAsync(email)).Should().BeNull();
        (await client.GetFromJsonAsync<RegistrationStatus>(RegistrationRoute))!.Enabled.Should().BeFalse();

        // The neighbouring Identity routes still answer.
        (await client.PostAsJsonAsync("/api/auth/v1/login", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }


    [SkippableFact]
    public async Task Registration_works_while_it_is_enabled()
    {
        await ArrangeAsync();

        using var client = Api.CreateApiClient();
        var email = UniqueEmail("invited");

        (await client.PostAsJsonAsync("/api/auth/v1/register", new { email, password = Password }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await _userIdAsync(email)).Should().NotBeNull();
        (await client.GetFromJsonAsync<RegistrationStatus>(RegistrationRoute))!.Enabled.Should().BeTrue();
    }

    #endregion


    private HttpClient _clientWith(string token)
    {
        var client = Api.CreateApiClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }


    /// <summary>A token that is right in every respect but the key.</summary>
    private static string _forgeToken(string? userId, string email) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: BackerApiFactory.JwtIssuer,
            audience: BackerApiFactory.JwtAudience,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId!),
                new Claim(JwtRegisteredClaimNames.Email, email)
            ],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey("some-other-signing-key-0123456789-0123456789"u8.ToArray()),
                SecurityAlgorithms.HmacSha256)));


    private Task<string?> _userIdAsync(string email) => Api.WithContextAsync(context =>
        context.Users.Where(u => u.Email == email).Select(u => u.Id).SingleOrDefaultAsync());


    /// <summary>2 storages, 2 endpoints, 1 rule, 1 job, 1 rule state, 1 OAuth state, 1 computer.</summary>
    private const int _seededRows = 9;

    private Task _seedAsync(string? userId) => Api.WithContextAsync(async context =>
    {
        var source = new Storage { UserId = userId!, Technology = "onedrive", UriSchema = "src", RefreshToken = "secret", IsActive = true };
        var destination = new Storage { UserId = userId!, Technology = "local", UriSchema = "dst", Password = "secret", ComputerId = "pc", IsActive = true };
        context.Computers.Add(new Computer { UserId = userId!, Id = "pc", Name = "Desk", LastSeen = DateTime.UtcNow });
        var sourceEndpoint = new Endpoint { Name = "src", UserId = userId!, Storage = source, Path = "/a", IsActive = true };
        var destinationEndpoint = new Endpoint { Name = "dst", UserId = userId!, Storage = destination, Path = "/b", IsActive = true };
        var rule = new Rule
        {
            Name = "rule", Comment = "", UserId = userId!, Operation = Rule.RuleOperation.Copy,
            SourceEndpoint = sourceEndpoint, DestinationEndpoint = destinationEndpoint
        };
        var now = DateTime.UtcNow;
        var job = new Job
        {
            UserId = userId!, Tag = "job", Operation = Rule.RuleOperation.Copy, FromRule = rule, Owner = "",
            State = Job.JobState.Ready, StartFrom = now, EndBy = now.AddDays(1), LastReported = now,
            SourceEndpoint = sourceEndpoint, DestinationEndpoint = destinationEndpoint
        };
        context.RuleStates.Add(new RuleState { Rule = rule, RecentJob = job, ExpiredAfter = now });
        context.OAuthStates.Add(new OAuthState
        {
            BackerUserId = userId, UserId = "cloud@example.com", Provider = "onedrive", ReturnUrl = "https://x"
        });
        await context.SaveChangesAsync();
    });


    private Task<int> _countRowsAsync(string? userId) => Api.WithContextAsync(async context =>
        await context.Storages.CountAsync(s => s.UserId == userId)
        + await context.Computers.CountAsync(c => c.UserId == userId)
        + await context.Endpoints.CountAsync(e => e.UserId == userId)
        + await context.Rules.CountAsync(r => r.UserId == userId)
        + await context.Jobs.CountAsync(j => j.UserId == userId)
        + await context.RuleStates.CountAsync(rs => rs.Rule.UserId == userId)
        + await context.OAuthStates.CountAsync(s => s.BackerUserId == userId));
}
