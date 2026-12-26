using System.Text.Json;
using Hannibal;
using Hannibal.Client;
using Hannibal.Configuration;
using Hannibal.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace WorkerRClone.Services.Providers.OAuth;

/// <summary>
/// Base class for OAuth-based storage providers (Dropbox, OneDrive, Google Drive, etc.)
/// </summary>
public abstract class OAuthStorageProviderBase : StorageProviderBase
{
    protected readonly IOAuth2ClientFactory OAuth2ClientFactory;
    protected readonly IServiceScopeFactory ServiceScopeFactory;

    public override bool RequiresOAuth => true;

    protected OAuthStorageProviderBase(
        ILogger logger,
        IOAuth2ClientFactory oauth2ClientFactory,
        IServiceScopeFactory serviceScopeFactory) 
        : base(logger)
    {
        OAuth2ClientFactory = oauth2ClientFactory;
        ServiceScopeFactory = serviceScopeFactory;
    }

    /// <inheritdoc />
    public override async Task InitializeAsync(StorageState state, CancellationToken cancellationToken)
    {
        state.OAuthClient = OAuth2ClientFactory.CreateOAuth2Client(new Guid(), Technology,
            new OAuthProviderOptions
            {
                ClientId = state.Storage.ClientId,
                ClientSecret = state.Storage.ClientSecret
            });
        await RefreshTokensAsync(state, cancellationToken);
    }

    /// <inheritdoc />
    public override async Task RefreshTokensAsync(StorageState state, CancellationToken cancellationToken)
    {
        var storage = state.Storage;
        
        if (string.IsNullOrWhiteSpace(storage.AccessToken) && 
            string.IsNullOrWhiteSpace(storage.RefreshToken))
        {
            Logger.LogInformation($"{Technology}: Skipping token refresh, no login happened yet.");
            return;
        }

        var oldAccessToken = storage.AccessToken;
        var oldRefreshToken = storage.RefreshToken;
        var oldExpiresAt = storage.ExpiresAt;

        var newAccessToken = await state.OAuthClient!.GetCurrentTokenAsync(
            storage.RefreshToken, false, cancellationToken);

        if (string.IsNullOrEmpty(newAccessToken))
        {
            throw new UnauthorizedAccessException($"No access token found for {Technology}.");
        }

        bool tokensChanged = false;

        if (oldAccessToken != newAccessToken)
        {
            Logger.LogInformation($"Access token refreshed for storage {storage.UriSchema}");
            storage.AccessToken = newAccessToken;
            tokensChanged = true;
        }

        var newRefreshToken = state.OAuthClient.RefreshToken;
        if (!string.IsNullOrEmpty(newRefreshToken) && oldRefreshToken != newRefreshToken)
        {
            Logger.LogInformation($"Refresh token updated for storage {storage.UriSchema}");
            storage.RefreshToken = newRefreshToken;
            tokensChanged = true;
        }

        var newExpiresAt = state.OAuthClient.ExpiresAt;
        if (newExpiresAt != default && storage.ExpiresAt != newExpiresAt)
        {
            storage.ExpiresAt = newExpiresAt;
            tokensChanged = true;
        }

        // Never log token values - only their presence/length and the expiry timestamps.
        Logger.LogDebug(
            "Storage {UriSchema} token refresh: oldRefreshToken present = {OldRefreshTokenPresent} (length {OldRefreshTokenLength}), oldExpiresAt = {OldExpiresAt}, newRefreshToken present = {NewRefreshTokenPresent} (length {NewRefreshTokenLength}), refreshToken rotated = {RefreshTokenRotated}, newExpiresAt = {NewExpiresAt}",
            storage.UriSchema,
            !string.IsNullOrEmpty(oldRefreshToken),
            oldRefreshToken?.Length ?? 0,
            oldExpiresAt,
            !string.IsNullOrEmpty(newRefreshToken),
            newRefreshToken?.Length ?? 0,
            !string.IsNullOrEmpty(newRefreshToken) && oldRefreshToken != newRefreshToken,
            newExpiresAt);

        if (tokensChanged)
        {
            await UpdateStorageInDatabaseAsync(storage, cancellationToken);
        }
    }

    /// <inheritdoc />
    public override async Task<TokenValidationResult> EnsureTokensValidAsync(
        StorageState state, 
        TimeSpan? bufferTime = null,
        CancellationToken cancellationToken = default)
    {
        var storage = state.Storage;
        var buffer = bufferTime ?? TimeSpan.FromMinutes(5);
        
        // If no tokens exist yet, nothing to validate
        if (string.IsNullOrWhiteSpace(storage.AccessToken) && 
            string.IsNullOrWhiteSpace(storage.RefreshToken))
        {
            Logger.LogDebug($"{Technology}: No tokens present, nothing to validate");
            return TokenValidationResult.NotApplicable();
        }
        
        // Check if token is still valid (with buffer time)
        var now = DateTime.UtcNow;
        var expiresAt = storage.ExpiresAt.ToUniversalTime();
        var effectiveExpiry = expiresAt - buffer;
        
        if (now < effectiveExpiry)
        {
            Logger.LogDebug($"{Technology}: Token still valid until {expiresAt} (effective: {effectiveExpiry})");
            return TokenValidationResult.AlreadyValid();
        }
        
        // Token is expired or about to expire, refresh it
        Logger.LogInformation($"{Technology}: Token expired or expiring soon (expires: {expiresAt}), refreshing...");
        
        try
        {
            await RefreshTokensAsync(state, cancellationToken);
            Logger.LogInformation($"{Technology}: Token refreshed successfully, new expiry: {storage.ExpiresAt}");
            return TokenValidationResult.RefreshedSuccessfully();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, $"{Technology}: Failed to refresh token");
            return TokenValidationResult.RefreshFailed(ex.Message);
        }
    }

    /// <summary>
    /// Update storage tokens in the database, and nothing else: the user may have
    /// changed the storage, for instance its name, since we read it.
    /// </summary>
    protected async Task UpdateStorageInDatabaseAsync(Storage storage, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = ServiceScopeFactory.CreateScope();
            var client = scope.ServiceProvider.GetRequiredService<IHannibalServiceClient>();
            var current = await client.GetStorageAsync(storage.Id, cancellationToken);
            current.AccessToken = storage.AccessToken;
            current.RefreshToken = storage.RefreshToken;
            current.ExpiresAt = storage.ExpiresAt;
            await client.UpdateStorageAsync(current.Id, current, cancellationToken);
            Logger.LogInformation($"Updated storage {storage.UriSchema} tokens in database");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to update storage in database");
        }
    }

    /// <summary>
    /// Build the standard OAuth token JSON for rclone
    /// </summary>
    protected string BuildTokenJson(Storage storage)
    {
        var tokenObject = new
        {
            access_token = storage.AccessToken,
            refresh_token = storage.RefreshToken,
            token_type = "bearer",
            expiry = storage.ExpiresAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        };
        return JsonSerializer.Serialize(tokenObject);
    }

    /// <inheritdoc />
    public override ValidationResult Validate(Storage storage)
    {
        var baseResult = base.Validate(storage);
        if (!baseResult.IsValid) return baseResult;

        if (string.IsNullOrWhiteSpace(storage.ClientId))
            return ValidationResult.Failure("ClientId is required for OAuth providers");
        if (string.IsNullOrWhiteSpace(storage.ClientSecret))
            return ValidationResult.Failure("ClientSecret is required for OAuth providers");

        return ValidationResult.Success();
    }
}
