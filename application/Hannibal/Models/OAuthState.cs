namespace Hannibal.Models;

public class OAuthState
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// The Backer user who started the login. Null only in rows from before the
    /// column existed, which are refused.
    /// </summary>
    public string? BackerUserId { get; set; }

    /// <summary>The email of the cloud account, not a Backer user.</summary>
    public string UserId { get; set; } = default!;
    public string Provider { get; set; } = default!;
    public string ReturnUrl { get; set; } = default!;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public bool Used { get; set; } = false;
}