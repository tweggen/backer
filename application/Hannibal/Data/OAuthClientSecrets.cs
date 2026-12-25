using Hannibal.Configuration;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hannibal.Data;

/// <summary>
/// Every storage carries a copy of the OAuth client id and secret it was
/// connected with, because agents and rclone need them to refresh tokens. This
/// brings those copies up to date with the server's configuration, so that a
/// replaced secret reaches storages which are already connected.
/// </summary>
public static class OAuthClientSecrets
{
    public static async Task ApplyAsync(
        HannibalContext context,
        OAuthOptions options,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        foreach (var (technology, provider) in options.Providers)
        {
            var clientId = provider.ClientId?.Trim();
            var clientSecret = provider.ClientSecret?.Trim();

            if (!_isConfigured(clientId) || !_isConfigured(clientSecret))
            {
                logger.LogWarning(
                    "No OAuth client credentials are configured for {Technology}, its storages keep theirs.",
                    technology);
                continue;
            }

            var updated = await context.Storages
                .Where(s => s.ClientId == clientId && s.ClientSecret != clientSecret)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(storage => storage.ClientSecret, clientSecret),
                    cancellationToken);
            if (updated > 0)
            {
                logger.LogInformation(
                    "Gave {Count} {Technology} storage(s) the configured client secret.", updated, technology);
            }

            var foreignIds = await context.Storages
                .Where(s => s.Technology == technology && s.ClientId != "" && s.ClientId != clientId)
                .Select(s => s.Id)
                .ToListAsync(cancellationToken);
            if (foreignIds.Count > 0)
            {
                logger.LogWarning(
                    "Storage(s) {StorageIds} were connected with another {Technology} client id and have to be connected again.",
                    string.Join(", ", foreignIds), technology);
            }
        }
    }


    /// <summary>
    /// appsettings.json contains ${...} placeholders where a deployment has not
    /// supplied a value; writing those would destroy working credentials.
    /// </summary>
    private static bool _isConfigured(string? value)
        => !string.IsNullOrEmpty(value) && !value.Contains("${");
}
