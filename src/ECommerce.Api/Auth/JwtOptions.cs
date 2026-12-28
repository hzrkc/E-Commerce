using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace ECommerce.Api.Auth;

public sealed class JwtOptions
{
    /// <summary>Has no default on purpose: the API does not start without it.</summary>
    [Required, MinLength(32)]
    public string SecretKey { get; init; } = string.Empty;

    [Required]
    public string Issuer { get; init; } = string.Empty;

    [Required]
    public string Audience { get; init; } = string.Empty;

    [Range(1, 24 * 60)]
    public int LifetimeMinutes { get; init; }

    public SymmetricSecurityKey SigningKey => new(Encoding.UTF8.GetBytes(SecretKey));
}
