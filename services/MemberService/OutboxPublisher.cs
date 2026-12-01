using System.Text;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;

namespace MemberService;

// The other half of the Transactional Outbox (see OutboxMessage.cs). Runs in the background and
// every few seconds sends the events that are not published yet to RabbitMQ.
//
// Order per message: publish -> wait until RabbitMQ confirms -> set PublishedAt. If the service
// crashes after the publish but before saving PublishedAt, the message is sent again after the
// restart. So a consumer can get the same event twice ("at-least-once delivery") and must be
// idempotent. Deleting a member's data is naturally idempotent.
//
// Like DeletionSagaWorker, this assumes one Member Service instance.
public class OutboxPublisher(IServiceScopeFactory scopes, IConfiguration config, ILogger<OutboxPublisher> logger) : BackgroundService
{
    private readonly ConnectionFactory factory = new()
    {
        HostName = config["RabbitMq:Host"] ?? throw new InvalidOperationException("Set the environment variable RabbitMq__Host."),
        UserName = config["RabbitMq:User"] ?? throw new InvalidOperationException("Set the environment variable RabbitMq__User."),
        Password = config["RabbitMq:Password"] ?? throw new InvalidOperationException("Set the environment variable RabbitMq__Password."),
        ClientProvidedName = "member-service",
        // When the connection breaks we throw it away and make a new one in the next round (see below),
        // so the client's own reconnect logic is not needed.
        AutomaticRecoveryEnabled = false,
    };

    private IConnection? connection;
    private IChannel? channel;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(config.GetValue("Outbox:PollSeconds", 2));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PublishPendingAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // RabbitMQ (or the database) is not reachable. The messages stay in the outbox and
                // are tried again next round. Forget the broken connection so we reconnect then.
                logger.LogWarning("Outbox: could not publish ({Error}: {Message}), trying again in {Seconds}s",
                    e.GetType().Name, e.Message, interval.TotalSeconds);
                await CloseAsync();
            }

            try { await Task.Delay(interval, stoppingToken); } catch (OperationCanceledException) { }
        }

        await CloseAsync();
    }

    private async Task PublishPendingAsync(CancellationToken cancel)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemberDbContext>();

        var pending = await db.OutboxMessages
            .Where(m => m.PublishedAt == null)
            .OrderBy(m => m.CreatedAt)
            .Take(50)
            .ToListAsync(cancel);

        if (pending.Count == 0)
            return;

        var channel = await GetChannelAsync(cancel);

        foreach (var message in pending)
        {
            try
            {
                var properties = new BasicProperties
                {
                    MessageId = message.Id.ToString(),
                    CorrelationId = message.CorrelationId,
                    ContentType = "application/json",
                    // Written to disk by RabbitMQ, so it survives a RabbitMQ restart.
                    DeliveryMode = DeliveryModes.Persistent,
                };

                // Because the channel has publisher confirms on, this only returns once RabbitMQ has
                // the message (and throws when RabbitMQ refuses it).
                await channel.BasicPublishAsync(message.Exchange, routingKey: "", mandatory: false,
                    properties, Encoding.UTF8.GetBytes(message.Payload), cancel);
            }
            catch
            {
                message.Attempts++;
                try { await db.SaveChangesAsync(CancellationToken.None); } catch { /* only a counter */ }
                throw;
            }

            message.PublishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancel);

            logger.LogInformation("Outbox: published {MessageId} to exchange {Exchange} (saga {CorrelationId}) after {Seconds:0.0}s in the outbox",
                message.Id, message.Exchange, message.CorrelationId, (message.PublishedAt.Value - message.CreatedAt).TotalSeconds);
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancel)
    {
        if (channel is { IsOpen: true })
            return channel;

        await CloseAsync();
        connection = await factory.CreateConnectionAsync(cancel);
        channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), cancel);

        // The exchange is the "address" the consumers bind their queues to. Declaring it is idempotent.
        await channel.ExchangeDeclareAsync(MemberDeleted.Exchange, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: cancel);

        logger.LogInformation("Outbox: connected to RabbitMQ at {Host}", factory.HostName);
        return channel;
    }

    private async Task CloseAsync()
    {
        try
        {
            if (channel is not null) await channel.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
        }
        catch
        {
            // Already broken; nothing to clean up.
        }

        channel = null;
        connection = null;
    }
}
