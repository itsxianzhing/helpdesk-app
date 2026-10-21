using System.Text.Json;
using Helpdesk.Models;
using StackExchange.Redis;

namespace Helpdesk.Services;

public sealed record EmailQueueMessage(
    string StreamId,
    EmailJob Job
);

public interface IEmailQueue
{
    Task EnsureConsumerGroupAsync();

    Task EnqueueAsync(EmailJob job);

    Task<EmailQueueMessage?> ReadAsync();

    Task CompleteAsync(string streamId);
}

public sealed class EmailQueueService : IEmailQueue
{
    private const string StreamKey = "queue:email";
    private const string GroupName = "email-workers";

    private readonly IDatabase _redis;

    public EmailQueueService(IConnectionMultiplexer redis)
    {
        _redis = redis.GetDatabase();
    }

    public async Task EnsureConsumerGroupAsync()
    {
        try
        {
            await _redis.StreamCreateConsumerGroupAsync(
                StreamKey,
                GroupName,
                StreamPosition.NewMessages,
                createStream: true
            );
        }
        catch (RedisServerException ex)
            when (ex.Message.Contains("BUSYGROUP"))
        {
            // Consumer group already exists.
        }
    }

    public async Task EnqueueAsync(EmailJob job)
    {
        var payload = JsonSerializer.Serialize(job);

        await _redis.StreamAddAsync(
            StreamKey,
            new NameValueEntry[]
            {
                new("payload", payload)
            }
        );
    }

    public async Task<EmailQueueMessage?> ReadAsync()
    {
        var entries = await _redis.StreamReadGroupAsync(
            StreamKey,
            GroupName,
            Environment.MachineName,
            StreamPosition.NewMessages,
            count: 1
        );

        if (entries.Length == 0)
        {
            return null;
        }

        var entry = entries[0];

        var payload = entry.Values
            .FirstOrDefault(value => value.Name == "payload")
            .Value;

        if (payload.IsNullOrEmpty)
        {
            throw new InvalidOperationException(
                $"Email queue message {entry.Id} has no payload."
            );
        }

        var job = JsonSerializer.Deserialize<EmailJob>(
            payload.ToString()
        );

        if (job is null)
        {
            throw new InvalidOperationException(
                $"Email queue message {entry.Id} contains invalid JSON."
            );
        }

        return new EmailQueueMessage(
            entry.Id.ToString(),
            job
        );
    }

    public async Task CompleteAsync(string streamId)
    {
        await _redis.StreamAcknowledgeAsync(
            StreamKey,
            GroupName,
            streamId
        );
    }
}
