# Architecture – Digital Banking Transaction Platform (Microservices)

> Learning project. All data is synthetic, and the core banking system is simulated. It never connects to a real bank and never moves real money.
>
> **Status: Baseline v1.0, LOCKED (30 Nov 2026).** Changes only for a technical blocker found during implementation, and then recorded in a short change log at the end of this document.

---

## 1. Business scenario

A customer logs in, manages beneficiaries, sends a fund transfer and tracks its status. The platform checks the request against business rules and sends it to a (simulated) core banking system, which approves it or declines it. The platform then records the result, keeps an audit trail and notifies the customer. Transfers are processed straight through, with no manual approval. An admin can view failed transfers and retry the ones that are eligible.

---

## 2. Why microservices, and what it costs

**The decision:** four independently deployable services, each with its own database, behind a YARP API gateway.

**Reasons:**
- Each service matches a **bounded context** with its own data and its own reasons to change: identity and customers, transfers, core banking, notifications.
- They **fail differently.** If notifications go down, transfers must keep working. Core banking is an external system in real life, so treating it as a separate service is realistic.
- They **scale differently.** Transfer processing is the hot path, while identity sees light traffic.
- It is also a stated learning goal: the target roles ask for microservices experience.

**Costs we accept, and must be able to explain:**
- **Network calls can fail.** That means timeouts, retries and circuit breakers.
- **No cross-service database transactions.** That means the Outbox pattern, events and eventual consistency.
- **Duplicate messages.** That means idempotent consumers.
- **Harder debugging.** That means correlation IDs and structured logs.
- **More to deploy.** That means 6 containers, 4 databases and a gateway.

**The honest interview answer:** *"For a small team building a product of this size, I would normally start with a modular monolith and extract services when scaling or team ownership demands it. I built it as microservices deliberately, to practise service boundaries, database-per-service, resilience and event-driven integration. I can explain each trade-off I ran into."*

---

## 3. Services and responsibilities

| Service | Owns | Main responsibilities | Exposed via gateway |
|---|---|---|---|
| **API Gateway** (YARP) | nothing | Routing, CORS, correlation-ID injection, optional rate limiting | It *is* the entry point |
| **Identity & Customer** | IdentityDb | Login, JWT issue (RS256), refresh tokens, customer profile, beneficiaries, ownership checks; exposes the customer's accounts by calling Core Banking | Yes |
| **Transfer** | TransferDb | Transfer validation, limits, idempotency, state machine, history, Outbox, the Kafka processor that calls Core Banking, admin retry | Yes |
| **Core Banking Simulator** | CoreBankingDb | Synthetic accounts and balances, executes debits and credits **idempotently**, injects failures | **No** (internal only) |
| **Notification** | NotificationDb | Consumes transfer events, stores notifications, notification API | Yes |
| **Angular SPA** | – | Customer and admin UI. Talks **only** to the gateway. | – |

Infrastructure: **SQL Server** (one container, four separate databases) and **Apache Kafka** (KRaft mode, single broker).

### Component diagram

```mermaid
flowchart LR
  UI[Angular SPA] -->|HTTPS + JWT| GW[API Gateway<br/>YARP]
  GW --> ID[Identity & Customer<br/>Service]
  GW --> TR[Transfer<br/>Service]
  GW --> NO[Notification<br/>Service]

  TR -->|REST: beneficiary check| ID
  TR -->|REST: account check, execute transfer| CB[Core Banking<br/>Simulator]
  ID -->|REST: customer accounts| CB

  TR -->|publish via Outbox| K[(Kafka)]
  K -->|transfer.submitted| TR
  K -->|transfer.completed / failed| NO
```

### Internal structure: sized to each service's complexity

- **Transfer Service** carries most of the business logic, so it gets a layered structure:
  - `Transfer.Api`: controllers and middleware
  - `Transfer.Application`: use cases, DTOs, interfaces
  - `Transfer.Domain`: entities, the state machine, rules
  - `Transfer.Infrastructure`: EF Core, Kafka, HTTP clients
- **Identity, Core Banking and Notification** are each a single project with folders (Endpoints, Data, Services). Splitting simple CRUD services into four projects is over-engineering.
- **Shared code is kept minimal:**
  - `Shared.Contracts`: event payloads only
  - `Shared.Observability`: correlation-ID middleware and logging setup

  Large shared libraries couple services back together, and that's a common microservices mistake.

**One deployable per service.** In the Transfer Service, the Outbox publisher and the Kafka consumer run as `BackgroundService`s inside the same process. If load ever required it, they could be split into a separate worker deployment. That's a deliberate trade-off to save time and memory.

---

## 4. Database-per-service

```mermaid
flowchart TB
  subgraph SQL[SQL Server container]
    IDB[(IdentityDb)]
    TDB[(TransferDb)]
    CDB[(CoreBankingDb)]
    NDB[(NotificationDb)]
  end
  ID[Identity & Customer] --- IDB
  TR[Transfer] --- TDB
  CB[Core Banking Sim] --- CDB
  NO[Notification] --- NDB
```

