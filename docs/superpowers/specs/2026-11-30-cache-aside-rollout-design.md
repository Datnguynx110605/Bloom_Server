# Cache-aside read caches across services — Design

Date: 2026-11-30 · Owner: project owner · Size: architectural · Status: approved by owner 2026-11-30 (covers the doc edits in §Docs)

## Intent

The owner wants every request that can be served from a cache to be served from one, to take latency off reads, "even if it's just a few milliseconds". Today only Catalog (categories, product page, search; `08-catalog` §6.3) and Launch (waiting-room state) use cache-aside. This work extends the same pattern (Redis, read → miss → load → set with TTL, delete on write after commit) to the read endpoints of Catalog, Identity, Launch, Order, Inventory, Fulfillment and Notification.

## Goals

1. Each endpoint in the **scope table** (§Scope) answers from its service's Redis on a hit and from Postgres on a miss, then fills the cache.
2. Every write that changes what a cached endpoint returns deletes the affected keys after its commit (API writes, consumers, worker jobs, account deletion).
3. Each cached endpoint records `hit` / `miss` on a latency histogram, so the gain is visible.
4. Integration tests prove, per endpoint: hit, miss, invalidation by each writer class, and Redis-down fallback.
5. Design docs updated as built (doc changes listed in §Docs), approved by the owner.

## Non-goals

