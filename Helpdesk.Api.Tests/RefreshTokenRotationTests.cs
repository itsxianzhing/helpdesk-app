using System.Data.Common;
using Helpdesk.Data;
using Helpdesk.Dtos.Auth;
using Helpdesk.Exceptions;
using Helpdesk.Models;
using Helpdesk.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using Xunit.Sdk;

namespace Helpdesk.Api.Tests;

[Collection("PostgreSQL")]
public sealed class RefreshTokenRotationTests : IAsyncLifetime
{
    private readonly PostgreSqlFixture _fixture;

    public RefreshTokenRotationTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (!_fixture.IsConfigured)
            return;

        await _fixture.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [PostgreSqlFact]
    public async Task Refresh_rotates_token_and_persists_only_hash()
    {
        var (user, plaintextToken) = await CreateTokenAsync();

        await using var context = _fixture.CreateContext();
        var service = CreateService(context);

        var result = await service.Refresh(plaintextToken, CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(result.Response.Token));
        Assert.NotEqual(plaintextToken, result.RefreshToken);

        await using var verificationContext = _fixture.CreateContext();
        var tokens = await verificationContext.RefreshTokens
            .Where(token => token.UserId == user.Id)
            .OrderBy(token => token.Id)
            .ToListAsync();

        Assert.Equal(2, tokens.Count);
        Assert.NotNull(tokens[0].RevokedAt);
        Assert.Equal(_fixture.RefreshTokenService.HashToken(plaintextToken), tokens[0].TokenHash);
        Assert.Equal(_fixture.RefreshTokenService.HashToken(result.RefreshToken), tokens[1].TokenHash);
        Assert.DoesNotContain(plaintextToken, tokens.Select(token => token.TokenHash));
        Assert.DoesNotContain(result.RefreshToken, tokens.Select(token => token.TokenHash));

        await using var replacementContext = _fixture.CreateContext();
        var replacementService = CreateService(replacementContext);
        var secondResult = await replacementService.Refresh(
            result.RefreshToken,
            CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(secondResult.Response.Token));
    }

    [PostgreSqlFact]
    public async Task Refresh_rejects_reuse_of_revoked_token_without_creating_another_replacement()
    {
        var (user, plaintextToken) = await CreateTokenAsync();

        await using var context = _fixture.CreateContext();
        var service = CreateService(context);
        await service.Refresh(plaintextToken, CancellationToken.None);

        await using var secondContext = _fixture.CreateContext();
        var secondService = CreateService(secondContext);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => secondService.Refresh(plaintextToken, CancellationToken.None));

        await using var verificationContext = _fixture.CreateContext();
        Assert.Equal(
            2,
            await verificationContext.RefreshTokens.CountAsync(token => token.UserId == user.Id));
    }

    [PostgreSqlFact]
    public async Task Refresh_rejects_expired_token_without_creating_replacement()
    {
        var (user, plaintextToken) = await CreateTokenAsync(
            expiresAt: DateTime.UtcNow.AddMinutes(-1));

        await using var context = _fixture.CreateContext();
        var service = CreateService(context);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => service.Refresh(plaintextToken, CancellationToken.None));

        await using var verificationContext = _fixture.CreateContext();
        Assert.Equal(
            1,
            await verificationContext.RefreshTokens.CountAsync(token => token.UserId == user.Id));
    }

    [PostgreSqlFact]
    public async Task Refresh_rejects_invalid_token_without_creating_replacement()
    {
        var (user, _) = await CreateTokenAsync();

        await using var context = _fixture.CreateContext();
        var service = CreateService(context);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => service.Refresh("not-a-valid-refresh-token", CancellationToken.None));

        await using var verificationContext = _fixture.CreateContext();
        Assert.Equal(
            1,
            await verificationContext.RefreshTokens.CountAsync(token => token.UserId == user.Id));
    }

    [PostgreSqlFact]
    public async Task Refresh_rejects_inactive_user_without_creating_replacement()
    {
        var (user, plaintextToken) = await CreateTokenAsync(UserStatus.Inactive);

        await using var context = _fixture.CreateContext();
        var service = CreateService(context);

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => service.Refresh(plaintextToken, CancellationToken.None));

        await using var verificationContext = _fixture.CreateContext();
        Assert.Equal(
            1,
            await verificationContext.RefreshTokens.CountAsync(token => token.UserId == user.Id));
    }

    [PostgreSqlFact]
    public async Task Refresh_allows_only_one_of_two_concurrent_requests_to_rotate_token()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var barrier = new RefreshClaimBarrier(2);

        await using var firstContext = _fixture.CreateContext(barrier);
        await using var secondContext = _fixture.CreateContext(barrier);
        var firstService = CreateService(firstContext);
        var secondService = CreateService(secondContext);

        var first = TryRefreshAsync(firstService, plaintextToken);
        var second = TryRefreshAsync(secondService, plaintextToken);
        var outcomes = await Task.WhenAll(first, second);

        Assert.Equal(1, outcomes.Count(outcome => outcome is AuthResult));
        Assert.Equal(1, outcomes.Count(outcome => outcome is UnauthorizedException));

        await using var verificationContext = _fixture.CreateContext();
        var tokens = await verificationContext.RefreshTokens
            .Where(token => token.UserId == user.Id)
            .ToListAsync();

        Assert.Equal(2, tokens.Count);
        Assert.Single(tokens, token => token.TokenHash == _fixture.RefreshTokenService.HashToken(plaintextToken));
        Assert.Single(tokens, token => token.RevokedAt.HasValue);
    }

    [PostgreSqlFact]
    public async Task Refresh_rolls_back_claim_when_replacement_persistence_fails()
    {
        var (user, plaintextToken) = await CreateTokenAsync();
        var failureInterceptor = new FailReplacementSaveChangesInterceptor();

        await using var context = _fixture.CreateContext(failureInterceptor);
        var service = CreateService(context);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.Refresh(plaintextToken, CancellationToken.None));

        await using var verificationContext = _fixture.CreateContext();
        var tokens = await verificationContext.RefreshTokens
            .Where(token => token.UserId == user.Id)
            .ToListAsync();

        Assert.Single(tokens);
        Assert.Null(tokens[0].RevokedAt);
    }

    private async Task<(User User, string PlaintextToken)> CreateTokenAsync(
        UserStatus status = UserStatus.Active,
        DateTime? expiresAt = null)
    {
        var plaintextToken = _fixture.RefreshTokenService.GenerateToken();
        var user = new User
        {
            Name = "Refresh test user",
            Email = $"refresh-{Guid.NewGuid():N}@example.test",
            PasswordHash = "not-used",
            Status = status,
            CreatedAt = DateTime.UtcNow
        };

        await using var context = _fixture.CreateContext();
        context.Users.Add(user);
        await context.SaveChangesAsync();

        context.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = _fixture.RefreshTokenService.HashToken(plaintextToken),
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddDays(1),
            CreatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        return (user, plaintextToken);
    }

    private AuthService CreateService(
        AppDbContext context)
    {
        return new AuthService(
            context,
            new JwtService(_fixture.Configuration),
            _fixture.RefreshTokenService,
            new NoOpLoginRateLimiter(),
            new HttpContextAccessor());
    }

    private static async Task<object> TryRefreshAsync(
        AuthService service,
        string plaintextToken)
    {
        try
        {
            return await service.Refresh(plaintextToken, CancellationToken.None);
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

}

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable(
                    "HELPDESK_TEST_CONNECTION_STRING")))
        {
            Skip =
                "Set HELPDESK_TEST_CONNECTION_STRING to a dedicated PostgreSQL test database.";
        }
    }
}

