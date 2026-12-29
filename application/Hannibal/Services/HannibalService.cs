using System.Collections.Generic;
using System.Security.Claims;
using System.Collections.Specialized;
using System.Security.Cryptography;
using Hannibal.Configuration;
using Hannibal.Data;
using Hannibal.Models;
using Hannibal.Services.Scheduling;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OAuth2.Client;
using Endpoint = Hannibal.Models.Endpoint;

namespace Hannibal.Services;


public partial class HannibalService : IHannibalService
{
    private readonly HannibalContext _context;
    private readonly ILogger<HannibalService> _logger;
    private readonly HannibalServiceOptions _options;
    private readonly OAuthOptions _oauthOptions;
    private readonly IHubContext<HannibalHub> _hannibalHub;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ISchedulerEventPublisher _schedulerEventPublisher;
    
    private IdentityUser? _currentUser = null;
    
    private readonly UserManager<IdentityUser> _userManager;
    private readonly IOAuthStateService _oauthStateService;

    private readonly IServiceProvider _serviceProvider;

    private readonly IOAuth2ClientFactory _oAuth2ClientFactory;

    public HannibalService(
        HannibalContext context,
        ILogger<HannibalService> logger,
        IOptions<HannibalServiceOptions> options,
        IOptions<OAuthOptions> oauthOptions,
        IHubContext<HannibalHub> hannibalHub,
        UserManager<IdentityUser> userManager,
        IOAuthStateService oauthStateService,
        IHttpContextAccessor httpContextAccessor,
        IServiceProvider serviceProvider,
        IOAuth2ClientFactory oAuth2ClientFactory,
        ISchedulerEventPublisher? schedulerEventPublisher = null)
    {
        _context = context;
        _logger = logger;
        _options = options.Value;
        _oauthOptions = oauthOptions.Value;
        _hannibalHub = hannibalHub;
        _userManager = userManager;
        _oauthStateService = oauthStateService;
        _httpContextAccessor = httpContextAccessor;
        _serviceProvider = serviceProvider;
        _oAuth2ClientFactory = oAuth2ClientFactory;
        _schedulerEventPublisher = schedulerEventPublisher ?? new NullSchedulerEventPublisher();
    }


    public async Task<IdentityUser?> GetUserAsync(int id, CancellationToken cancellationToken)
    {
        if (-1 != id)
        {
            throw new UnauthorizedAccessException("Access to different users notz permitted.");
        }
        var userClaims = _httpContextAccessor.HttpContext?.User;
        if (null != userClaims)
        {
            _currentUser = await _userManager.GetUserAsync(userClaims);
        }
        else
        {
            _currentUser = null;
        }

        return _currentUser;
    }


    public async Task<TriggerOAuth2Result> TriggerOAuth2Async(
        OAuth2Params authParams, CancellationToken cancellationToken)
    {
        await _obtainUser();
        
        if (!_oauthOptions.Providers.TryGetValue(authParams.Provider, out var provider))
        {
            throw new KeyNotFoundException($"provider {authParams.Provider} not found");
        }
        
        var stateId = await _oauthStateService.CreateAsync( 
            backerUserId: _currentUser!.Id,
            userId: authParams.UserLogin, 
            provider: authParams.Provider, 
            returnUrl: authParams.AfterAuthUri, 
            cancellationToken );

        OAuth2.Client.OAuth2Client? oauth2Client = _oAuth2ClientFactory.CreateOAuth2Client(
            stateId,
            authParams.Provider);
        
        return new()
        {
            RedirectUrl = await oauth2Client.GetLoginLinkUriAsync(
                stateId.ToString(),
                cancellationToken)
        };
    }