**Rules:**
- A service reads and writes **only its own database**, with **its own SQL login**. No cross-database queries, no shared tables.
- Other services' data is reached through their **API** (synchronous) or received in **events** (asynchronous).
- "Database-per-service" means data **ownership**, not necessarily separate servers. Four databases in one SQL Server container is valid locally. In production they could move to separate instances without any code change.

| Database | Tables |
|---|---|
| **IdentityDb** | Users, RefreshTokens, Customers, Beneficiaries, AuditLogs |
| **TransferDb** | Transfers, TransferStatusHistory, DailyLimitUsage, OutboxMessages, ProcessedMessages, AuditLogs |
| **CoreBankingDb** | Accounts (CustomerId, AccountNumber, Balance, RowVersion), CoreTransactions |
| **NotificationDb** | Notifications, ProcessedMessages |

**Columns that support reliability** (details in §7 and §9):
- **Transfers:** `ExecutionKey` (= TransferId), `LimitReserved` (bit), `LimitReservationDate` (IST business date), `OutcomeUnknown` (bit), `ExecutionNotAfter`, `NextReconciliationAt`, `ReconciliationAttempts`, `ReconciliationLockedBy`, `ReconciliationLockedUntil`, `RowVersion`
- **OutboxMessages:** `Id` (= EventId), `Topic`, `MessageKey`, `Payload`, `OccurredAt`, `PublishedAt`, `LockedBy`, `LockedUntil`, `Attempts`, `NextAttemptAt`, `LastError`, `IsDead`, `DeadAt`, `RequeueCount`
- **CoreTransactions:** `ExecutionKey` (**unique**), `RequestHash`, `AccountId`, `Amount`, `Status` (`InProgress` / `Succeeded` / `Declined` / `Expired`), `NotAfter`, `DeclineReason`, `Attempts`, `CreatedAt`, `CompletedAt`, `RowVersion`

**Data that crosses a service boundary, and how:**
- **Transfer needs beneficiary details** (owner, status, CreatedAt for the cooling period). It makes a REST call to Identity at submission time.
  - Trade-off: if Identity is down, no new transfers can be submitted.
  - Stretch upgrade: Identity publishes `BeneficiaryAdded/Updated` events and Transfer keeps a local copy.
- **Notification needs the customer and the amount.** Both are carried **inside the event** (event-carried state), so no call back to Transfer is needed.

---

## 5. Communication: synchronous or asynchronous

| Use **synchronous REST** when… | Use **asynchronous Kafka** when… |
|---|---|
| The caller needs the answer **now** to decide something (Is this beneficiary valid? Does this account belong to the customer?) | The caller **doesn't need to wait** (notify the customer, process the transfer later) |
| The data must be current at decision time | The receiver may be slow or temporarily down |
| | You want to absorb load spikes and retry safely |

**Resilience on every synchronous call** comes from `Microsoft.Extensions.Http.Resilience`:
- a timeout on each call
- retry with exponential backoff and jitter, for transient errors only
- a circuit breaker, so a failing dependency gets time to recover

**Kafka topics** (3 partitions each; message key = `TransferId`, which keeps all events for one transfer in order):

| Topic | Producer | Consumer (group) |
|---|---|---|
| `transfer.submitted` | Transfer (Outbox) | Transfer processor (`transfer-processor`) |
| `transfer.completed` | Transfer (Outbox) | Notification (`notification-service`) |
| `transfer.failed` | Transfer (Outbox) | Notification (`notification-service`) |
| `transfer.submitted.dlq` | Transfer processor | Admin investigation |

**Producer settings:** `EnableIdempotence = true` and `Acks = All`. These prevent the *broker* from storing duplicates when the producer's own network retries resend a message. They don't prevent duplicates caused by our application publishing twice; §9.1 and consumer idempotency handle that.

**Event envelope:** `EventId`, `EventType`, `OccurredAt`, `CorrelationId`, plus the payload. The correlation ID also travels in Kafka message headers and the `X-Correlation-ID` HTTP header, so one transfer can be traced through all the services' logs.

---

## 6. End-to-end transfer flow

### Phase 1: synchronous (Days 5–7)

```mermaid
sequenceDiagram
  participant UI as Angular
  participant GW as Gateway
  participant TR as Transfer
  participant ID as Identity
  participant CB as Core Banking
  UI->>GW: POST /api/transfers (JWT, Idempotency-Key)
  GW->>TR: forward (+ X-Correlation-ID)
  TR->>ID: GET beneficiary (owner, status, CreatedAt)
  TR->>CB: GET customer accounts (source account ownership)
  TR->>TR: Validate rules, reserve daily limit, save Submitted → Processing
  TR->>CB: POST execute (ExecutionKey = TransferId, NotAfter = now + 2 min)
  alt Core Banking answers
    CB-->>TR: Succeeded / Declined
    TR->>TR: Completed, or Failed (business) + release reservation
    TR-->>UI: 201 Created, status Completed or Failed
  else Timeout — outcome UNKNOWN
    TR->>TR: Stay Processing, OutcomeUnknown = true, schedule reconciliation
    TR-->>UI: 202 Accepted, status Processing, Location: /api/transfers/{id}
    Note over TR,CB: Reconciliation sweep (BackgroundService in Transfer) asks GET /internal/transfers/{executionKey}
  end
```

