namespace NotificationService;

// The event the Member Service publishes when a "delete member" saga has completed.
// This is a copy of MemberService/MemberDeleted.cs on purpose: services never share code, they only
// agree on the JSON. The message looks like {"memberId": 2, "sagaId": "...", "deletedAt": "..."}.
public record MemberDeleted(int MemberId, Guid SagaId, DateTime DeletedAt);
