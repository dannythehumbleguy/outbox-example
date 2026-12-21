using System.Diagnostics;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderService.Application.Interfaces;
using OrderService.Domain.Entities;
using OrderService.Infrastructure.Data;
using Prometheus;

namespace OrderService.Infrastructure.Messaging;

public class OutboxPublisherWorker(
    IDbConnectionFactory connectionFactory,
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxOptions> options,
    OutboxMetrics metrics,
    ILogger<OutboxPublisherWorker> logger) : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("OrderService.Outbox");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var running = metrics.RunningPublishers.TrackInProgress();
        while (!stoppingToken.IsCancellationRequested)
        {
            var messagesCount = await ProcessOutboxMessagesAsync();
            if(messagesCount == 0)
                await Task.Delay(1000, stoppingToken);
        }
    }

    private async Task<int> ProcessOutboxMessagesAsync()
    {
        var runId = Guid.NewGuid().ToString("N")[..8];
        using var logScope = logger.BeginScope(new Dictionary<string, object?> { ["OutboxRunId"] = runId });

        List<OutboxMessage> messages;
        await using (var connection = connectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            messages = (await connection.QueryAsync<OutboxMessage>(
                $"""
                 SELECT id AS Id, occurred_on AS OccurredOn, type AS Type, payload AS Payload, status AS Status,
                        processed_at AS ProcessedAt, retry_count AS RetryCount, max_retries AS MaxRetries,
                        last_attempted_at AS LastAttemptedAt, next_retry_at AS NextRetryAt,
                        traceparent AS TraceContext, request_started_at AS RequestStartedAt
                 FROM orders.outbox_messages
                 WHERE status IN ('{nameof(OutboxMessageStatus.Created)}', '{nameof(OutboxMessageStatus.Failed)}')
                   AND retry_count < max_retries
                   AND next_retry_at < now()
                 ORDER BY occurred_on
                 LIMIT {options.Value.BatchSize}
                 FOR UPDATE SKIP LOCKED
                 """,
                transaction: transaction)).AsList();

            logger.LogInformation("Found {Count} outbox message(s) for processing", messages.Count);
            
            if (messages.Count == 0) 
                return 0;
            
            await connection.ExecuteAsync(
                $"""
                 UPDATE orders.outbox_messages
                 SET status = '{nameof(OutboxMessageStatus.Processing)}',
                     started_processing_at = @Now,
                     retry_count = retry_count + 1,
                     last_attempted_at = @Now
                 WHERE id = ANY(@Ids)
                 """,
                new { Ids = messages.Select(m => m.Id).ToArray(), Now = DateTimeOffset.UtcNow },
                transaction: transaction);

            await transaction.CommitAsync();
        }

        using var scope = scopeFactory.CreateScope();
        var producers = scope.ServiceProvider.GetRequiredService<IEnumerable<IOutboxMessageProducer>>();
        var publishContext = scope.ServiceProvider.GetRequiredService<OutboxPublishContext>();
        var processedMessages = new List<OutboxMessage>();
        var failedMessages = new List<OutboxMessage>();

        foreach (var message in messages)
        {
            var producer = producers.FirstOrDefault(h => h.MessageType == message.Type);

            if (producer is null)
            {
                logger.LogWarning("No handler registered for outbox message type: {Type}", message.Type);
                continue;
            }

            var parentContext = default(ActivityContext);
            if (message.TraceContext is not null)
                ActivityContext.TryParse(message.TraceContext, null, isRemote: true, out parentContext);

            using var activity = ActivitySource.StartActivity(
                "outbox process",
                ActivityKind.Producer,
                parentContext);

            activity?.SetTag("messaging.outbox.message_id", message.Id);
            activity?.SetTag("messaging.outbox.message_type", message.Type);

            try
            {
                publishContext.RequestStartedAt = message.RequestStartedAt;
                await producer.PublishAsync(message.Payload, message.Id, message.OccurredOn);
                processedMessages.Add(message);
                metrics.PublishLatency.Observe((DateTimeOffset.UtcNow - message.OccurredOn).TotalSeconds);
                logger.LogInformation("Successfully published outbox message {Id} of type {Type}", message.Id, message.Type);
            }
            catch (Exception ex)
            {
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                logger.LogError(ex, "Failed to publish outbox message {Id} of type {Type}", message.Id, message.Type);
                failedMessages.Add(message);
            }
        }

        var links = processedMessages.Concat(failedMessages)
            .Select(message => ActivityContext.TryParse(message.TraceContext, null, isRemote: true, out var context)
                ? new ActivityLink?(new ActivityLink(context))
                : null)
            .Where(link => link.HasValue)
            .Select(link => link!.Value)
            .ToArray();
        using var batchActivity = ActivitySource.StartActivity(
            "outbox update statuses", ActivityKind.Internal, default(ActivityContext), links: links);
        batchActivity?.SetTag("messaging.batch.message_count", processedMessages.Count + failedMessages.Count);

        try
        {
            await using var updateConnection = connectionFactory.CreateConnection();

            if (processedMessages.Count > 0)
            {
                await updateConnection.ExecuteAsync(
                $"""
                 UPDATE orders.outbox_messages
                 SET status = '{nameof(OutboxMessageStatus.Processed)}', processed_at = @ProcessedAt
                 WHERE id = ANY(@Ids)
                 """,
                    new { Ids = processedMessages.Select(m => m.Id).ToArray(), ProcessedAt = DateTimeOffset.UtcNow });
                logger.LogInformation("Marked {Count} outbox message(s) as Processed", processedMessages.Count);
            }

            if (failedMessages.Count > 0)
            {
                await updateConnection.ExecuteAsync(
                $"""
                 UPDATE orders.outbox_messages
                 SET status = '{nameof(OutboxMessageStatus.Failed)}',
                     next_retry_at = now() + (INTERVAL '1 second' * @InitialRetryDelaySeconds * POWER(2, retry_count - 1))
                 WHERE id = ANY(@Ids)
                 """,
                    new { Ids = failedMessages.Select(m => m.Id).ToArray(), options.Value.InitialRetryDelaySeconds });
            }
        }
        catch (Exception ex)
        {
            batchActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            logger.LogError(ex, "Failed to update statuses for {ProcessedCount} processed and {FailedCount} failed outbox messages",
                processedMessages.Count, failedMessages.Count);
            throw;
        }

        return messages.Count;
    }
}