#### Phase 1 response contract for `POST /api/transfers`

| Situation | HTTP | Body `status` | Why |
|---|---|---|---|
| Core Banking confirmed success | **201 Created** | `Completed` | The transfer resource exists and its outcome is final |
| Core Banking declined (e.g. insufficient funds) | **201 Created** | `Failed` + `failureReason` | The request was valid and processed; the *bank* said no. The resource still exists, with a final outcome. |
| **Core Banking timed out: outcome unknown** | **202 Accepted** | `Processing` + `message: "Awaiting confirmation from the bank"` | We **must not** say Failed: the money may already have moved. 202 means accepted but not finished, and the client tracks it via the `Location` header. |
| Core Banking unreachable **before** sending (connection refused, circuit open) | **202 Accepted** | `Processing` | Safe either way: reconciliation confirms "not executed" and only then marks it Failed (technical) |
| Rule violation | **400 / 404 / 422** | – | Nothing is saved (§8) |
| Replay with the same Idempotency-Key | **200 OK** | **Current** status | The client gets the latest truth, e.g. a 202 that has since become Completed |

**Response body** (every 2xx):
```json
{ "transferId": "…", "referenceNumber": "TRF-20261201-000123", "status": "Processing",
  "message": "Awaiting confirmation from the bank", "statusUrl": "/api/transfers/…" }
```

**Why not 504 Gateway Timeout or 500?** Both tell the client the request **failed**. A client or a customer then naturally tries again, which is exactly how double debits happen. A 202 with a tracking reference tells the truth: *we have your transfer, and the result is pending.*

**Timeout budget.** Each layer must time out *later* than the layer it calls; otherwise an outer layer gives up while the inner one is still working:

| Layer | Timeout |
|---|---|
| Core Banking attempt | 3 s per attempt; 8 s total including retries (safe because ExecutionKey makes resends idempotent) |
| Gateway (YARP) route | 15 s |
| Angular HTTP call | 20 s |

The Angular app treats both **201** and **202** as "submitted". On 202 it polls `statusUrl`.

### Phase 2: asynchronous with Kafka (Days 8–10)

```mermaid
sequenceDiagram
  participant UI as Angular
  participant TR as Transfer API
  participant DB as TransferDb
  participant OP as Outbox Publisher
  participant K as Kafka
  participant TP as Transfer Processor
  participant CB as Core Banking
  participant NO as Notification
  UI->>TR: POST /api/transfers
  TR->>TR: Sync checks (Identity, Core Banking accounts) + rules
  TR->>DB: Save Submitted + Outbox(TransferSubmitted) in ONE transaction
  TR-->>UI: 202 Accepted (transferId)
  OP->>DB: Read unpublished outbox rows
  OP->>K: Publish transfer.submitted, mark published
  K->>TP: Deliver TransferSubmitted
  TP->>DB: Already processed? (ProcessedMessages) → skip
  TP->>DB: Status → Processing
  TP->>CB: POST execute (ExecutionKey = TransferId, resilient HttpClient)
  CB-->>TP: Result
  TP->>DB: Completed/Failed + Outbox(TransferCompleted/Failed) + ProcessedMessage (ONE transaction)
  TP->>K: commit offset (only after the DB commit)
  OP->>K: Publish transfer.completed / transfer.failed
  K->>NO: Deliver event → store notification (idempotent)
  UI->>TR: GET /api/transfers/{id} (polling)
```

---

## 7. Transfer state machine

```mermaid
stateDiagram-v2
  [*] --> Submitted: Validated and saved
  Submitted --> Processing: Execution starts
  Processing --> Processing: Outcome unknown, reconcile (OutcomeUnknown = true)
  Processing --> Completed: Core Banking confirms Succeeded
  Processing --> Failed: Declined (business), or CONFIRMED not executed (technical)
  Failed --> Submitted: Admin retry (technical only, max 2, re-reserves limit)
  Completed --> [*]
```

- The state machine is enforced **in the domain model** (`Transfer.MoveTo(...)`). An invalid transition throws an exception and is never saved.
- Every transition writes a `TransferStatusHistory` row: from, to, reason, who, when.
- **Failed always means a *confirmed* outcome.** There are two kinds:
  - **Business** (declined: insufficient funds, account closed). Not retryable.
  - **Technical** (Core Banking **confirmed it never executed**). Eligible for admin retry.
- A transfer whose outcome is unknown **stays in `Processing`**, with `OutcomeUnknown = true`, for as long as it takes to find out. Uncertainty is not a failure.

### 7.1 Core Banking contract: how "not executed" is confirmed

