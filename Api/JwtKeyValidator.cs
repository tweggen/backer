using System.Security.Cryptography;
using System.Text;

namespace Api;

/// <summary>
/// Refuses to run the Api on a signing key that would let anybody else sign
/// tokens (plan-multi-user-security.md, step 1).
/// </summary>
public static class JwtKeyValidator
{
    public const int MinimumKeyBytes = 32;

    /// <summary>
    /// SHA-256 of the key that was committed to the public repository until
    /// December 2026. Only the hash is kept, so the check does not publish the
    /// key once more.
    /// </summary>
    public const string PublishedKeyHash =
        "9720A9E80A6B3B7953194330485C0946CE391D51282BA464B2F88B42183587A7";

    public static void Validate(string? key, string rejectedKeyHash = PublishedKeyHash)
    {
        const string howToFix =
            "Set Jwt:Key (environment variable Jwt__Key, or a user secret for local development) "
            + "to a new random value, e.g. the output of \"openssl rand -base64 48\".";

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException($"No JWT signing key is configured. {howToFix}");
        }

        var bytes = Encoding.UTF8.GetBytes(key);
        if (bytes.Length < MinimumKeyBytes)
        {
            throw new InvalidOperationException(
                $"The JWT signing key is shorter than {MinimumKeyBytes} bytes. {howToFix}");
        }

        if (Convert.ToHexString(SHA256.HashData(bytes)) == rejectedKeyHash)
        {
            throw new InvalidOperationException(
                $"The JWT signing key is the one published in the source repository. {howToFix}");
        }
    }
}