    public async Task<ProcessOAuth2Result> ProcessOAuth2ResultAsync(
        HttpRequest httpRequest,
        string? code,
        string? state,
        string? error,
        string? errorDescription,
        CancellationToken cancellationToken)
    {

        if (error != null)
        {
            string? errorString = httpRequest.Query["error"];
            /*
             * This was not successful. Display the error.
             */
            return new ProcessOAuth2Result()
            {
                Error = httpRequest.Query["error"],
                ErrorDescription = httpRequest.Query["error_description"]
            };
        }
        else
        {
            /*
             * This was successful. Read the user info and the tokens.
             */
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new UnauthorizedAccessException("No temporary code returned.");
            }
            if (string.IsNullOrWhiteSpace(state))
            {
                throw new UnauthorizedAccessException("No state returned.");
            }
            OAuthState? stateEntry = null;
            stateEntry = await _oauthStateService.ValidateAsync(
                new Guid(state), null, cancellationToken);
            if (null == stateEntry)
            {
                throw new UnauthorizedAccessException("State not found");
            }

            if (null == stateEntry.Provider)
            {
                throw new UnauthorizedAccessException("Provider not found");
            }
            var callbackProvider = stateEntry.Provider;

            /*
             * The state says for whom the tokens are. Whoever delivers the code
             * with a login of its own has to be that user: otherwise somebody
             * could start a login, send the link to somebody else, and receive
             * the tokens of the person who followed it. Agents installed before
             * this check deliver without a login and are still accepted.
             */
            if (null == stateEntry.BackerUserId)
            {
                throw new UnauthorizedAccessException("The state does not name a user.");
            }

            var callerId = _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (null != callerId && callerId != stateEntry.BackerUserId)
            {
                throw new UnauthorizedAccessException("The login was started by a different user.");
            }
            
            var oauth2Client = _oAuth2ClientFactory.CreateOAuth2Client(stateEntry.Id, stateEntry.Provider);
            try
            {
                var userInfo = await oauth2Client.GetUserInfoAsync(
                    new NameValueCollection()
                    {
                        { "code", code },
                        { "state", state }
                    });

                var stateId = new Guid(oauth2Client.State); 
                
                if (!string.IsNullOrWhiteSpace(userInfo.Email) && userInfo.Email != stateEntry.UserId)
                {
                    throw new UnauthorizedAccessException("User id mismatch");
                }
                
                await _oauthStateService.MarkUsedAsync(stateId, cancellationToken);
                
                /*
                 * Now that this was successful, store AccessToken and RefreshToken
                 * with the Storage object in question.
                 */
                
                Storage sto = await _storagesOf(stateEntry.BackerUserId).FirstAsync(s =>
                        s.Technology == stateEntry.Provider && s.OAuth2Email == stateEntry.UserId,
                    cancellationToken);

                var accessToken = oauth2Client.AccessToken ?? "";
                var refreshToken = oauth2Client.RefreshToken ?? "";
                var clientId = oauth2Client.Configuration.ClientId ?? "";
                var clientSecret = oauth2Client.Configuration.ClientSecret ?? "";
                sto.AccessToken = accessToken;
                sto.RefreshToken = refreshToken;
                sto.ClientId = clientId;
                sto.ClientSecret = clientSecret;
                sto.ExpiresAt = oauth2Client.ExpiresAt.ToUniversalTime();
                
                await _updateStorageAsync(stateEntry.BackerUserId, sto.Id, sto, cancellationToken);

                return new ProcessOAuth2Result()
                {
                    AfterAuthUri = stateEntry.ReturnUrl
                };
            }
            catch(Exception ex)
            {
                /*
                 * The code for token exchange or the subsequent user info read failed.
                 * Log it with enough context to be able to tell apart e.g. an invalid_client
                 * (expired client secret) from a malformed user info response.
                 */
                _logger.LogError(ex,
                    "Unable to process OAuth2 result for provider {Provider}, state {StateId}, user {UserId}: {Message}",
                    callbackProvider, stateEntry.Id, stateEntry.UserId, ex.Message);

                return new ProcessOAuth2Result()
                {
                    Error = $"Unable to read user info: {ex.Message}",
                    ErrorDescription = $"Exception: {ex}",
                    AfterAuthUri = stateEntry?.ReturnUrl
                };
            }
                
        }
    }

    
    private async Task _obtainUser()
    {
        var userClaims = _httpContextAccessor.HttpContext?.User;
        if (null != userClaims)
        {
            _currentUser = await _userManager.GetUserAsync(userClaims);
        }

        if (null == _currentUser)
        {
            throw new UnauthorizedAccessException("User not found");
        }
    }


    /*
     * The only way to read what users own. The user id is an argument, not
     * taken from _currentUser, because the OAuth2 callback acts for the user
     * who started the login. A global query filter in the context would also
     * hit the scheduler, which has no user, and need a bypass there.
     */
    private IQueryable<Storage> _storagesOf(string userId)
        => _context.Storages.Where(s => s.UserId == userId);

    private IQueryable<Computer> _computersOf(string userId)
        => _context.Computers.Where(c => c.UserId == userId);

    private IQueryable<Endpoint> _endpointsOf(string userId)
        => _context.Endpoints.Where(e => e.UserId == userId);

    private IQueryable<Rule> _rulesOf(string userId)
        => _context.Rules.Where(r => r.UserId == userId);

    private IQueryable<RuleState> _ruleStatesOf(string userId)
        => _context.RuleStates.Where(rs => rs.Rule.UserId == userId);

    private IQueryable<Job> _jobsOf(string userId)
        => _context.Jobs.Where(j => j.UserId == userId);
    
    
    public async Task<ShutdownResult> ShutdownAsync(CancellationToken cancellationTokens)
    {
        return new ShutdownResult() { ErrorCode = 0 };
    }
}

