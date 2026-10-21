using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Helpdesk.Services;

public sealed class EmailBackgroundWorker : BackgroundService
{
    private readonly IEmailQueue _emailQueue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EmailBackgroundWorker> _logger;

    public EmailBackgroundWorker(
        IEmailQueue emailQueue,
        IServiceScopeFactory scopeFactory,
        ILogger<EmailBackgroundWorker> logger)
    {
        _emailQueue = emailQueue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _logger.LogInformation("Email background worker started.");

        await _emailQueue.EnsureConsumerGroupAsync();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var message = await _emailQueue.ReadAsync();

                if (message is null)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(1),
                        stoppingToken
                    );

                    continue;
                }

                using var scope = _scopeFactory.CreateScope();

                var emailService = scope.ServiceProvider
                    .GetRequiredService<IEmailService>();

                await emailService.SendTicketCreatedEmailAsync(
                    message.Job.To,
                    message.Job.TicketNumber,
                    message.Job.Title,
                    message.Job.Description
                );

                await _emailQueue.CompleteAsync(message.StreamId);

                _logger.LogInformation(
                    "Email job {JobId} completed. Stream ID: {StreamId}",
                    message.Job.JobId,
                    message.StreamId
                );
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
                    "Email background worker failed to process a message."
                );

                await Task.Delay(
                    TimeSpan.FromSeconds(2),
                    stoppingToken
                );
            }
        }

        _logger.LogInformation("Email background worker stopped.");
    }
}
