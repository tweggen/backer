using Hannibal.Client;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Http.HttpResults;
using Tools;
using WorkerRClone.Configuration;

namespace BackerAgent;

/// <summary>
/// The agent's login at the Backer server. The API client, the hub connection
/// and the OAuth2 callback share it, so that all of them act as one account.
/// The first account that logs in stays until the agent is restarted: rclone
/// runs with that account's storages, and another account's jobs must not
/// reach them.
/// </summary>
public class AgentLogin
{
    private readonly IConfiguration _configuration;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IStaticTokenProvider _tokenProvider;
    private readonly ILogger<AgentLogin> _logger;

    private readonly object _lo = new();
    private (string Username, string Password)? _account;
    private (string Username, string Password)? _refusedAccount;

    public AgentLogin(
        IConfiguration configuration,
        IServiceScopeFactory serviceScopeFactory,
        IStaticTokenProvider tokenProvider,
        ILogger<AgentLogin> logger)
    {
        _configuration = configuration;
        _serviceScopeFactory = serviceScopeFactory;
        _tokenProvider = tokenProvider;
        _logger = logger;
    }


    /// <summary>
    /// Logs in and keeps the token for the calls that follow. Returns an empty
    /// string when no account is configured or the server refuses it.
    /// </summary>
    public async Task<string> LoginAsync(CancellationToken cancellationToken)
    {
        var options = new RCloneServiceOptions();
        _configuration.GetSection("RCloneService").Bind(options);
        if (string.IsNullOrWhiteSpace(options.BackerUsername)
            || string.IsNullOrWhiteSpace(options.BackerPassword))
        {
            return "";
        }

        var account = (Username: options.BackerUsername, Password: options.BackerPassword);
        lock (_lo)
        {
            if (_account is { } current && !_isSameUser(current.Username, account.Username))
            {
                _logger.LogWarning("Another Backer account is configured. Restart the agent to use it.");
                account = current;
            }
        }

        using var scope = _serviceScopeFactory.CreateScope();
        var identityApiService = scope.ServiceProvider.GetRequiredService<IIdentityApiService>();
        var loginRes = await identityApiService.TokenAsync(
            new() { Email = account.Username, Password = account.Password },
            cancellationToken);

        if (loginRes.Result is not Ok<AccessTokenResponse> okResult)
        {
            if (loginRes.Result is ProblemHttpResult { StatusCode: StatusCodes.Status401Unauthorized })
            {
                _warnOfRefusal(account);
            }

            return "";
        }

        var token = okResult.Value!.AccessToken;
        lock (_lo)
        {
            if (_account is { } current && !_isSameUser(current.Username, account.Username))
            {
                // Another account logged in while this login was under way.
                return "";
            }

            _account = account;
            _refusedAccount = null;
            _tokenProvider.SetToken(token);
        }

        return token;
    }


    /// <summary>Once for each password: the agent tries again all the time.</summary>
    private void _warnOfRefusal((string Username, string Password) account)
    {
        lock (_lo)
        {
            if (_refusedAccount == account)
            {
                return;
            }

            _refusedAccount = account;
        }

        _logger.LogWarning(
            "The Backer server refuses the stored user name or password. "
            + "No backups run until the right ones are entered in YourBacker.");
    }


    private static bool _isSameUser(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);


    /// <summary>
    /// The token for a connection to the hub. Throws when the login fails, so
    /// that the connection is not made without one.
    /// </summary>
    public async Task<string?> GetHubTokenAsync()
    {
        var token = await LoginAsync(CancellationToken.None);
        if (string.IsNullOrEmpty(token))
        {
            throw new UnauthorizedAccessException("Not logged in at the Backer server.");
        }

        return token;
    }


    /// <summary>
    /// Whether the agent has logged in as somebody else and needs a restart
    /// before it uses this account.
    /// </summary>
    public bool NeedsRestartFor(string username)
    {
        lock (_lo)
        {
            return _account is { } current && !_isSameUser(current.Username, username);
        }
    }
}
