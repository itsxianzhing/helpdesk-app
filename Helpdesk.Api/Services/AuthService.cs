using BCrypt.Net;
using Helpdesk.Data;
using Helpdesk.Dtos.Auth;
using Helpdesk.Models;
using Helpdesk.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Helpdesk.Services;

public class AuthService
{
    private readonly AppDbContext _context;
    private readonly JwtService _jwtService;
    private readonly RefreshTokenService _refreshTokenService;
    private readonly ILoginRateLimiter _loginRateLimiter;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AuthService(
        AppDbContext context,
        JwtService jwtService,
        RefreshTokenService refreshTokenService,
        ILoginRateLimiter loginRateLimiter,
        IHttpContextAccessor httpContextAccessor)
    {
        _context = context;
        _jwtService = jwtService;
        _refreshTokenService = refreshTokenService;
        _loginRateLimiter = loginRateLimiter;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<AuthResult> Login(
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        var ipAddress =
            _httpContextAccessor.HttpContext?
                .Connection.RemoteIpAddress?
                .ToString();

        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            throw new UnauthorizedException(
                "Unable to determine client IP.");
        }

        var allowed =
            await _loginRateLimiter.IsAllowedAsync(ipAddress);

        if (!allowed)
        {
            throw new TooManyRequestsException(
                "Too many login attempts. Please try again later.");
        }

        var user = await _context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(
                u =>
                    u.Email == request.Email &&
                    u.Status == UserStatus.Active,
                cancellationToken);

        if (user == null)
        {
            await _loginRateLimiter.RecordFailedAttemptAsync(ipAddress);

            throw new UnauthorizedException(
                "Invalid email or password.");
        }

        var validPassword = BCrypt.Net.BCrypt.Verify(
            request.Password,
            user.PasswordHash);

        if (!validPassword)
        {
            await _loginRateLimiter.RecordFailedAttemptAsync(ipAddress);

            throw new UnauthorizedException(
                "Invalid email or password.");
        }

        // Access token
        var accessToken = _jwtService.GenerateToken(user);

        // Refresh token
        var refreshToken = _refreshTokenService.GenerateToken();

        var refreshTokenHash =
            _refreshTokenService.HashToken(refreshToken);

        var refreshTokenExpiresAt =
            _refreshTokenService.GetExpiration();

        var refreshTokenEntity = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = refreshTokenHash,
            ExpiresAt = refreshTokenExpiresAt,
            CreatedAt = DateTime.UtcNow
        };

        _context.RefreshTokens.Add(refreshTokenEntity);

        await _context.SaveChangesAsync(cancellationToken);

        // Login benar-benar berhasil
        await _loginRateLimiter.ResetAsync(ipAddress);

        return new AuthResult
        {
            Response = new AuthResponse
            {
                Token = accessToken,
                Id = user.Id,
                Name = user.Name,
                Email = user.Email,
                Role = user.Role.ToString()
            },
            RefreshToken = refreshToken,
            RefreshTokenExpiresAt = refreshTokenExpiresAt
        };
    }

    public async Task<AuthResult> Refresh(
        string refreshToken,
        CancellationToken cancellationToken)
    {
        var tokenHash = _refreshTokenService.HashToken(refreshToken);

        await using var transaction =
            await _context.Database.BeginTransactionAsync(
                cancellationToken);

        try
        {
            var storedToken = await _context.RefreshTokens
                .AsNoTracking()
                .Include(rt => rt.User)
                .FirstOrDefaultAsync(
                    rt => rt.TokenHash == tokenHash,
                    cancellationToken);

            if (storedToken == null)
                throw new UnauthorizedException("Invalid refresh token.");

            var now = DateTime.UtcNow;

            if (storedToken.RevokedAt.HasValue)
                throw new UnauthorizedException("Refresh token has been revoked.");

            if (storedToken.ExpiresAt <= now)
                throw new UnauthorizedException("Refresh token has expired.");

            if (storedToken.User == null ||
                storedToken.User.Status != UserStatus.Active)
                throw new UnauthorizedException("User is inactive.");

            // ExecuteUpdateAsync is intentionally used instead of the tracked
            // entity. The predicate is the atomic claim: only one request can
            // change an active, unexpired token from null to a revocation time.
            var claimedRows = await _context.RefreshTokens
                .Where(rt =>
                    rt.Id == storedToken.Id &&
                    rt.RevokedAt == null &&
                    rt.ExpiresAt > now)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(
                        rt => rt.RevokedAt,
                        now),
                    cancellationToken);

            if (claimedRows != 1)
                throw new UnauthorizedException("Refresh token is no longer valid.");

            // Generate new tokens only after the old token has been claimed.
            var accessToken = _jwtService.GenerateToken(storedToken.User);

            var newRefreshToken = _refreshTokenService.GenerateToken();
            var newRefreshTokenHash =
                _refreshTokenService.HashToken(newRefreshToken);
            var newRefreshTokenExpiresAt =
                _refreshTokenService.GetExpiration();

            var newRefreshTokenEntity = new RefreshToken
            {
                UserId = storedToken.User.Id,
                TokenHash = newRefreshTokenHash,
                ExpiresAt = newRefreshTokenExpiresAt,
                CreatedAt = DateTime.UtcNow
            };

            _context.RefreshTokens.Add(newRefreshTokenEntity);

            // The claim and replacement are committed together. If this save
            // fails, disposing the uncommitted transaction rolls back the claim.
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new AuthResult
            {
                Response = new AuthResponse
                {
                    Token = accessToken,
                    Id = storedToken.User.Id,
                    Name = storedToken.User.Name,
                    Email = storedToken.User.Email,
                    Role = storedToken.User.Role.ToString()
                },
                RefreshToken = newRefreshToken,
                RefreshTokenExpiresAt = newRefreshTokenExpiresAt
            };
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task Logout(
        string? refreshToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return;

        var tokenHash = _refreshTokenService.HashToken(refreshToken);

        var storedToken = await _context.RefreshTokens
            .FirstOrDefaultAsync(
                rt => rt.TokenHash == tokenHash,
                cancellationToken);

        if (storedToken == null)
            return;

        if (!storedToken.RevokedAt.HasValue)
        {
            storedToken.RevokedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync(cancellationToken);
        }
    }
}
