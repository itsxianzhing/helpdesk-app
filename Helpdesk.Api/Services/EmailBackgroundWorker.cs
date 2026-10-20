using Helpdesk.Models;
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

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var job = await _emailQueue.DequeueAsync();

                if (job is null)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(1),
                        stoppingToken);

                    continue;
                }

                await ProcessJobAsync(job, stoppingToken);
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
                    "An error occurred in the email background worker.");

                await Task.Delay(
                    TimeSpan.FromSeconds(2),
                    stoppingToken);
            }
        }

        _logger.LogInformation("Email background worker stopped.");
    }

    private async Task ProcessJobAsync(
        EmailJob job,
        CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();

            var emailService = scope.ServiceProvider
                .GetRequiredService<IEmailService>();

            await emailService.SendTicketCreatedEmailAsync(
                job.To,
                job.TicketNumber,
                job.Title,
                job.Description);

            await _emailQueue.CompleteAsync(job);

            _logger.LogInformation(
                "Email job {JobId} completed for ticket {TicketNumber}.",
                job.JobId,
                job.TicketNumber);
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Email job {JobId} failed for ticket {TicketNumber}.",
                job.JobId,
                job.TicketNumber);

            // Job remains in the processing list for recovery.
        }
    }
}
