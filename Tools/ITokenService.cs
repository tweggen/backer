using System.Security.Claims;
using Microsoft.AspNetCore.Identity;

namespace Tools;

public interface ITokenService
{
    /// <summary>What a login lasts when nothing else is asked for.</summary>
    static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);

    /// <summary>Nobody gets a login that lasts longer.</summary>
    static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(90);

    string CreateToken(IdentityUser user, TimeSpan lifetime);

    /// <summary>
    /// Whether the account still has the password it had when this login was
    /// issued.
    /// </summary>
    bool IsCurrent(ClaimsPrincipal principal, IdentityUser user);
}