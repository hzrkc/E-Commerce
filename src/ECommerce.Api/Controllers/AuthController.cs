using System.Text;
using ECommerce.Api.Auth;
using ECommerce.Core.Entities;
using ECommerce.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ECommerce.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(ApplicationDbContext db, TokenService tokens) : ControllerBase
{
    // Checked when the username is unknown, so both failures take the same time.
    private static readonly string UnknownUserHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString());

    [HttpPost("register")]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken ct)
    {
        if (!FitsBCrypt(request.Password))
        {
            ModelState.AddModelError(nameof(request.Password), "The password must be at most 72 bytes.");
            return ValidationProblem();
        }

        db.Users.Add(new User
        {
            Username = request.Username,
            Email = request.Email.ToLowerInvariant(),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password)
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problem("The username or email is already in use.", statusCode: StatusCodes.Status409Conflict);
        }

        return Created();
    }

    [HttpPost("login")]
    public async Task<ActionResult<LoginResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Username == request.Username, ct);
        var passwordMatches = FitsBCrypt(request.Password) & BCrypt.Net.BCrypt.Verify(request.Password, user?.PasswordHash ?? UnknownUserHash);
        if (user is not { IsActive: true } || !passwordMatches)
        {
            return Problem("The username or password is wrong.", statusCode: StatusCodes.Status401Unauthorized);
        }

        user.LastLoginAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var (token, expiresAt) = tokens.Create(user);
        return new LoginResponse(token, expiresAt);
    }

    // BCrypt ignores everything after 72 bytes, so a longer password is refused instead of being cut silently.
    private static bool FitsBCrypt(string password) => Encoding.UTF8.GetByteCount(password) <= 72;
}
