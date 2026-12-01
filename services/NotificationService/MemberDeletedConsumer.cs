using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace NotificationService;

// Listens for MemberDeleted events and deletes that member's notifications.
//
// This service is NOT a step in the "delete member" saga. It cannot refuse a deletion and nothing
// breaks when old notifications are still there for a few minutes, so it does not have to be
// up while the saga runs. It just catches up whenever it gets the event (eventual consistency).
//
// How the message gets here:
//   Member Service --publish--> exchange "member-deleted" (fanout)
//                                   └──> queue "notification-service.member-deleted" --> this consumer
// The queue belongs to this service and is durable: while this service is down, RabbitMQ keeps the
// messages, and they are delivered as soon as it starts again. A future service that also has to
// forget members binds its own queue to the same exchange; the Member Service does not change.
public class MemberDeletedConsumer(IServiceScopeFactory scopes, IConfiguration config, ILogger<MemberDeletedConsumer> logger) : BackgroundService
{
    // The exchange name is the contract with the Member Service; the queue name is our own.
    private const string Exchange = "member-deleted";
    private const string Queue = "notification-service.member-deleted";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = config["RabbitMq:Host"] ?? throw new InvalidOperationException("Set the environment variable RabbitMq__Host."),
            UserName = config["RabbitMq:User"] ?? throw new InvalidOperationException("Set the environment variable RabbitMq__User."),
            Password = config["RabbitMq:Password"] ?? throw new InvalidOperationException("Set the environment variable RabbitMq__Password."),
            ClientProvidedName = "notification-service",
            // Reconnect by itself when RabbitMQ restarts, and declare the queue and consumer again.
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
        };

        var connection = await ConnectAsync(factory, stoppingToken);
        if (connection is null)
            return; // the service is stopping

        await using var _ = connection;
        await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

        // Declaring is idempotent: it creates the exchange, queue and binding only if they do not exist yet.
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: stoppingToken);
        await channel.QueueDeclareAsync(Queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: stoppingToken);
        await channel.QueueBindAsync(Queue, Exchange, routingKey: "", cancellationToken: stoppingToken);

        // One message at a time: the next one only comes after the previous one was acked.
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken: stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(channel, delivery, stoppingToken);

        // autoAck: false -> RabbitMQ only removes the message after we ack it. If this service crashes
        // halfway, the message is delivered again (at-least-once delivery).
        await channel.BasicConsumeAsync(Queue, autoAck: false, consumer, stoppingToken);
        logger.LogInformation("Listening for MemberDeleted events on queue {Queue}", Queue);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken cancel)
    {
        MemberDeleted? message;
        try
        {
            message = JsonSerializer.Deserialize<MemberDeleted>(delivery.Body.Span, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            message = null;
        }

        if (message is null)
        {
            // Retrying a message we cannot read will never work, so throw it away (requeue: false).
            logger.LogError("Event {MessageId}: not a valid MemberDeleted message, dropped", delivery.BasicProperties.MessageId);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, cancel);
            return;
        }

        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();

            // Idempotent: when the same event comes twice (at-least-once delivery), the second time
            // there is simply nothing left to delete. So we do not need to remember which events we saw.
            var deleted = await db.Notifications
                .Where(n => n.MemberId == message.MemberId)
                .ExecuteDeleteAsync(cancel);

            logger.LogInformation("Event {MessageId} (saga {SagaId}): member {MemberId} was deleted, removed {Count} notifications{Redelivered}",
                delivery.BasicProperties.MessageId, message.SagaId, message.MemberId, deleted,
                delivery.Redelivered ? " (redelivered)" : "");

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancel);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            // E.g. our database is briefly down. Give the message back to RabbitMQ so it is delivered
            // again; wait a bit first so we do not retry hundreds of times per second.
            logger.LogWarning("Event {MessageId}: could not handle MemberDeleted for member {MemberId} ({Error}), retrying in 5s",
                delivery.BasicProperties.MessageId, message.MemberId, e.GetType().Name);
            await Task.Delay(TimeSpan.FromSeconds(5), cancel);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, cancel);
        }
    }

    // RabbitMQ may not be up yet (or down for a while): keep trying every 5 seconds. The rest of the
    // service (the API) works in the meantime; only the cleanup waits.
    private async Task<IConnection?> ConnectAsync(ConnectionFactory factory, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                return await factory.CreateConnectionAsync(cancel);
            }
            catch (Exception e) when (!cancel.IsCancellationRequested)
            {
                logger.LogWarning("RabbitMQ at {Host} not reachable ({Error}), trying again in 5s", factory.HostName, e.GetType().Name);
                try { await Task.Delay(TimeSpan.FromSeconds(5), cancel); } catch (OperationCanceledException) { }
            }
        }
        return null;
    }
}
