# HLD-ADR-025: Cache stampede protection: TTL spread and per-pod miss merging

[Docs](../../README.md) › [High-level design](../high-level-design.md) › [Decision records](README.md)

| | |
|---|---|
| **Status** | Accepted |
| **Date** | 2026-12-04 |
| **Deciders** | Project owner |
| **Amends** | [HLD-ADR-023](HLD-ADR-023-cache-aside-read-caches.md) (D3 and "No in-process cache") |
| **Related** | HLD-ADR-004, CR-01, CR-04, [high-level-design.md §9.5](../high-level-design.md#95-deployment-topology), [00-reliability §7.8](../../low-level-design/00-reliability.md#78-read-cache-hld-adr-023), [08-catalog §6.3](../../low-level-design/08-catalog.md#63-cache-cache-aside-delete-on-write) |

## Context
Every read cache of [HLD-ADR-023](HLD-ADR-023-cache-aside-read-caches.md) used a fixed TTL (10 min for public and staff views, 60 s per user), and every miss ran its own Postgres query. Two things can make many requests miss at once and all go to Postgres (a stampede):
- Entries filled together expire together (a launch, a warm-up after a restart).
- Many requests miss one entry at the same moment: a hot product page expiring or deleted, a `catalog:version` bump retiring every search page, or Redis down or restarting (every `GET` fails).

PgBouncer's per-service connection budget (HLD-ADR-004) queues the excess queries, so a stampede shows up as latency on the stampeding service (CR-01: catalog p95 under 150 ms), not as a Postgres outage. It is rare, but the owner wants protection. Launch's `StateCache` (waiting-room state, 5 s TTL) already merges concurrent misses per pod; it is not a mass-expiry case and is left as it is.

## Decision drivers
- Entries filled together must not all expire together.
- N concurrent misses of one entry in one pod cost Postgres one query, not N.
- Protection must also work when Redis is down or slow (the `GET` failed).
- A cache or merge failure never fails a request that would have succeeded (HLD-ADR-023: Redis failure is a miss).
- No entry may live longer than today's documented bound: the staleness bound of HLD-ADR-023 D2 and CR-04 must not grow.
- One caller's cancellation never fails the other callers sharing its load.
- Plumbing only in `Bloom.Shared.Caching` (HLD §9.5), no call-site changes in the seven services beyond catalog's own `CatalogCache` reads.

## Considered options
Layer 1, TTL:
1. Fixed TTL (status quo)
2. **Spread the TTL at random, downward only**
3. Spread in both directions (±10%)

Layer 2, misses:
1. Every miss runs its own query (status quo)
2. **Merge identical misses per pod**
3. Merge, and cap concurrent miss loads per pod
4. Serve stale while refreshing (soft and hard expiry)
5. A Redis lock across pods (one load per key cluster-wide)

## Decision
Chosen: **Layer 1 option 2 and Layer 2 option 2**. The owner decided to protect with both layers and picked merging only; the size of the spread is Claude's call. Decisions S1 … S7:

| # | Decision |
|---|---|
| S1 | **Spread.** Every TTL that `ReadCache` sets (string `SET`, fixed or computed, and hash `EXPIRE … NX`) and that `CatalogCache.SetAsync` sets is multiplied by a random factor in **[0.9, 1.0]** (`ReadCache.Spread`, `Random.Shared`). Downward only, so the configured TTL stays the upper bound: 10 min becomes 9 to 10 min, 60 s becomes 54 to 60 s. A computed TTL of zero or less still stores nothing (the spread comes after that check). |
| S2 | **Merge.** One in-flight load per cache identity per pod (`MissMerger`, one instance in `ReadCache`, one in `CatalogCache`). The first caller to miss is the leader and runs the load; callers that miss while it runs wait for its result. A hit never touches it. It applies to every miss, including a failed `GET`. |
| S3 | **Identity** is what concurrent misses are merged by: the key; `hash` and `field` joined by a NUL for hash reads (so a string key never collides with a hash field); and for catalog search, `search:{canonical request hash}` when the `catalog:version` read failed and there is no key (results do not depend on the version value). A merged load depends only on its identity, never on the caller who happens to lead it. Where a key is not per-user (Order customer `GetOrder`, fulfillment customer coverage), the load is caller-free and the ownership check runs after the cache read. |
| S4 | **Leader.** It awaits its own load, so its request scope (DbContext) stays alive for the whole load. After a successful load it releases the waiters, stores the value as before (skipped when its `GET` failed, as in HLD-ADR-023), then removes the entry. The entry is removed in `finally`, so a failed or cancelled load never leaves one. |
| S5 | **Own copy.** Each waiter gets its own object, parsed from the leader's serialized bytes, never the leader's instance. Callers may edit what they get. |
| S6 | **Errors and cancellation.** A load that throws (`NOT_FOUND`, validation) fails every caller with that error and stores nothing; the next call loads again. A waiter waits with its own token, so a waiter that goes away just stops waiting. `ReadCache` call sites pass no token today, so their waiters wait until the load ends (the leader's cancellation still hands over); catalog's three reads pass the request token. If the shared load was cancelled (the leader's token) and the waiter's own token is live, the waiter retries and may become the new leader. |
| S7 | **Metric.** Unchanged. A waiter is recorded `cache="miss"` (its value did not come from Redis). No new metric. Catalog's `catalog_search` times only the leader's query. |

Scope: `ReadCache.GetOrLoadAsync` and `GetOrLoadFieldAsync` (every service that caches), and catalog's `CatalogCache` reads in `PublicService`: `ListCategories`, `GetProduct`, `SearchProducts`. Catalog keeps its awaited `SET` (the leader awaits it), the `NOT_FOUND`-not-cached rule and its metrics.

How this amends HLD-ADR-023 (which stays Accepted and is not rewritten):
- **D3:** the 10 min and 60 s TTLs are now upper bounds. An entry lives 90% to 100% of them. D2's staleness bound does not grow.
- **"No in-process cache"** is clarified, not overturned: a merged load lives in memory only while it runs and stores nothing once it ends (the entry is removed on completion), so nothing is served from pod memory after a load. It is not the per-pod cache that HLD-ADR-023 rejected (option 3 there).

## Pros and cons of the options
### Layer 1 option 2, downward spread
- ✅ Entries filled together expire over a window of up to 10% of the TTL.
- ✅ The configured TTL stays the bound, so D2, D3 and fulfillment's `ends_at − now` cap still hold.
- ❌ A cache hit-rate loss of about 5% on average (entries live 95% of the TTL on average).

### Layer 1 option 3, spread both ways
- ✅ Wider window.
- ❌ An entry can live 10% longer than its documented bound, which widens the staleness bound of HLD-ADR-023 D2.

### Layer 2 option 2, merge per pod
- ✅ Postgres sees one query per pod per entry, not one per request.
- ✅ Works with Redis down: it does not depend on Redis.
- ✅ Same pattern as launch's `StateCache`; no new tunable or error.
- ❌ One load per pod, not per cluster: N pods run N loads of one entry.
- ❌ Many different entries missing at once still run one load each (PgBouncer queues them).

### Layer 2 option 3, merge and cap concurrent loads
- ✅ A hard ceiling on miss load per pod.
- ❌ Adds a tunable and a wait-timeout rule that would change the error contract.

### Layer 2 option 4, serve stale while refreshing
- ✅ No user waits on an expiry.
- ❌ No help with Redis down or after a delete, changes the stored format, and serves data older than the TTL (against CR-04).

### Layer 2 option 5, Redis lock across pods
- ✅ One load per entry cluster-wide.
- ❌ Fails exactly when Redis is down, which is a stampede trigger.

## Consequences
- ✅ A hot entry expiring costs Postgres at most one query per pod; Redis down costs one query per pod per distinct read.
- ✅ A mass expiry spreads over up to 10% of the TTL.
- ❌ Cached views expire up to 10% sooner than before: a few more Postgres reads.
- ❌ A caller waits for the leader's load, so it also waits for the leader's slow query. Where the call site passes a token (catalog's three reads), it still lets the caller stop.
- ⚠️ The merge map is per pod and in memory. A load that never ends keeps its entry, and its waiters wait until their own token fires (for `ReadCache` call sites, which pass no token today, until the load ends). Loads end by completion, error or cancellation, and the entry is removed in `finally`.
- ⚠️ A read that starts after a delete can join a load begun before it and get the old value. It is bounded by that one load, the same race as HLD-ADR-023 D2, and the stored entry's bound does not grow. Redis-up search is exempt: the version bump changes the identity.
- ⚠️ Reopen if catalog p95 (CR-01) is breached by a stampede that merging does not cover (many different keys, or many pods missing one key): then consider a cap per pod (option 3) or a cross-pod lock with a Postgres-side fallback.

## Links
- [HLD-ADR-023](HLD-ADR-023-cache-aside-read-caches.md), amended by this record
- [HLD-ADR-004](HLD-ADR-004-data-ownership.md)
- [high-level-design.md §9.5](../high-level-design.md#95-deployment-topology)
- [00-reliability §7.8](../../low-level-design/00-reliability.md#78-read-cache-hld-adr-023)
- [08-catalog §6.3](../../low-level-design/08-catalog.md#63-cache-cache-aside-delete-on-write)
