namespace MemberService;

// Transactional Outbox: an event that still has to be published to RabbitMQ.
//
// The problem it solves: "save to member_db" and "publish to RabbitMQ" are two different systems, so
// they cannot be done in one transaction. If we published directly, a crash between the two would
// either lose the event (saved, not published) or announce a deletion that never happened
// (published, not saved).
//
// So the event is first saved as a row in member_db, in the SAME transaction as the change it is
// about (step 4 of the saga). Then OutboxPublisher sends it to RabbitMQ and fills in PublishedAt.
// If RabbitMQ is down, the row simply waits; nothing is lost.
public class OutboxMessage
{
    // Also used as the RabbitMQ MessageId, so a consumer can recognise the same event when it comes twice.
    public Guid Id { get; set; }

    // Where to publish it (the RabbitMQ exchange), e.g. "member-deleted".
    public string Exchange { get; set; } = "";

    // The event as JSON.
    public string Payload { get; set; } = "";

    // Passed along as the RabbitMQ CorrelationId (the saga id), so it can be followed in the logs.
    public string? CorrelationId { get; set; }

    public DateTime CreatedAt { get; set; }

    // Null until RabbitMQ has confirmed that it has the message.
    public DateTime? PublishedAt { get; set; }

    // How many times publishing failed, only for the logs.
    public int Attempts { get; set; }
}
