using System.Text.Json;
using Helpdesk.Models;
using StackExchange.Redis;

namespace Helpdesk.Services;

public sealed record EmailQueueMessage(
    string StreamId,
    EmailJob Job,
    int Attempts
);

public interface IEmailQueue
{
    Task EnsureConsumerGroupAsync();

    Task EnqueueAsync(EmailJob job);

    Task<EmailQueueMessage?> ReadAsync();

    Task CompleteAsync(string streamId);

    Task RetryOrDeadLetterAsync(
        EmailQueueMessage message,
        string error
    );
}

public sealed class EmailQueueService : IEmailQueue
{
    private const string StreamKey = "queue:email";
    private const string DeadLetterStreamKey = "queue:email:dead";
    private const string GroupName = "email-workers";

    private const int MaxAttempts = 3;
    private const int RecoveryIdleMilliseconds = 60_000;

    private readonly IDatabase _redis;
    private readonly string _consumerName;
    private string _claimCursor = "0-0";

    public EmailQueueService(IConnectionMultiplexer redis)
    {
        _redis = redis.GetDatabase();

        _consumerName =
            $"{Environment.MachineName}-{Guid.NewGuid():N}";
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
                new("payload", payload),
                new("attempts", "0")
            }
        );
    }

    public async Task<EmailQueueMessage?> ReadAsync()
    {
        // 1. Recover pending messages first.
        var recovered = await TryClaimPendingAsync();

        if (recovered is not null)
        {
            return recovered;
        }

        // 2. If none were recovered, read new messages.
        var entries = await _redis.StreamReadGroupAsync(
            StreamKey,
            GroupName,
            _consumerName,
            StreamPosition.NewMessages,
            count: 1
        );

        if (entries.Length == 0)
        {
            return null;
        }

        return ParseMessage(
            entries[0].Id.ToString(),
            entries[0].Values
        );
    }

    private async Task<EmailQueueMessage?> TryClaimPendingAsync()
    {
        var result = await _redis.ExecuteAsync(
            "XAUTOCLAIM",
            StreamKey,
            GroupName,
            _consumerName,
            RecoveryIdleMilliseconds,
            _claimCursor,
            "COUNT",
            10
        );

        var response = (RedisResult[])result!;

        // XAUTOCLAIM response:
        // [next-cursor, [[stream-id, [field, value, ...]], ...]]
        _claimCursor = (string)response[0]!;

        if (_claimCursor == "0-0")
        {
            // Start a fresh scan next time.
            _claimCursor = "0-0";
        }

        var entries = (RedisResult[])response[1]!;

        if (entries.Length == 0)
        {
            return null;
        }

        var entry = (RedisResult[])entries[0]!;
        var streamId = (string)entry[0]!;
        var fields = (RedisResult[])entry[1]!;

        var values = new List<NameValueEntry>();

        for (var i = 0; i + 1 < fields.Length; i += 2)
        {
            values.Add(
                new NameValueEntry(
                    (string)fields[i]!,
                    (string)fields[i + 1]!
                )
            );
        }

        return ParseMessage(streamId, values.ToArray());
    }

    private static EmailQueueMessage ParseMessage(
        string streamId,
        NameValueEntry[] values
    )
    {
        var payload = values
            .FirstOrDefault(v => v.Name == "payload")
            .Value;

        if (payload.IsNullOrEmpty)
        {
            throw new InvalidOperationException(
                $"Message {streamId} has no payload."
            );
        }

        var job = JsonSerializer.Deserialize<EmailJob>(
            payload.ToString()
        );

        if (job is null)
        {
            throw new InvalidOperationException(
                $"Message {streamId} contains invalid JSON."
            );
        }

        var attemptsValue = values
            .FirstOrDefault(v => v.Name == "attempts")
            .Value;

        var attempts = int.TryParse(
            attemptsValue.ToString(),
            out var parsedAttempts
        )
            ? parsedAttempts
            : 0;

        return new EmailQueueMessage(
            streamId,
            job,
            attempts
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

    public async Task RetryOrDeadLetterAsync(
        EmailQueueMessage message,
        string error
    )
    {
        var nextAttempt = message.Attempts + 1;
        var payload = JsonSerializer.Serialize(message.Job);

        if (nextAttempt >= MaxAttempts)
        {
            // Move the failed job to the dead-letter stream.
            await _redis.StreamAddAsync(
                DeadLetterStreamKey,
                new NameValueEntry[]
                {
                    new("payload", payload),
                    new("attempts", nextAttempt),
                    new("error", error),
                    new("originalStreamId", message.StreamId),
                    new("failedAt", DateTimeOffset.UtcNow.ToString("O"))
                }
            );
        }
        else
        {
            // Re-enqueue with an incremented attempt count.
            await _redis.StreamAddAsync(
                StreamKey,
                new NameValueEntry[]
                {
                    new("payload", payload),
                    new("attempts", nextAttempt)
                }
            );
        }

        // Acknowledge the original only after the replacement
        // or dead-letter entry has been written successfully.
        await CompleteAsync(message.StreamId);
    }
}
