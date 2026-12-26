using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Tools;

public class TokenService : ITokenService
{
    private const string SecurityStampClaim = "stamp";

    private readonly IConfiguration _configuration;
    private readonly UserManager<IdentityUser> _userManager;
    private readonly ILogger<TokenService> _logger;


    public TokenService(
        IConfiguration configuration,
        ILogger<TokenService> logger,
        UserManager<IdentityUser> userManager)
    {
        _configuration = configuration;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Identity changes the security stamp of an account with its password. Only
    /// a hash goes into the token, because everybody who has the token can read
    /// it, and Identity derives codes for resetting a password from the stamp.
    /// </summary>
    private static string _hashOfSecurityStamp(IdentityUser user) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(user.SecurityStamp ?? "")));


    public bool IsCurrent(ClaimsPrincipal principal, IdentityUser user) =>
        principal.FindFirstValue(SecurityStampClaim) == _hashOfSecurityStamp(user);


    public string CreateToken(IdentityUser user, TimeSpan lifetime)
    {
        var claims = new List<Claim>
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id),
            new Claim(JwtRegisteredClaimNames.Email, user.Email ?? ""),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Name, user.UserName ?? ""),
            new Claim(SecurityStampClaim, _hashOfSecurityStamp(user))
        };

        try
        {
            var roles = _userManager.GetRolesAsync(user).Result;
            claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        }
        catch (Exception e)
        {
            _logger.LogTrace("Unable to read roles for user: {e}");
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_configuration["Jwt:Key"]!));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _configuration["Jwt:Issuer"],
            audience: _configuration["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.Add(lifetime),
            signingCredentials: creds
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}