namespace MemberService;

// The event published when a "delete member" saga has completed. Services that keep data about a
// member but cannot block a deletion (now: the Notification Service) listen for it and clean up on
// their own time.
//
// Other services keep their own copy of this record: services never share code, they only agree on
// the JSON. The message looks like {"memberId": 2, "sagaId": "...", "deletedAt": "..."}.
public record MemberDeleted(int MemberId, Guid SagaId, DateTime DeletedAt)
{
    // The RabbitMQ exchange this event is published to. Every interested service binds its own queue.
    public const string Exchange = "member-deleted";
}
