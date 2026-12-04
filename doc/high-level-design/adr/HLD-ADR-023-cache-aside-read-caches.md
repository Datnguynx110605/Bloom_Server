# HLD-ADR-023: Cache-aside read caches in every service

[Docs](../../README.md) › [High-level design](../high-level-design.md) › [Decision records](README.md)

| | |
|---|---|
| **Status** | Accepted |
| **Date** | 2026-12-01 |
| **Deciders** | Project owner |
| **Amended by** | [HLD-ADR-025](HLD-ADR-025-cache-stampede-protection.md) |
| **Related** | QA-02, HLD-ADR-002, HLD-ADR-004, HLD-ADR-012, HLD-ADR-014, [high-level-design.md §9.5](../high-level-design.md#95-deployment-topology), [00-reliability §7.8](../../low-level-design/00-reliability.md#78-read-cache-hld-adr-023) |

## Context
Only catalog (categories, product page, search) and launch (waiting-room state) answered reads from Redis. Every other read endpoint went to PostgreSQL on each call. The owner wants every read that can be served from a cache to be served from one, to take latency off reads, even if it is a few milliseconds. This ADR extends the cache-aside pattern of [08-catalog §6.3](../../low-level-design/08-catalog.md#63-cache-cache-aside-delete-on-write) to the read endpoints of catalog, identity, launch, order, inventory, fulfillment and notification. Each of these services already has its own Redis, or gets one (HLD-ADR-004).

## Decision drivers
- Lower read latency on repeated reads.
- A cache failure must never fail a request.
- A service caches only rows it owns: it cannot know when another service's data changes (HLD §6, HLD-ADR-004).
- No extra awaited Redis round trip on a write path.
- Staleness bounded by a TTL, so a missed delete does not last.

## Considered options
1. **One shared helper in `Bloom.Shared`, keys and invalidation owned by each service**
2. Copy catalog's `CatalogCache` into each service
3. A per-pod in-memory layer (`HybridCache`) in front of Redis

## Decision
Chosen: **option 1**. The owner decided D1 … D9:

| # | Decision |
|---|---|
| D1 | Only secrets are never cached: credentials, tokens, verification codes, payment data. Payment is out entirely. Personal data (orders, addresses, profile, returns) is cacheable. |
| D2 | No race guard. A slow reader can set an old value after a writer's delete (the known cache-aside race); the TTL bounds it. |
| D3 | TTL **10 min** for public and staff views, **60 s** for per-user data. |
| D4 | Staff edit views are cached too: `AdminListProducts`, `AdminGetProduct`, `AdminListReviews`. This **overturns [08-catalog §5](../../low-level-design/08-catalog.md#51-grpc) "Never cached"** for those three reads. |
| D5 | Option 1. |
| D6 | Order, inventory and fulfillment get their own Redis (HLD-ADR-004 already says one per service). See the as-built ruling R1 for where it is added. |
| D7 | Proof is a hit/miss latency metric per endpoint plus integration tests. No load-test changes. |
| D8 | `AdminGetLaunch`, `ListStockLevels`, `GetLedger`, `SearchOrders`, `ListCoupons` stay on Postgres (checkout-hot staff views). |
| D9 | Cache deletes are **fire-and-forget** (not awaited, not logged on failure); the TTL clears an entry whose delete was lost. |

Also decided (Claude's calls, owner did not object):
- **Stay live, never cached:** `GetPricing` (CR-02), `GetSku`, `LockSkuForStock` as a read, `GetAvailability`, `ReserveStock`, `HoldAllocation`, `HasUnsettledOrders`, waiting-room join/status, idempotency lookups. They keep business invariants.
- **Nothing derived from `now()` is frozen** in a cached value. The one exception is fulfillment `GetCoverage`: the entry's TTL is capped at `ends_at − now`, so an `active` coverage expires from the cache before it turns `expired`.
- **`GetCart` caches the cart rows only.** Prices and availability come live from catalog and inventory on every call (CHK-R18).
- **A failed read is a miss that also skips the set.** Redis connection options are catalog's: `AbortOnConnectFail = false`, 1 s connect, async and sync timeouts, so a read waits at most about 1 s for the `GET` before the Postgres fallback. For reads through `ReadCache`, the `SET` after a miss is fire-and-forget: the response does not wait for it. Catalog's older `list_categories`, `get_product` and `search_products` reads (`CatalogCache`) still wait for their `SET`, and search reads `catalog:version` before its page.
- **Paged lists use one hash per list owner,** field = canonical request. One `DEL` clears every page. The hash TTL is set only when the hash is created (`EXPIRE … NX`), so a hot hash still expires within its TTL and D2's bound holds. Variants with different TTLs use separate keys.
- **Invalidation runs after commit.** Inside an explicit transaction the delete is queued on the DbContext's after-commit actions; a lone statement deletes right after it returns. Both run from API and worker.
- **No `maxmemory` or eviction-policy change** on any instance. Every key has a TTL, so size is bounded by traffic within one TTL, and an eviction policy could evict auth or waiting-room keys that share the instance.
- **No per-service on/off flag.** A missed writer is fixed in code; the TTL bounds the damage.
- **No in-process cache and no gateway or HTTP response cache.**

Mechanism and per-service keys: [00-reliability §7.8](../../low-level-design/00-reliability.md#78-read-cache-hld-adr-023) and the service LLDs (§4 Redis section, §10 metric).

### As built (differs from the approved spec)
| # | As built | Why |
|---|---|---|
| R1 | No Redis is added to `deploy/compose` (its one shared `redis` has no per-service entries). `order-redis`, `inventory-redis`, `fulfillment-redis` are added to `deploy/loadtest` (where every `<service>-redis` lives) and `deploy/e2e` (CPU-cap reset). | The dev compose file does not follow the one-Redis-per-service shape. |
| R2 | Catalog's DbContext does not implement `IAfterCommitContext`. The existing `CacheInvalidation` collector and its commit interceptor delete the new keys. | Same after-commit semantics, no second mechanism. |
| R5 | Launch's DbContext does not implement `IAfterCommitContext`. Every `launches` writer already calls `StateCache.Drop` after its commit; that call is now fire-and-forget and also deletes the admin list key. `CreateLaunch` (no explicit transaction) calls it after `SaveChanges`. | Every writer already had that call site. |
| R3 | `catalog_read_seconds` moved from meter `Bloom.Catalog` to the shared meter (`BloomMetrics.MeterName`). | One meter for every service's read histogram. Metric name and tags are unchanged; the OTLP instrumentation-scope label changes. |
| R6 | Launch keeps its own Redis options (`BacklogPolicy.FailFast`, default timeouts), not catalog's. | It serves the waiting-room hot path (about 20k reads/s); FailFast already makes a down Redis fail at once, so the admin-list fallback is fast. |

## Pros and cons of the options
### 1. Shared helper, per-service keys
- ✅ One tested implementation of the failure rules, the TTL rule and the metric.
- ✅ Each service owns its keys and decides what each write deletes.
- ❌ A missed writer serves stale data until the TTL (10 min, or 60 s per user).

### 2. Copy `CatalogCache` into each service
- ✅ No shared code.
- ❌ Seven near-copies that drift.

### 3. Per-pod in-memory layer in front of Redis
- ✅ Saves the Redis round trip.
- ❌ A write clears only its own pod's memory, and worker-side writes (consumers, sweeps) never reach API pods. Reads stay stale until the memory TTL unless a cross-pod invalidation channel is added.

## Consequences
- ✅ Repeated reads of the listed endpoints are answered from Redis, and `<service>_read_seconds{endpoint, cache}` shows the gain.
- ✅ Redis down or slow means a Postgres read, never an error.
- ❌ Reads of a cached view can be stale by up to its TTL after a missed or lost delete, and after the D2 race.
- ❌ Order, inventory and fulfillment now need a Redis (`<Service>:Redis` is required in API and worker mode), as does identity's worker.
- ❌ Writers must name the keys they change. A new writer of a cached table that forgets this is a stale-read bug, not a failure.
- ⚠️ `BloomRedis.Connect` applies 1 s connect, sync and async timeouts to the whole multiplexer. In identity (sign-in counters, MFA challenges, TOTP replay) and notification (tickets, disconnect pub/sub) the non-cache Redis calls now also time out at 1 s (before: library defaults, 5 s).
- ⚠️ The staff read views `AdminListProducts`, `AdminGetProduct`, `AdminListReviews` are now cached (D4), so a staff member can see a change up to 10 min late if a delete is lost.
- ⚠️ The 90-day notification purge does not delete keys; an aged-out notification can show for up to 60 s.

## Links
- [HLD-ADR-004](HLD-ADR-004-data-ownership.md)
- [high-level-design.md §6, §9.5](../high-level-design.md)
- [00-reliability §7.8](../../low-level-design/00-reliability.md#78-read-cache-hld-adr-023)
- [08-catalog §5, §6.3](../../low-level-design/08-catalog.md#63-cache-cache-aside-delete-on-write)
