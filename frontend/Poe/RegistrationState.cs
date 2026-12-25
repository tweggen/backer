using Hannibal.Client;

namespace Poe;

/// <summary>
/// Whether the Api currently lets people sign up. Only decides what the public
/// pages offer; the Api enforces it.
/// </summary>
public class RegistrationState
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(3);

    private readonly IIdentityApiService _identityApiService;
    private readonly ILogger<RegistrationState> _logger;

    public RegistrationState(IIdentityApiService identityApiService, ILogger<RegistrationState> logger)
    {
        _identityApiService = identityApiService;
        _logger = logger;
    }

    public async Task<bool> IsEnabledAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(_timeout);
            return await _identityApiService.IsRegistrationEnabledAsync(cts.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            // The landing and login pages have to render while the Api is down.
            _logger.LogWarning("Unable to ask the Api whether signing up is possible: {Message}", e.Message);
            return false;
        }
    }
}
