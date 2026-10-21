using System.Text.Json;
using Helpdesk.Models;
using Helpdesk.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Helpdesk.Services;

public sealed class OutboxBackgroundWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutboxBackgroundWorker> _logger;

    public OutboxBackgroundWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<OutboxBackgroundWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation("Outbox background worker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();

                var db = scope.ServiceProvider
                    .GetRequiredService<AppDbContext>();

                var emailQueue = scope.ServiceProvider
                    .GetRequiredService<IEmailQueue>();

                var messages = await db.OutboxMessages
                    .Where(m => m.ProcessedAt == null)
                    .OrderBy(m => m.CreatedAt)
                    .Take(20)
                    .ToListAsync(stoppingToken);

                foreach (var message in messages)
                {
                    try
                    {
                        if (message.Type != "TicketCreatedEmail")
                        {
                            throw new InvalidOperationException(
                                $"Unsupported outbox message type: {message.Type}");
                        }

                        var job = JsonSerializer.Deserialize<EmailJob>(
                            message.Payload);

                        if (job is null)
                        {
                            throw new InvalidOperationException(
                                "Outbox payload could not be deserialized.");
                        }

                        await emailQueue.EnqueueAsync(job);

                        message.ProcessedAt = DateTimeOffset.UtcNow;
                        message.LastError = null;

                        await db.SaveChangesAsync(stoppingToken);

                        _logger.LogInformation(
                            "Outbox message {MessageId} published to Redis.",
                            message.Id);
                    }
                    catch (OperationCanceledException)
                        when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        message.Attempts++;
                        message.LastError = ex.Message;

                        await db.SaveChangesAsync(stoppingToken);

                        _logger.LogError(
                            ex,
                            "Failed to publish outbox message {MessageId}. Attempt {Attempt}.",
                            message.Id,
                            message.Attempts);
                    }
                }
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Outbox background worker encountered an error.");
            }

            await Task.Delay(
                TimeSpan.FromSeconds(5),
                stoppingToken);
        }

        _logger.LogInformation("Outbox background worker stopped.");
    }
}
