# "Delete member" saga

Deleting a member is done in two parts:

1. **The saga** (synchronous part, orchestrated by the Member Service over HTTP). Only services
   that can refuse the deletion, or whose data must be gone before the member counts as deleted,
   are steps. Now that is only the Loan Service.
2. **The event** (asynchronous part, through RabbitMQ). When the saga completes, a `MemberDeleted`
   event goes out. Services that only have to clean up (now: the Notification Service) receive it
   whenever they are up. They are not steps, so they can never hold up a deletion.

The saga state is saved in member_db after every step (`DeletionSagas` table), so the background
worker can continue it after a failure or a restart. The event is first written to the
`OutboxMessages` table in the same transaction as step 4 (Transactional Outbox), then published.
Code: `services/MemberService/DeletionSagaRunner.cs`, `OutboxPublisher.cs`,
`services/NotificationService/MemberDeletedConsumer.cs`.

| # | Step | Service | Type |
|---|------|---------|------|
| 1 | Status → `PendingDeletion` | Member | compensatable |
| 2 | Any active loans? | Loan | pivot |
| 3 | Anonymize loan history | Loan | retryable |
| 4 | Anonymize member, status `Deleted`, event in outbox | Member | retryable |
| – | Delete notifications | Notification | not a step: reacts to `MemberDeleted` |

## Overview

```mermaid
flowchart LR
    C[Client] --> GW[API Gateway]
    GW -->|DELETE /members/id| MS[Member Service<br/>saga orchestrator]
    MS -->|HTTP, waits for answer<br/>steps 2 and 3| LS[Loan Service]
    MS -->|step 4 writes event| OB[(OutboxMessages<br/>member_db)]
    OB -->|OutboxPublisher| EX{{RabbitMQ exchange<br/>member-deleted}}
    EX --> Q1[[queue<br/>notification-service.member-deleted]]
    Q1 --> NS[Notification Service]
    EX -.->|a future service binds<br/>its own queue| Q2[[queue<br/>...]]
```

## Happy path and compensation

```mermaid
sequenceDiagram
    autonumber
    actor Client
    participant GW as API Gateway
    participant MS as Member Service<br/>(orchestrator)
    participant MDB as member_db
    participant W as Saga worker
    participant LS as Loan Service
    participant OP as Outbox publisher
    participant MQ as RabbitMQ
    participant NS as Notification Service

    Client->>GW: DELETE /api/members/{id}
    GW->>MS: DELETE /members/{id}
    Note over MS,MDB: Step 1 (compensatable), one local transaction
    MS->>MDB: Status = PendingDeletion<br/>INSERT saga (Running, CheckActiveLoans)
    MS-->>Client: 202 Accepted, Location: /api/members/{id}/deletion

    W->>MDB: find unfinished sagas
    Note over W,LS: Step 2 (pivot)
    W->>LS: GET /loans/active?memberId={id}
    LS-->>W: active loans

    alt no active loans: go
        Note over W,LS: Step 3 (retryable, idempotent)
        W->>LS: POST /loans/anonymize { memberId }
        LS-->>W: 200 { anonymized: n }
        Note over W,MDB: Step 4 (retryable), ONE local transaction
        W->>MDB: Name = "", CardNumber = NULL, Status = Deleted<br/>saga = Completed<br/>INSERT OutboxMessages (MemberDeleted)
        Note over OP,NS: After the saga: asynchronous, nobody waits for this
        OP->>MDB: SELECT unpublished outbox messages
        OP->>MQ: publish MemberDeleted to exchange member-deleted
        MQ-->>OP: confirm (message is on disk)
        OP->>MDB: PublishedAt = now
        MQ->>NS: deliver from queue notification-service.member-deleted
        NS->>NS: DELETE notifications WHERE MemberId = id
        NS-->>MQ: ack (message removed from queue)
    else active loans: no-go
        W->>MDB: saga = Compensating ("still has n books")
        Note over W,MDB: Compensation of step 1
        W->>MDB: Status = Active, saga = Failed
        Note over W,NS: no event: the member was not deleted
    end

    Client->>GW: GET /api/members/{id}/deletion
    GW->>MS: GET /members/{id}/deletion
    MS-->>Client: state, currentStep, failureReason
```

## When a subscriber or RabbitMQ is down

```mermaid
sequenceDiagram
    participant W as Saga worker
    participant MDB as member_db
    participant OP as Outbox publisher
    participant MQ as RabbitMQ
    participant NS as Notification Service

    W->>MDB: step 4: member Deleted, saga Completed, event in outbox
    Note over W: The saga is done. It never waits for the parts below.

    alt Notification Service is down
        OP->>MQ: publish MemberDeleted
        MQ-->>OP: confirm
        Note over MQ: message waits in the durable queue
        NS->>MQ: (service starts again) consume
        MQ->>NS: MemberDeleted
        NS-->>MQ: ack after deleting the notifications
    else RabbitMQ is down
        OP-xMQ: publish fails (BrokerUnreachableException)
        Note over OP,MDB: PublishedAt stays NULL, tried again every 2s
        OP->>MQ: (RabbitMQ is back) publish
        MQ-->>OP: confirm
        OP->>MDB: PublishedAt = now
        MQ->>NS: MemberDeleted
    end
```

## When the Loan Service cannot be reached

```mermaid
sequenceDiagram
    participant W as Saga worker
    participant MDB as member_db
    participant LS as Loan Service (down)

    W->>LS: step 2 or 3
    LS--xW: no answer (timeout / circuit open)
    W->>MDB: RetryCount + 1, NextAttemptAt = now + 2, 4, 8, 16, 30... s
    Note over W: member stays PendingDeletion,<br/>so the Loan Service refuses new loans
    W->>LS: same step again, once NextAttemptAt has passed
    Note over W,LS: Before the pivot (step 2): give up after<br/>Saga__MaxAttemptsBeforePivot attempts and compensate.<br/>After the pivot (step 3): retry until it works.
```