| Core Banking says | Meaning |
|---|---|
| `200` + `Succeeded` | Executed, debited once. Final. |
| `200` + `Declined` + reason | Not executed, by business decision. Final. |
| `503 Service Unavailable` | **Contractually guaranteed not executed.** The simulator returns 503 only before Transaction 1 records anything (see below). |
| `409 Expired` | Not executed: the deadline passed. Final for this attempt. |
| `409 InProgress` | The same key is still executing. **Unknown**, so reconcile later. |
| **Timeout / connection dropped mid-call** | **Unknown.** It may or may not have executed. |
| Connection refused / circuit open | The request never left the Transfer Service, so it was **not executed** |

Every execute request carries **`NotAfter`** (request time + 2 minutes). **Core Banking never commits an execution after its `NotAfter`.** The execution protocol below enforces this; it's what makes a `404` from reconciliation trustworthy.

#### Core Banking execution protocol (two transactions)

**All deadline checks use the database clock** (`SYSUTCDATETIME()`), so the simulator's own clock can never disagree with the data.

**Transaction 1: register intent, before any ledger effect.**
```sql
INSERT INTO CoreTransactions (ExecutionKey, RequestHash, AccountId, Amount, Status, NotAfter, Attempts, CreatedAt)
SELECT @Key, @Hash, @AccountId, @Amount, 'InProgress', @NotAfter, 1, SYSUTCDATETIME()
WHERE SYSUTCDATETIME() <= @NotAfter;      -- 0 rows → request expired, reject without side effect
```
- **Unique index violation** (the key already exists) → go to *Existing key* below.
- **0 rows inserted** → reply `409 Expired`. **No record, no ledger effect.**
- Committed `InProgress` → from this moment, `GET` returns `InProgress`, never `404`.

**Transaction 2: execute, re-checking the deadline at commit.**
1. Read the `CoreTransactions` row `WITH (UPDLOCK)`. Continue only if `Status = 'InProgress'` **and** `SYSUTCDATETIME() <= NotAfter`. Otherwise set `Status = 'Expired'`, commit, and reply `409 Expired`, with **no ledger effect**.
2. `UPDATE Accounts SET Balance = Balance - @Amount WHERE Id = @AccountId AND Balance >= @Amount`
   - 1 row affected → `Status = 'Succeeded'`
   - 0 rows affected → `Status = 'Declined'`, reason *InsufficientFunds*
3. Commit. The ledger change and the final status are committed **atomically**: there is never a debit without `Succeeded`, and never `Succeeded` without a debit.

**Existing key (resend or replay):**

| Stored status | Response |
|---|---|
| `Succeeded` / `Declined` | Return the **original** result. Never execute again. |
| `InProgress` | `409 InProgress`: still running; the caller treats it as unknown |
| `Expired` | **Re-arm** atomically: `UPDATE … SET Status = 'InProgress', NotAfter = @NewNotAfter, Attempts += 1 WHERE Status = 'Expired' AND SYSUTCDATETIME() <= @NewNotAfter`, then run Transaction 2. This is how a confirmed-not-executed transfer is retried with the **same ExecutionKey**. |
| Different `RequestHash` | `409 Conflict`: the same key was used with a different amount or account |

**A crash between the two transactions** leaves the row `InProgress` with no ledger effect. Because Transaction 2 refuses to commit after `NotAfter`, such a row can **never** turn into a debit once the deadline has passed. `GET` resolves it on read (below).

#### Reconciliation: `GET /internal/transfers/{executionKey}`

Before answering, the simulator runs `UPDATE … SET Status = 'Expired' WHERE ExecutionKey = @Key AND Status = 'InProgress' AND SYSUTCDATETIME() > NotAfter`. A dead `InProgress` row therefore becomes a definitive `Expired`.

| Response | Transfer Service action |
|---|---|
| `Succeeded` | → **Completed**. The reservation is consumed. |
| `Declined` | → **Failed (business)**. Release the reservation. |
| `Expired` | **Confirmed not executed.** Re-send with the same ExecutionKey and a new `NotAfter` (automatic, up to 3 attempts), then → **Failed (technical)** and release the reservation. |
| `InProgress` | Still before the deadline: wait and check again. |
| `404` **and** now > `NotAfter` + 30 s skew margin | **Confirmed not executed**: the request never reached Transaction 1, and no late arrival can insert past the deadline. Same action as `Expired`. |
| `404` before that | It may still be in flight. Wait. |
| Core Banking unreachable | Stay `Processing`. Retry with backoff (`NextReconciliationAt`). |

The 30-second margin only covers the difference between the Transfer Service's clock (which set `NotAfter`) and the SQL Server clock (which enforces it).

#### Reconciliation sweep and running two replicas

The **reconciliation sweep** is a `BackgroundService` inside the Transfer Service (not a new service). It runs in both Phase 1 and Phase 2. With two replicas, each transfer must be reconciled by **one** replica at a time, so the sweep uses the same **claim-with-lease** pattern as the Outbox (§9.1):

