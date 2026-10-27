using Helpdesk.Controllers;
using Helpdesk.Data;
using Helpdesk.Models;
using Helpdesk.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Helpdesk.Api.Tests;

[Collection("PostgreSQL")]
public sealed class AuthControllerCsrfTests : IAsyncLifetime
{
    private readonly PostgreSqlFixture _fixture;

    public AuthControllerCsrfTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (_fixture.IsConfigured)
            await _fixture.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [PostgreSqlFact]
    public async Task Refresh_with_allowed_origin_rotates_token()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var httpContext = CreateHttpContext("https://helpdesk.tansys.my.id", plaintextToken);

        var result = await CreateController(httpContext).Refresh(CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        await using var verificationContext = _fixture.CreateContext();
        var tokens = await verificationContext.RefreshTokens
            .Where(token => token.UserId == user.Id)
            .ToListAsync();
        Assert.Equal(2, tokens.Count);
        Assert.Single(tokens, token => token.RevokedAt.HasValue);
    }

    [PostgreSqlFact]
    public async Task Refresh_with_untrusted_origin_returns_403_without_mutating_token()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var httpContext = CreateHttpContext("https://evil.example", plaintextToken);

        var result = await CreateController(httpContext).Refresh(CancellationToken.None);

        Assert.Equal(403, ((ObjectResult)result).StatusCode);
        await AssertTokenIsUnchanged(user.Id);
    }

    [PostgreSqlFact]
    public async Task Refresh_without_origin_returns_403_without_mutating_token()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var httpContext = CreateHttpContext(null, plaintextToken);

        var result = await CreateController(httpContext).Refresh(CancellationToken.None);

        Assert.Equal(403, ((ObjectResult)result).StatusCode);
        await AssertTokenIsUnchanged(user.Id);
    }

    [PostgreSqlFact]
    public async Task Logout_with_untrusted_origin_returns_403_without_revoking_or_deleting_cookie()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var httpContext = CreateHttpContext("https://evil.example", plaintextToken);

        var result = await CreateController(httpContext).Logout(CancellationToken.None);

        Assert.Equal(403, ((ObjectResult)result).StatusCode);
        Assert.False(httpContext.Response.Headers.ContainsKey("Set-Cookie"));
        await AssertTokenIsUnchanged(user.Id);
    }

    [PostgreSqlFact]
    public async Task Logout_with_allowed_origin_revokes_token_and_deletes_cookie()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var httpContext = CreateHttpContext("https://helpdesk.tansys.my.id", plaintextToken);

        var result = await CreateController(httpContext).Logout(CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Contains(
            "refreshToken=",
            httpContext.Response.Headers.SetCookie.ToString(),
            StringComparison.OrdinalIgnoreCase);
        await using var verificationContext = _fixture.CreateContext();
        var token = await verificationContext.RefreshTokens
            .SingleAsync(refreshToken => refreshToken.UserId == user.Id);
        Assert.NotNull(token.RevokedAt);
    }

    [PostgreSqlFact]
    public async Task Malformed_origin_returns_403_without_mutating_token()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var httpContext = CreateHttpContext("not-an-origin", plaintextToken);

        var result = await CreateController(httpContext).Refresh(CancellationToken.None);

        Assert.Equal(403, ((ObjectResult)result).StatusCode);
        await AssertTokenIsUnchanged(user.Id);
    }

    private AuthController CreateController(HttpContext httpContext)
    {
        var service = new AuthService(
            _fixture.CreateContext(),
            new JwtService(_fixture.Configuration),
            _fixture.RefreshTokenService,
            new NoOpLoginRateLimiter(),
            new HttpContextAccessor { HttpContext = httpContext });

        var controller = new AuthController(
            service,
            new FrontendOriginPolicy(
            [
                "http://localhost:5173",
                "http://localhost:4173",
                "https://helpdesk.tansys.my.id"
            ]));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };
        return controller;
    }

    private static DefaultHttpContext CreateHttpContext(
        string? origin,
        string refreshToken)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"refreshToken={refreshToken}";

        if (origin is not null)
            context.Request.Headers.Origin = origin;

        return context;
    }

    private async Task<(User User, string PlaintextToken)> CreateTokenAsync()
    {
        var plaintextToken = _fixture.RefreshTokenService.GenerateToken();
        var user = new User
        {
            Name = "CSRF test user",
            Email = $"csrf-{Guid.NewGuid():N}@example.test",
            PasswordHash = "not-used",
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow
        };

        await using var context = _fixture.CreateContext();
        context.Users.Add(user);
        await context.SaveChangesAsync();
        context.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = _fixture.RefreshTokenService.HashToken(plaintextToken),
            ExpiresAt = DateTime.UtcNow.AddDays(1),
            CreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
        return (user, plaintextToken);
    }

    private async Task AssertTokenIsUnchanged(int userId)
    {
        await using var context = _fixture.CreateContext();
        var tokens = await context.RefreshTokens
            .Where(token => token.UserId == userId)
            .ToListAsync();
        Assert.Single(tokens);
        Assert.Null(tokens[0].RevokedAt);
    }
}
