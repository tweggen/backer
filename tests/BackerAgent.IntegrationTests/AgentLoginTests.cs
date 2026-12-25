using System.Net;
using FluentAssertions;
using Hannibal.Client;
using Hannibal.Models;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TestSupport.Agent;
using Tools;
using Xunit;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// Step 2 of plan-multi-user-security.md, the agent's half: whose token it
/// uses, and that it connects and delivers an OAuth2 code only with one.
/// </summary>
public class AgentLoginTests
{
    [Fact]
    public async Task ARefusedLogin_KeepsTheHubConnectionFromBeingMade()
    {
        var login = _login(_identityAnswering(TypedResults.Problem(statusCode: 401)));

        var act = () => login.GetHubTokenAsync();

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }


    /// <summary>
    /// The first login that succeeds decides, also when another one is still
    /// under way. A new password for the same account is used at once.
    /// </summary>
    [Fact]
    public async Task TheFirstAccountThatLogsIn_StaysUntilTheAgentIsRestarted()
    {
        var logins = new List<(string Email, string Password)>();
        var slowLogin = new TaskCompletionSource();
        var identity = Substitute.For<IIdentityApiService>();
        identity.TokenAsync(Arg.Any<LoginRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var request = call.Arg<LoginRequest>();
            logins.Add((request.Email, request.Password));
            if (request.Email == "slow@example.com")
            {
                await slowLogin.Task;
            }

            Results<Ok<AccessTokenResponse>, EmptyHttpResult, ProblemHttpResult> answer = TypedResults.Ok(
                new AccessTokenResponse { AccessToken = "token of " + request.Email, ExpiresIn = 1, RefreshToken = "" });
            return answer;
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var login = _login(identity, configuration);

        Task<string> LoginAsAsync(string email, string password)
        {
            configuration["RCloneService:BackerUsername"] = email;
            configuration["RCloneService:BackerPassword"] = password;
            return login.LoginAsync(CancellationToken.None);
        }

        var slow = LoginAsAsync("slow@example.com", "1");
        (await LoginAsAsync("first@example.com", "2")).Should().Be("token of first@example.com");
        slowLogin.SetResult();
        (await slow).Should().BeEmpty();
        (await LoginAsAsync("other@example.com", "3")).Should().Be("token of first@example.com");
        (await LoginAsAsync("First@example.com", "4")).Should().Be("token of First@example.com");

        logins.Should().Equal(
            ("slow@example.com", "1"), ("first@example.com", "2"),
            ("first@example.com", "2"), ("First@example.com", "4"));
    }


    [Theory]
    [InlineData(true, true, HttpStatusCode.Redirect)]
    [InlineData(true, false, HttpStatusCode.BadRequest)]
    [InlineData(false, true, HttpStatusCode.BadRequest)]
    public async Task AnOAuth2Code_IsDeliveredOnlyAfterALogin(
        bool loginWorks, bool serverAccepts, HttpStatusCode expected)
    {
        var identity = _identityAnswering(loginWorks
            ? TypedResults.Ok(new AccessTokenResponse { AccessToken = "the-token", ExpiresIn = 1, RefreshToken = "" })
            : TypedResults.Problem(statusCode: 401));
        using var agent = await AgentHostFactory.CreateAsync(new AgentHostOptions
        {
            ConfigureServices = services =>
            {
                services.RemoveAll<IIdentityApiService>();
                services.AddSingleton(identity);
            }
        });
        agent.Hannibal
            .ProcessOAuth2ResultAsync(Arg.Any<HttpRequest>(), Arg.Any<string?>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(serverAccepts ? new ProcessOAuth2Result { AfterAuthUri = "https://backer.example.com/" } : null!);
        using var client = agent.CreateClient(new()
        {
            BaseAddress = new Uri("http://localhost:53682"), AllowAutoRedirect = false
        });

        var response = await client.GetAsync("/?code=the-code&state=the-state");

        response.StatusCode.Should().Be(expected);
        await agent.Hannibal.Received(loginWorks ? 1 : 0).ProcessOAuth2ResultAsync(
            Arg.Any<HttpRequest>(), "the-code", "the-state", null, null, Arg.Any<CancellationToken>());
        if (loginWorks)
        {
            (await agent.Services.GetRequiredService<IStaticTokenProvider>().GetToken()).Should().Be("the-token");
        }
    }


    private static IIdentityApiService _identityAnswering(
        Results<Ok<AccessTokenResponse>, EmptyHttpResult, ProblemHttpResult> answer)
    {
        var identity = Substitute.For<IIdentityApiService>();
        identity.TokenAsync(Arg.Any<LoginRequest>(), Arg.Any<CancellationToken>()).Returns(answer);
        return identity;
    }


    private static AgentLogin _login(IIdentityApiService identity) => _login(
        identity,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RCloneService:BackerUsername"] = "user@example.com",
            ["RCloneService:BackerPassword"] = "password"
        }).Build());


    private static AgentLogin _login(IIdentityApiService identity, IConfiguration configuration) => new(
        configuration,
        new ServiceCollection().AddSingleton(identity).BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>(),
        new ConstantTokenProvider(null!),
        NullLogger<AgentLogin>.Instance);
}
