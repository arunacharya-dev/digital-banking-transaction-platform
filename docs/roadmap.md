# 15-Day Roadmap – Microservices Edition (~150 hours)

**Approximate effort split:** .NET/backend about 45%, SQL and Kafka about 25%, Angular about 15%, testing, DevOps and design about 15%.

Angular's share has dropped from 20% to about 15% to make room for four services and a gateway.

**Principles:**
- build one service at a time
- get the synchronous flow working first, then refactor to Kafka
- each service is merged through its own feature branch and PR
- a mock interview follows each major module

| Day | Focus | Key outcomes | Mock interview |
|---|---|---|---|
| **1** | Toolchain, repo, design | Tools installed ✅, repo and branching ✅, architecture doc committed through the first PR | – |
| **2** | Solution structure + **Core Banking Simulator** | `global.json` (.NET 10), solution layout, SQL Server container, CoreBankingDb with EF Core and migrations, accounts seeded, idempotent `POST /internal/transfers`, failure injection | – |
| **3** | **Identity & Customer Service** | Password hashing, JWT RS256 + refresh tokens, roles, beneficiaries CRUD with ownership checks, `/api/accounts` calling Core Banking (first service-to-service call) | – |
| **4** | **Transfer Service I**: domain and data | Layered projects, `Transfer` aggregate + state machine (unit tested), business rules, `ProblemDetails`, idempotency key + unique index, atomic daily-limit `UPDATE` | **#1: C#, EF Core, API design, idempotency** |
| **5** | **Transfer Service II**: synchronous integration | Typed HttpClients to Identity and Core Banking, resilience (timeout, retry, circuit breaker), 201/202 response contract, `NotAfter` + reconciliation sweep, reservation release-once logic, synchronous transfer end to end via `.http` files | – |
| **6** | **Gateway + Angular start** | YARP routes, JWT validated in every service, correlation-ID middleware, CORS; Angular scaffold, login, auth interceptor, guards | **#2: Microservice communication, security, resilience** |
| **7** | **Angular core screens** | Dashboard, accounts, beneficiaries, transfer form (idempotency key), history. The **synchronous version works end to end through the gateway.** | – |
| **8** | **Kafka + Outbox** | Kafka in Compose, topics and partitions, event contracts, Outbox table + publisher with lease-based claiming (tested with 2 instances), idempotent producer, `POST /api/transfers` → 202 | – |
| **9** | **Transfer processor** | Consumer group, ProcessedMessages, manual offset commit, retries and backoff, DLQ, business vs confirmed-technical failures, admin retry with limit re-reservation | – |
| **10** | **Notification Service** | Consumer + NotificationDb + API, Angular notifications and status polling, admin failed-transfers screen | **#3: Kafka, event-driven design, consistency** |
| **11** | **Testing** | Unit tests, Testcontainers integration tests, concurrency tests, resilience tests, health checks, structured logging | – |
| **12** | **Quality + Git** | Deliberate merge-conflict exercise, code review and refactor, SQL index and query-plan review, `v0.1.0` release on `main` | **#4: Testing, SQL performance, code quality** |
| **13** | **Docker** | Multi-stage Dockerfiles (4 services, gateway, Angular with Nginx), full Compose stack with a DB init script, troubleshooting drills | **#5: Docker and containers** |
| **14** | **CI/CD + Kubernetes** | GitHub Actions matrix + path filters, GHCR SHA-tagged images, Kind cluster, manifests (namespace, deployments, services, ConfigMap, Secret example, probes, limits), deployment | **#6: CI/CD and Kubernetes** |
| **15** | **Operate + present** | Rolling update, rollback, failure drills (kill Notification, slow Core Banking, CrashLoopBackOff, wrong image tag), AWS doc, README, demo, resume project bullets | **Final 45-minute senior interview loop** |

## If time runs short (cut in this order)

1. Refresh-token rotation (keep plain access tokens)
2. Angular admin screen (use Swagger or `.http` files for admin retry)
3. Resilience tests (keep the policies; test them manually)
4. Kubernetes HPA and Ingress (already stretch)

**Never cut:** database-per-service, the Outbox pattern, idempotency, the synchronous-then-Kafka flow, Docker Compose, CI, and the Kind deployment.

## Stretch (after the core works)

1. Maker-checker approval with SLA escalation
2. Event-driven beneficiary replication
3. OpenTelemetry and Jaeger
4. Ingress and HPA
5. Contract tests

## Daily rhythm (10 hours)

| Time | Activity |
|---|---|
| 10:00–13:00 | Concept, design question, build |
| 14:00–18:00 | Build and test |
| 19:00–21:30 | Finish, PR, self-review, merge |
| 21:30–22:00 | Tracker update (completed, pending, files, concepts, tests, issues, next task) |