- Caching secrets: credentials, tokens, verification codes, payment data (owner rule). **Payment is out entirely.**
- Reads that keep business invariants live (Claude's call, owner did not object): `GetPricing` (CR-02), `GetSku`, `LockSkuForStock`, `GetAvailability`, `ReserveStock`, `HoldAllocation`, `HasUnsettledOrders`, waiting-room join/status, idempotency lookups.
- The five checkout-hot staff views (owner): `AdminGetLaunch`, `ListStockLevels`, `GetLedger`, `SearchOrders`, `ListCoupons`. They stay on Postgres.
- An in-process (per-pod memory) cache layer, gateway / HTTP response caching.
- Load-test changes or before/after latency runs (owner: metrics + tests are the proof).
- Any change to response content, error codes, paging or privacy masking.

## Anti-goals

- A cache failure fails a request. Redis down or slow → read Postgres, skip the set.
- A cache holds another service's data. A service caches only rows it owns, because it cannot know when another service's data changes (HLD §6, HLD-ADR-004).
- A cached value freezes the clock. Anything derived from `now()` at read is derived after the cache read.
- Any extra awaited Redis round trip on a write path (owner: fire-and-forget deletes).

## Constraints

- AGENTS.md: docs decide; IDs cited; no `doc/` edit without owner approval (approval of this spec covers the doc edits listed in §Docs, applied at the end as built).
- CLAUDE.md: Docker config changes only as approved here (§Infra). Never run `colima`.
- Shared library holds plumbing only (HLD §9.5) — the cache helper is plumbing.
- Every service runs as `api` and `worker` processes; consumers run in both, sweeps/purges only in the worker. Invalidation must work from both.

## Approaches

1. **Shared helper + per-service keys (picked by owner).** One small cache class in `Bloom.Shared` (get / set with TTL / fire-and-forget delete / hit-miss metric; Redis failure = miss). Each service owns its key names and decides which keys each write deletes, queued through the existing `AfterCommitActions` (`Bloom.Shared/Persistence/AfterCommit.cs`).
2. Copy `CatalogCache` into each service. Rejected: six near-copies that drift.
3. Per-pod in-memory layer (`HybridCache`) in front of Redis. Rejected: a write clears only its own pod's memory; worker-side writes (consumers, sweeps) never reach API pods, so stale reads until the memory TTL regardless of deletes, unless a cross-pod invalidation channel is added.

## Decided by the owner

| # | Decision |
|---|---|
| D1 | Only secrets are excluded. Personal data (orders, addresses, profile, returns) is cacheable. |
| D2 | No race guard. The known cache-aside race (slow reader sets an old value after the writer's delete) is accepted; TTL bounds it. |
| D3 | TTL: **10 min** for public and staff views; **60 s** for per-user data. |
| D4 | Staff edit views are cached too, overturning `08-catalog` §5 "Never cached" on `AdminListProducts`, `AdminGetProduct`, `AdminListReviews`. |
| D5 | Approach 1. |
| D6 | Add a Redis for Order, Inventory and Fulfillment to the compose files. |
| D7 | Proof = hit/miss metric per endpoint + integration tests. No load-test changes. |
| D8 | `AdminGetLaunch`, `ListStockLevels`, `GetLedger`, `SearchOrders`, `ListCoupons` stay live. |
| D9 | Cache deletes are **fire-and-forget** (not awaited); a failed delete is not logged and the TTL clears the entry. |

## Design

### Shared helper (`Bloom.Shared`)

- Get by key → value or miss; a Redis exception or timeout is a miss **and** suppresses the following set (same rule as `CatalogCache.CacheRead.Failed`).
- Set with TTL (the service chooses 10 min or 60 s per key family).
- Hash variant for paged lists: one Redis hash per list owner (e.g. per account), field = canonical page request; one `DEL` of the hash clears every page. Hash TTL set on fill.
- Delete keys: `CommandFlags.FireAndForget` (D9). Callable inside an after-commit action, or directly after a statement that runs without a transaction.
- Values are protobuf bytes: the response itself, or for `GetCart` the cart rows only (an internal message), since prices and availability are not cacheable here.
- Redis connection options in every service copy Catalog's (`CatalogApp.cs`): `AbortOnConnectFail = false`, connect / async / sync timeouts 1 s. A slow Redis therefore costs at most ~1 s before the Postgres fallback, as Catalog today. *(Claude's call)*
- Hash TTL is set only when the hash is created (`EXPIRE … NX`, Redis 8.2.3 already in compose), so a hot hash still expires within its TTL and the D2 staleness bound holds. Variants with different TTLs (anonymous vs customer `ListReviews`, customer vs staff `GetOrder` / `GetCoverage`) use separate keys. *(Claude's call)*

### Write-path rule (no commit event)

A key delete must run after the write is durable:
- inside an explicit EF transaction (API write in a transaction, any consumer via `ConsumerHost`) → queue it with `AfterCommit.Add(...)`;
- otherwise (a lone `ExecuteUpdate` / `ExecuteDelete`, or a `SaveChanges` that EF runs without a transaction) → delete right after the statement returns.
The plan lists every writer with which of the two applies. *(Claude's call; the reviewer found ~27 such statements outside an explicit transaction.)*
- Metric: a read histogram per service with labels `endpoint`, `cache` = `hit` | `miss`. Catalog keeps `catalog_read_seconds`; other services get `<service>_read_seconds` (name follows `MetricNamesTests` conventions).

### Invalidation plumbing

- Catalog, Identity, Launch, Order, Fulfillment DbContexts implement `IAfterCommitContext` and register `AfterCommitInterceptor` (Inventory and Notification already do). Writes queue key deletes with `AfterCommit.Add(...)`.
- Catalog keeps its `CacheInvalidation` collector for its existing keys; its `InvalidateAsync` (DEL + `INCR catalog:version`) becomes fire-and-forget (D9). Launch's `StateCache.DropAsync` also becomes fire-and-forget.
- Writes that run as a single statement without an explicit transaction raise no commit event, so they delete directly after the statement: Notification `MarkRead` / `MarkAllRead`, Identity `DeleteAddress`.
- Identity worker mode gets a Redis connection (today API mode only), because `AuditConsumer` and `AccountDeleted` paths run there.
- Account deletion handlers delete that account's per-user keys in every service that caches them (Identity, Catalog, Order, Fulfillment, Notification).

### Scope

TTL: **S** = 10 min (public/staff), **U** = 60 s (per-user). "Writers" lists what must delete the key; exact call sites come from the invalidation map (plan input).

| Service | Endpoint | Key varies by | TTL | Writers that invalidate |
|---|---|---|---|---|
| Catalog | `ListReviews` | product, page; customer variant adds caller (it carries `MyReview`) | S anon / U customer | review create/edit/delete, hide/unhide; visibility changes (publish, archive, reactivate, launch-stage consumer, update); account-deleted consumer |
| Catalog | `AdminListProducts` | page, size, status, category, q | S | every product/SKU/option/image/category/derived write, launch-stage consumer, `CreateProduct`, serialized lock, image cleanup job |
| Catalog | `AdminGetProduct` | product id | S | as above plus rating changes and `CreateImageUpload` (pending images show here) |
| Catalog | `AdminListReviews` | product, status, page, size | S | review writes, hide/unhide, account-deleted consumer |
| Identity | `GetMe` | account | U | every `accounts` writer that changes a returned field; `DeleteAccount` |
| Identity | `ListAddresses` | account | U | `UpsertAddress` (incl. default clearing), `DeleteAddress`, `DeleteAccount` |
| Identity | `ListStaff` | — (global) | S | staff invite accept, role change, deactivate, reactivate, MFA reset/enrol, staff sign-in (`last_sign_in_at`) |
| Identity | `QueryAuditLog` | all filters + page token | S | every audit insert (`AuditWriter`, `AuditConsumer`) clears the whole audit hash |
| Launch | `AdminListLaunches` | page token, size | S | every `launches`-row writer: create, all admin edits, `StageScheduler`, `AdmissionWorker` close |
| Order | `GetCart` | account | U | **cart rows only** (`carts.version`, `cart_lines`); prices and availability are still fetched live from Catalog / Inventory on every call (CHK-R18). Writers: upsert/remove line, payment consumer cart cleanup, account deleted |
| Order | `GetOrder` | order id × caller variant (customer-masked / staff) | U customer / S staff | every `orders`, `order_lines`, `order_status_history` writer (status transitions, placement, payment id, pre-order consumers, return/refund counters, account-deleted `ship_to` masking) |
| Order | `ListMyOrders` | account, page, size | U | placement (`creating` → `pending_payment`), every status transition of the account's orders |
| Order | `GetCheckoutSettings` | — | S | `SetExpressFee` |
| Inventory | `GetSerial` | normalized serial | S | every `serial_units` writer (receipt, adjustments, packing assign/unassign/replace, shipped, lost, returned-to-sender, customer return, release) |
| Fulfillment | `ListMyReturns` | account, page, size | U | every `return_requests` / `return_units` / return-shipment `label_url` writer, incl. label worker, Shippo webhook, expiry sweep, account deleted |
| Fulfillment | `GetCoverage` | serial; the entry also stores the coverage's owning `account_id` (from `order_accounts`, written once) so the customer ownership check needs no Postgres call | U customer / S staff | every `warranty_coverages` writer. The cached response is computed with DB `now()` at fill; an `active` entry's TTL is capped at `ends_at − now`, so it expires before it would turn `expired` (no clock read on a hit) |
| Fulfillment | `ListPackTasks` | status, page, size | S | `pack_tasks` / lines / serials writers (ready-to-fulfill consumer, start/complete packing, scan/unassign/replace, handover, cancel, reship) |
| Fulfillment | `ListReturns` | status, page, size | S | as `ListMyReturns` writers |
| Fulfillment | `ListDeliveryFailures` | status, page, size | S | every `delivery_failures` writer (failures domain, possibly-lost sweep, support decisions, returned-to-sender, refund engine) |
| Notification | `ListNotifications` | account, page token | U | notification insert (consumer), `MarkRead`, `MarkAllRead`, account deleted. The 90-day purge relies on the 60 s TTL (an aged-out row may show for ≤ 60 s) |
| Notification | `GetUnreadCount` | account | U | same as `ListNotifications` |

Already cached, unchanged apart from D9: Catalog `ListCategories`, `GetProduct`, `SearchProducts`; Launch waiting-room state.

### Infra (D6)

- Add `order-redis`, `inventory-redis`, `fulfillment-redis` to `deploy/compose/docker-compose.yml`, `deploy/e2e/docker-compose.yml`, `deploy/loadtest/docker-compose.yml`, matching the existing `<service>-redis` entries, and wire each service's connection string (API and worker).
- Order, Inventory, Fulfillment reference `StackExchange.Redis` (central package version already pinned).
- No `maxmemory` / eviction-policy change on any instance. Every cache key has a TTL, so cache size is bounded by traffic within one TTL. An eviction policy could evict auth or waiting-room keys that share the instance. *(Claude's call)*

### Rollout and switches

- Build order: shared helper first, then one service at a time (one plan task per service).
- No per-service on/off flag. A missed writer is fixed in code; until then the TTL bounds the damage. *(Claude's call: not asked for, and turning a flag still needs a restart.)*
- `QueryAuditLog` and `ListStaff` stay in scope. Their writers are staff actions and staff sign-ins only (customer traffic never clears them), so they still hit between staff actions.

### Docs (applied at the end, as built)

- **New `HLD-ADR-023` — Cache-aside read caches in every service.** Records D1–D9, the rejected approaches, and that it overturns `08-catalog` §5 "Never cached".
- HLD: §9.5 Redis row (read caches, link ADR-023); §10 index row; `adr/README.md` index row.
- `08-catalog`: §5 drop "Never cached" on the three admin reads; §6.3 extend the cache section (new keys, fire-and-forget deletes, TTLs).
- `06-identity`, `01-launch`, `09-notification`: §4.2 Redis key tables gain the cache keys; §10 the read metric.
- `03-order`, `02-inventory`, `05-fulfillment`: new §4.x Redis section with the cache keys; §10 the read metric.
- `00-reliability`: a short "read cache" section describing the shared helper and after-commit invalidation.

## Left to the builder

- Key naming, hash field encoding, helper class/method names, file placement.
- Exact metric names within the existing naming conventions.
- Test structure (Testcontainers Redis, per-service test infrastructure).
- The exact call sites per writer class in the scope table (the plan lists them, file:line, per service).