```sql
WITH due AS (
    SELECT TOP (@BatchSize) *
    FROM Transfers WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE Status = 'Processing' AND OutcomeUnknown = 1
      AND NextReconciliationAt <= SYSUTCDATETIME()
      AND (ReconciliationLockedUntil IS NULL OR ReconciliationLockedUntil < SYSUTCDATETIME())
    ORDER BY NextReconciliationAt
)
UPDATE due
SET ReconciliationLockedBy = @InstanceId,
    ReconciliationLockedUntil = DATEADD(SECOND, 60, SYSUTCDATETIME())
OUTPUT inserted.Id;
```

There are two lines of defence:
1. **The claim.** Replicas skip each other's rows, so normally only one replica calls Core Banking for a transfer.
2. **Optimistic concurrency on the final write.** The status change is saved through EF Core with `RowVersion` as the concurrency token. The **Kafka processor** can also finish a transfer, and a lease can expire mid-work, so the final write can still collide. If another writer already changed the row, EF Core throws `DbUpdateConcurrencyException`. The sweep then reloads the row, sees it is no longer `Processing`, logs this at Information level and moves on.

Even if both lines failed, Core Banking's ExecutionKey makes a double debit impossible. The defences prevent **wasted calls and conflicting status writes**, not double debits.

Transfers still unresolved after **15 minutes** are logged at **Error** level and appear in the admin "stuck transfers" list (§9.2). They are **never** auto-failed.

### 7.2 Daily-limit reservation lifecycle

**The principle: hold the reservation for as long as the money *might* have moved.** Releasing too early lets a customer exceed the daily limit. Holding a little too long only delays their next transfer slightly. In banking, the safe side is always holding.

| Event | Reservation |
|---|---|
| Submission passes the rules | **Reserve** with an atomic conditional `UPDATE` (§9, row 4). Set `LimitReserved = 1` and `LimitReservationDate = today (IST)`. |
| Core Banking timeout (outcome unknown) | **Keep.** Do nothing until reconciliation answers. |
| Confirmed `Succeeded` → Completed | **Keep** (consumed) |
| Confirmed `Declined` → Failed (business) | **Release** |
| Confirmed not executed → Failed (technical) | **Release** |
| Admin retry of a Failed (technical) transfer | **Re-reserve** against **today's** limit (see below) |

**Releasing exactly once.** The release runs in one DB transaction:
1. `UPDATE Transfers SET LimitReserved = 0 WHERE Id = @id AND LimitReserved = 1`
2. **only if that affected 1 row**, `UPDATE DailyLimitUsage SET Used = Used - @amount WHERE CustomerId = @c AND BusinessDate = @LimitReservationDate`
3. the status change to Failed, and its history row

A duplicate event or a second sweep finds `LimitReserved = 0` and does nothing. The release goes to **the date the amount was reserved on**, not today's date. Otherwise a transfer reserved at 23:59 and failing at 00:01 would reduce the wrong day's usage.

**Admin retry:**
1. Allowed only when the status is `Failed`, the failure type is **technical**, and `AdminRetryCount < 2`.
2. **Re-reserve** with the same atomic `UPDATE`, against the **current** business date. The original reservation was already released on failure, and limits are per calendar day.
   - If today's remaining limit is too small, return **422**. The transfer stays `Failed`, and nothing else changes.
3. In **one DB transaction**: set `LimitReserved = 1` with the new `LimitReservationDate`, increment `AdminRetryCount`, move `Failed → Submitted` with a history row ("Admin retry by {adminId}"), and write an Outbox row with a new `TransferSubmitted` event (new `EventId`, **same ExecutionKey**).
4. Reusing the ExecutionKey is safe. Core Banking confirmed it has no record, and if it somehow had executed, the key returns the original result instead of debiting again.

---

## 8. Business rules

All values come from configuration and are illustrative, not real bank policy.

| Rule | Owner | Violation result |
|---|---|---|
| Amount > 0, at most 2 decimal places | Transfer (validation) | **400** |
| `Idempotency-Key` header present (a UUID) | Transfer | **400** |
| Beneficiary exists **and belongs to the caller** | Identity (checked by Transfer) | **404** (not 403, which would reveal that the beneficiary exists) |
| Beneficiary is Active | Identity (checked by Transfer) | **422** |
| Source account belongs to the caller | Core Banking (checked by Transfer) | **404** |
| Per-transaction limit ₹2,00,000 | Transfer | **422** |
| Daily limit ₹5,00,000 per customer (calendar day in IST; timestamps stored in UTC) | Transfer | **422** |
| New-beneficiary cooling period: at most ₹50,000 per transfer for 24 h after the beneficiary is added | Transfer | **422** |
| Sufficient balance | **Core Banking only** | Transfer becomes **Failed** (business failure) |

- Every violated rule is returned together in **one `ProblemDetails` response**, not just the first one found.
- Unauthenticated requests get **401**. A customer calling an admin endpoint gets **403**.