[CollectionDefinition("PostgreSQL", DisableParallelization = true)]
public sealed class PostgreSqlCollection : ICollectionFixture<PostgreSqlFixture>
{
}

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private const string ConnectionStringVariable =
        "HELPDESK_TEST_CONNECTION_STRING";

    private static readonly string[] ForbiddenDatabaseNames =
    [
        "development",
        "dev",
        "production",
        "prod"
    ];

    private readonly string? _connectionString;

    public PostgreSqlFixture()
    {
        _connectionString = Environment.GetEnvironmentVariable(
            ConnectionStringVariable);

        if (!string.IsNullOrWhiteSpace(_connectionString))
        {
            var builder = new NpgsqlConnectionStringBuilder(_connectionString);
            var database = builder.Database?.Trim().ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(database) ||
                ForbiddenDatabaseNames.Any(name =>
                    database.Equals(name, StringComparison.Ordinal) ||
                    database.Contains(name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"{ConnectionStringVariable} must point to a dedicated test database.");
            }
        }

        Configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "integration-test-key-that-is-long-enough-123456",
                ["Jwt:Issuer"] = "Helpdesk",
                ["Jwt:Audience"] = "Helpdesk-tests",
                ["Jwt:ExpireMinutes"] = "15",
                ["Jwt:RefreshTokenExpireDays"] = "7"
            })
            .Build();

        RefreshTokenService = new RefreshTokenService(Configuration);
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_connectionString);

    public IConfiguration Configuration { get; }

    public RefreshTokenService RefreshTokenService { get; }

    public async Task InitializeAsync()
    {
        if (!IsConfigured)
            return;

        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (!IsConfigured)
            return;

        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE \"RefreshTokens\", \"Comments\", \"Tickets\", " +
            "\"Notifications\", \"ActivityLogs\", \"OutboxMessages\", \"Users\" " +
            "RESTART IDENTITY CASCADE");
    }

    public async Task ResetAsync()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE \"RefreshTokens\", \"Comments\", \"Tickets\", " +
            "\"Notifications\", \"ActivityLogs\", \"OutboxMessages\", \"Users\" " +
            "RESTART IDENTITY CASCADE");
    }

    public AppDbContext CreateContext(params IInterceptor[] interceptors)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException(
                $"Set {ConnectionStringVariable} to run PostgreSQL integration tests.");
        }

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_connectionString)
            .AddInterceptors(interceptors)
            .Options;

        return new AppDbContext(options);
    }
}

public sealed class NoOpLoginRateLimiter : ILoginRateLimiter
{
    public Task<bool> IsAllowedAsync(string ipAddress) => Task.FromResult(true);

    public Task RecordFailedAttemptAsync(string ipAddress) => Task.CompletedTask;

    public Task ResetAsync(string ipAddress) => Task.CompletedTask;
}

public sealed class RefreshClaimBarrier : DbCommandInterceptor
{
    private readonly int _expectedArrivals;
    private readonly TaskCompletionSource<bool> _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;

    public RefreshClaimBarrier(int expectedArrivals)
    {
        _expectedArrivals = expectedArrivals;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains(
                "RefreshTokens",
                StringComparison.OrdinalIgnoreCase) &&
            command.CommandText.Contains(
                "UPDATE",
                StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.Increment(ref _arrivals) == _expectedArrivals)
                _release.TrySetResult(true);

            await _release.Task.WaitAsync(
                TimeSpan.FromSeconds(15),
                cancellationToken);
        }

        return result;
    }
}

public sealed class FailReplacementSaveChangesInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context?.ChangeTracker.Entries<RefreshToken>()
            .Any(entry => entry.State == EntityState.Added) == true)
        {
            throw new InvalidOperationException(
                "Intentional replacement-token persistence failure.");
        }

        return ValueTask.FromResult(result);
    }
}
