using System.Text.Json;
using Helpdesk.Models;
using StackExchange.Redis;

namespace Helpdesk.Services;

public interface IEmailQueue
{
    Task EnqueueAsync(EmailJob job);

    Task<EmailJob?> DequeueAsync();

    Task CompleteAsync(EmailJob job);
}

public sealed class EmailQueueService : IEmailQueue
{
    private const string PendingKey = "queue:email:pending";
    private const string ProcessingKey = "queue:email:processing";

    private readonly IDatabase _redis;

    public EmailQueueService(IConnectionMultiplexer redis)
    {
        _redis = redis.GetDatabase();
    }

    public async Task EnqueueAsync(EmailJob job)
    {
        var payload = JsonSerializer.Serialize(job);

        await _redis.ListLeftPushAsync(
            PendingKey,
            payload
        );
    }

    public async Task<EmailJob?> DequeueAsync()
    {
        var payload = await _redis.ListRightPopLeftPushAsync(
            PendingKey,
            ProcessingKey
        );

        if (payload.IsNullOrEmpty)
        {
            return null;
        }

        return JsonSerializer.Deserialize<EmailJob>(
            payload.ToString()
        );
    }

    public async Task CompleteAsync(EmailJob job)
    {
        var payload = JsonSerializer.Serialize(job);

        await _redis.ListRemoveAsync(
            ProcessingKey,
            payload,
            count: 1
        );
    }
}