---

## 9. Duplicate prevention and concurrency

| # | Threat | Protection |
|---|---|---|
| 1 | Double-click, or a client retry after a timeout | The client sends one `Idempotency-Key` per transfer attempt and reuses it on retry |
| 2 | Two identical requests at the same instant | **Unique index (CustomerId, IdempotencyKey)** in TransferDb. The losing insert gets SQL error 2627/2601, loads the existing transfer and returns **the same response**. |
| 3 | Same key, **different** body | A hash of the request is stored with the key; a mismatch returns **409 Conflict** |
| 4 | Two **different** transfers racing past the daily limit | An atomic conditional `UPDATE DailyLimitUsage … WHERE Used + @amount <= @limit`. `rows affected = 0` means the limit is exceeded. The reservation lifecycle is in §7.2. (Implemented on Day 4.) |
| 5 | Kafka delivers the same event twice | A `ProcessedMessages(EventId, Consumer)` row is written **in the same DB transaction** as the state change, and the offset is committed **after** the DB commit |
| 6 | Crash after the core call, before our DB commit | Core Banking's **unique ExecutionKey**: the replayed request returns the original result and never debits twice |
| 7 | Stale or out-of-order events | A state-machine guard: an event for an already `Completed` transfer is ignored |
| 8 | Concurrent balance updates in Core Banking | A `RowVersion` (optimistic concurrency) on Accounts |
| 9 | Two Transfer replicas publishing the same Outbox row | Database-backed **claiming with a lease** (§9.1). Consumer idempotency (row 5) remains the final guarantee. |
| 10 | Releasing a limit reservation twice | The `LimitReserved` flag is cleared in the same transaction as the release (§7.2) |
| 11 | Two replicas reconciling the same transfer | Lease-based claim, plus `RowVersion` optimistic concurrency on the final write (§7.1) |
| 12 | An event that silently never gets processed | Dead-Outbox and stuck-transfer detection, with admin requeue (§9.2) |

### 9.1 Outbox publishing with two replicas

Each Transfer replica runs an Outbox publisher. Without coordination, both would read the same pending rows and publish every event twice. Consumers would discard the duplicates, but that's wasted work and noisy logs. We **claim** rows in the database instead:

```sql
-- Claim a batch: rows locked by the other replica are skipped, not waited on
WITH batch AS (
    SELECT TOP (@BatchSize) *
    FROM OutboxMessages WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE PublishedAt IS NULL
      AND IsDead = 0
      AND NextAttemptAt <= SYSUTCDATETIME()
      AND (LockedUntil IS NULL OR LockedUntil < SYSUTCDATETIME())
    ORDER BY OccurredAt
)
UPDATE batch
SET LockedBy = @InstanceId,
    LockedUntil = DATEADD(SECOND, 30, SYSUTCDATETIME())
OUTPUT inserted.Id, inserted.Topic, inserted.MessageKey, inserted.Payload;
```

| Hint / column | Purpose |
|---|---|
| `UPDLOCK` | The rows read are locked for update, so the other replica can't claim them in the same moment |
| `READPAST` | The other replica **skips** locked rows instead of blocking, so both replicas work on different rows in parallel |
| `LockedUntil` (the **lease**) | If a replica crashes after claiming, its lease expires after 30 s and the other replica picks the rows up. Nothing gets stuck. |
| `@InstanceId` | The pod name. Used for the fencing check below, and to see in the logs who published what. |

**After publishing** (waiting for Kafka's acknowledgement):
- **Success:** `UPDATE OutboxMessages SET PublishedAt = SYSUTCDATETIME(), LockedBy = NULL WHERE Id = @Id AND LockedBy = @InstanceId`.
  - The `AND LockedBy = @InstanceId` is a **fencing check**. If our lease expired and another replica took over the row, our update affects 0 rows. We log a warning and don't touch the row.
- **Failure:** increment `Attempts`, set `NextAttemptAt` with exponential backoff, record `LastError`, and clear the lock. After 10 attempts, set `IsDead = 1` and `DeadAt`. §9.2 covers how dead messages are surfaced and recovered.

**Duplicates can still happen, and that's acceptable.** If a replica publishes successfully but crashes before marking the row published, the lease expires and the row is published again. The claim reduces duplicates; it can't guarantee there are none. **Consumer idempotency (`ProcessedMessages`) is the final guarantee**, which is why we keep both.

**Ordering.** A retried message could be published after a newer event for the same transfer. Consumers handle this with the state-machine guard (row 7): an event that doesn't fit the transfer's current state is ignored and logged.

### 9.2 Dead messages and stuck transfers: visibility and recovery

**The risk:** a `TransferSubmitted` that never reaches the processor leaves the transfer in `Submitted` forever. The customer's limit stays reserved and nobody is told. There are two ways this can happen:
1. **Outbox dead:** publishing to Kafka failed 10 times, so `IsDead = 1`.
2. **Consumer dead-lettered:** the processor failed on the event repeatedly and moved it to `transfer.submitted.dlq`.

**Rule:** a consumer writes `ProcessedMessages` **only on success**. A dead-lettered event is therefore *not* marked processed and can safely be delivered again.

**Visibility.** Several independent signals, so one missed log line isn't enough to lose a transfer:

| Signal | Detail |
|---|---|
| Error log when the message dies | Structured fields: `EventId`, `Topic`, `TransferId`, `Attempts`, `LastError`, `CorrelationId`. Logged at **Error** level. |
| **Monitor sweep** (in the existing reconciliation `BackgroundService`, every minute) | Counts dead Outbox rows, plus transfers in `Submitted` for more than 10 minutes or in `Processing` with `OutcomeUnknown` for more than 15 minutes. While any count is above zero, logs an Error summary **on every run**, so the issue can't scroll out of sight. |
| `GET /health` with an `outbox` check | Reports **Degraded** while dead messages or stuck transfers exist. It is deliberately **not** part of `/health/ready`: restarting the pod wouldn't fix it, and failing readiness would take a healthy service out of traffic. |
| Admin API | `GET /api/admin/outbox/dead` and `GET /api/admin/transfers/stuck` (which lists `Submitted` > 10 min and `Processing` with unknown outcome > 15 min) |

**Recovery: one admin action.** `POST /api/admin/outbox/{eventId}/requeue`:
- Works on a **dead** row, and also on a **published** row whose event was dead-lettered by the consumer.
- In one transaction: set `IsDead = 0`, `PublishedAt = NULL`, `Attempts = 0`, `NextAttemptAt = now`, `RequeueCount += 1`, and write an AuditLog entry (admin, event, reason).
- The publisher republishes it with the **same EventId**. That's safe:
  - if the event was in fact already processed, `ProcessedMessages` discards it
  - if it wasn't, it's processed now
  - Core Banking's ExecutionKey still prevents any double debit
- The admin first fixes the cause (for example, Kafka was down, or a bad configuration), then requeues.

**In production on AWS,** the Error logs and the dead-message count would feed a CloudWatch alarm that pages the on-call engineer. Locally, the logs, the Degraded health status and the admin endpoints are enough.

---

## 10. Security

- **JWT RS256.** Identity signs tokens with a **private key**. All other services validate them with the **public key** only, so no other service can mint tokens. Access tokens expire after 15 minutes; refresh tokens rotate.
- **Roles:** `Customer`, `Admin`. **Every service validates the JWT itself**, as well as the gateway (defense in depth).
- **Internal endpoints** (`/internal/...`) are **not routed by the gateway** and are reachable only inside the Docker or Kubernetes network. Locally they also require an internal API key header. The production answer is mTLS or a service mesh.
- Secrets (SQL passwords, the signing key) live in user-secrets, `.env` and Kubernetes Secrets, and are **never committed**.
- Each service writes its own audit log for security-relevant actions.

---

## 11. API endpoints

**Gateway routes** (YARP):

| Path prefix | Routed to |
|---|---|
| `/api/auth/**`, `/api/customers/**`, `/api/beneficiaries/**`, `/api/accounts/**` | Identity & Customer |
| `/api/transfers/**`, `/api/admin/transfers/**` | Transfer |
| `/api/notifications/**` | Notification |
| `/internal/**` | **Not routed** |

**Identity & Customer**
```
POST   /api/auth/login              → access + refresh token
POST   /api/auth/refresh            → rotate refresh token
POST   /api/auth/logout
GET    /api/customers/me
PUT    /api/customers/me
GET    /api/accounts                → customer's accounts + balances (calls Core Banking)
GET    /api/beneficiaries
POST   /api/beneficiaries
GET    /api/beneficiaries/{id}
PUT    /api/beneficiaries/{id}
DELETE /api/beneficiaries/{id}      → soft delete (Inactive)
GET    /internal/customers/{customerId}/beneficiaries/{beneficiaryId}
```

**Transfer**
```
POST   /api/transfers               [Idempotency-Key] → Phase 1: 201 final / 202 if unknown (§6); Phase 2: always 202
GET    /api/admin/transfers/stuck   → Submitted > 10 min, or Processing with unknown outcome > 15 min
GET    /api/admin/outbox/dead
POST   /api/admin/outbox/{eventId}/requeue
GET    /api/transfers?status=&from=&to=&page=&pageSize=
GET    /api/transfers/{id}          → includes status history
GET    /api/transfers/summary       → dashboard: counts by status, sent today, remaining limit
GET    /api/admin/transfers?status=Failed
POST   /api/admin/transfers/{id}/retry
```

**Core Banking Simulator** (internal only)
```
GET    /internal/customers/{customerId}/accounts
POST   /internal/transfers          [ExecutionKey, NotAfter] → 200 Succeeded | 200 Declined | 409 Expired | 409 InProgress | 409 Conflict | 503 (not executed)
GET    /internal/transfers/{executionKey}  → 200 Succeeded | Declined | Expired | InProgress, or 404 no record
```
Contract rules (§7.1): an `InProgress` record is persisted before any ledger effect; nothing is committed after `NotAfter`; the same ExecutionKey always returns the original final result.
Failure injection: an amount ending in **.98** returns insufficient funds; **.99** makes the simulator wait past the caller's timeout.

**Notification**
```
GET    /api/notifications?unreadOnly=
GET    /api/notifications/unread-count
PATCH  /api/notifications/{id}/read
```

**All services:** `GET /health/live` (is the process running?) and `GET /health/ready` (are its dependencies reachable?). The Transfer Service also exposes `GET /health`, which includes the `outbox` check (Degraded when there are dead or stuck items, §9.2).

---

## 12. Observability

- **Structured logging** (Serilog) to the console in JSON. Docker and Kubernetes collect it.
- **Correlation ID:** the gateway creates `X-Correlation-ID`; every service logs it and forwards it on HTTP calls and in Kafka headers.
- **Health checks** per service (SQL, and Kafka where it's used), wired to Kubernetes liveness and readiness probes.
- Stretch: OpenTelemetry tracing with Jaeger.

---

## 13. Testing strategy

| Level | What | Tools |
|---|---|---|
| Unit | Transfer state machine, business rules, limit calculations, failure classification | xUnit |
| Integration | Each service's API against a **real** SQL Server (and Kafka for Transfer) | xUnit, `WebApplicationFactory`, Testcontainers |
| Concurrency | Fire 10 identical and 10 different parallel requests; assert exactly one transfer and that the limit is never exceeded | xUnit + `Task.WhenAll` |
| Resilience | Core Banking returns timeouts or 5xx; assert retry, circuit breaker and reconciliation | Integration tests + simulator failure injection |
| End-to-end | Login → beneficiary → transfer → notification, through the gateway | Scripted `.http` file / Postman, then a manual demo |
| Frontend | Component and service tests | Angular's default test runner |

Stretch: consumer-driven contract tests between Transfer and Core Banking.

---

## 14. Deployment strategy

- **Local development:** `docker compose up -d` starts SQL Server (with an init script for the 4 databases and logins), Kafka, the 4 services, the gateway and the Angular frontend (served by Nginx).
- **CI (GitHub Actions)** on every PR and on pushes to `develop` and `main`:
  - restore, build and test each service (a matrix, with path filters so unchanged services are skipped)
  - Angular test and build
  - Docker image build
  - on `main`: push images to **GHCR**, tagged with the **git commit SHA**, never `latest`
- **Kubernetes (Kind):**
  - the 6 app deployments run in Kind, each with readiness and liveness probes, resource requests and limits, and a rolling-update strategy; Transfer runs 2 replicas
  - SQL Server and Kafka stay in Docker Compose, outside the cluster, to save memory
  - **CD** is a local script: pull the SHA-tagged images, load them into Kind, `kubectl apply`, then `kubectl rollout status`
  - GitHub-hosted runners can't reach a private local cluster, and we won't open an insecure public endpoint
- **AWS (documented only, no paid resources):**

  | Local | AWS |
  |---|---|
  | Services | ECS Fargate or EKS |
  | SQL Server | RDS for SQL Server |
  | Kafka | Amazon MSK |
  | Gateway | ALB (YARP behind it, or replaced by API Gateway) |
  | Secrets | Secrets Manager |
  | Logs | CloudWatch |
  | Permissions | IAM roles per service |

---

## 15. Key technology decisions

| Decision | Why |
|---|---|
| **.NET 10 LTS** | Current LTS release; .NET 11 has the same end-of-support date, but .NET 10's NuGet ecosystem is more mature |
| **YARP** gateway | A .NET-native, configuration-driven reverse proxy; the same language and tooling as the services |
| **SQL Server 2025 Developer** in Docker | Free, full feature set, and it moves straight into Compose |
| **Kafka (KRaft)**, Confluent.Kafka client | The industry standard for events; KRaft mode needs no ZooKeeper |
| **Outbox pattern** | Avoids the **dual-write problem**: without it, a transfer can be committed while its event is never published, or the event published while the DB rolls back |
| **Microsoft.Extensions.Http.Resilience** | Timeouts, retries and circuit breakers through the standard .NET HttpClient pipeline |
| **Kind** for Kubernetes | Runs as a Docker container; lighter than Minikube on a 16 GB machine |

---

## 16. Scope

**Core** (must work by Day 15):
- the 4 services, the gateway and the Angular app
- database-per-service, synchronous and asynchronous communication, the Outbox pattern, idempotency and concurrency protection, resilience, correlation IDs and health checks
- tests, Docker Compose, CI/CD, and Kind deployment with rollout and rollback

**Stretch**, in this order:
1. Maker-checker approval for high-value transfers, with SLA escalation
2. Event-driven beneficiary replication (removes Transfer's runtime dependency on Identity)
3. OpenTelemetry and Jaeger tracing
4. Kubernetes Ingress and HPA
5. Contract tests