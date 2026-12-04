# Cache stampede protection — Design

Date: 2026-12-04 · Owner: project owner · Size: architectural · Status: approved by owner (approval covers the doc edits in §Docs)

## Intent

The owner wants the read caches (HLD-ADR-023) protected against a stampede: many cached entries missing at the same moment so that every request goes to Postgres. It is rare, but the owner wants protection anyway, in two layers:

1. **TTL spread:** entries filled together must not all expire together.
2. **Miss merging:** when many requests miss the same entry at the same moment, Postgres sees one query per pod for it, not one per request.

Context found during brainstorming (not a reason to skip, the owner decided to protect anyway):
- Today TTLs are fixed (`ReadCache.Shared` 10 min, `ReadCache.PerUser` 60 s, `CatalogCache` 10 min) and every miss runs its own query (00-reliability §7.8).
- PgBouncer's per-service connection budget (HLD-ADR-004) already queues excess queries, so a stampede shows up as latency on the stampeding service (CR-01: catalog p95 < 150 ms), not as a Postgres outage.
- Realistic triggers: one hot key expiring or deleted at launch (product page); a `catalog:version` bump retiring every search page at once; Redis restart or outage (every read misses).
- Launch's `StateCache` (waiting-room state, 5 s TTL) already merges misses per pod (`src/Launch/Bloom.Launch/WaitingRoom/StateCache.cs`, `ConcurrentDictionary<…, Lazy<Task<…>>>`). This design reuses that pattern.

## Goals

1. Every TTL set by `ReadCache` (string keys and hash `EXPIRE … NX`) and by `CatalogCache.SetAsync` is spread at random.
2. Concurrent misses of the same entry in one pod run one load; the other callers get its result.
3. Miss merging also works when Redis is down or slow (the GET failed).
4. Tests prove both layers (§Tests).
5. Design docs updated as built (§Docs), approved by the owner.

## Non-goals

- A Redis lock across pods (one load per key cluster-wide). Rejected by the owner's pick: it fails exactly when Redis is down.
- A cap on concurrent miss loads per pod, or serve-stale-while-refreshing (owner picked merging only).
- Launch `StateCache`: it already merges, and its single 5 s key per launch is not a mass-expiry case. Other domain Redis keys (sessions, counters, waiting room, tickets) are not read caches and are untouched.
- Read replicas (discussed and dropped: Postgres has headroom, and a lagging replica could refill the cache with an old price, against CR-04).
- Load-test changes or before/after runs.

## Anti-goals

- A cache or merge failure fails a request that would have succeeded. Redis failure stays a miss (HLD-ADR-023).
- One caller's cancellation (client gone, deadline) fails the other callers sharing its load.
- Callers sharing one load share one mutable object, so one caller's edit leaks into another's response.
- A cached entry lives longer than today's documented bound (10 min / 60 s / fulfillment coverage `ends_at − now`), which would widen the staleness bound of HLD-ADR-023 D2.
- A value built for one caller is handed to another caller whose key differs.

## Constraints

- AGENTS.md: docs decide; cite IDs; no `doc/` edit without owner approval (approving this spec covers the edits in §Docs, applied at the end as built).
- Shared library holds plumbing only (HLD §9.5). Both layers are plumbing in `Bloom.Shared.Caching`.
- No call-site changes in the 7 services beyond what catalog's own `CatalogCache` reads need.
- HLD-ADR-023 says "no in-process cache". Merging stores nothing after a load finishes (the in-flight entry is removed when the load completes), so it is not a cache. The ADR text is clarified in §Docs.

## Approaches

Layer 2 options laid out to the owner:
1. **Merge identical misses per pod (picked by owner).** One in-flight load per key per pod; others await it. Works with Redis down. Many *different* keys missing at once still run one load each; PgBouncer queues them.
2. Merge + cap concurrent miss loads per pod. Hard ceiling on miss load, but adds a tunable and a wait-timeout rule that would change the error contract. Not picked.
3. Serve stale while refreshing (soft + hard expiry). No user waits on expiry, but no help with Redis down or after a delete, changes the stored format, and serves data older than the TTL. Not picked.
Rejected before the choice: a Redis lock across pods (fails with Redis down).

Layer 1 had one sensible way (random spread on the TTL); the owner asked for it directly.

## Design

### Layer 1 — TTL spread (owner decision; size of the spread is Claude's call)

- Effective TTL = configured TTL × a random factor in **[0.9, 1.0]**. Spread goes **downward only**, so the configured TTL stays the upper bound and HLD-ADR-023 D2/D3 staleness bounds do not grow. (10 min → 9–10 min; 60 s → 54–60 s.)
- Applies to: `ReadCache` string `SET` (fixed and computed TTL: fulfillment `GetCoverage`'s `ends_at − now` cap still holds because the spread only shortens), `ReadCache` hash `EXPIRE … NX`, and `CatalogCache.SetAsync`.
- A TTL of zero or less still stores nothing (spread is applied after that check).
- One helper in `Bloom.Shared.Caching` computes the spread TTL; `Random.Shared` is enough (no security need).

### Layer 2 — Miss merging (owner decision)

Per pod, an in-memory map of loads in flight, keyed by the full cache identity (`key`, plus `field` for hash reads). Pattern from launch `StateCache`.

- **When it applies:** on every miss, including a failed GET (Redis down/slow). A hit never touches the map.
- **Leader:** the first caller to miss registers its load and runs it. When the load succeeds, the leader stores the value as today (fire-and-forget `SET`, skipped if the leader's GET failed), then removes its entry from the map, so a caller arriving in between finds Redis filled or still joins the load. On failure the entry is removed at once. Removal always happens (`finally`), as in `StateCache`.
- **Waiters:** callers that miss while a load for the same identity is in flight await that load instead of running their own.
- **Own copy per caller:** each waiter gets its own copy of the result (protobuf `Clone()` or a parse from bytes), never the leader's instance. Callers may edit what they get (e.g. per-request fields derived after the cache read).
- **Errors:** a load that throws a domain error (`NOT_FOUND`, validation) fails all its waiters with the same error, as if each had run it; nothing is stored (as today).
- **Cancellation:** a waiter awaits with its own cancellation token, so a waiter that goes away just stops waiting. If the shared load ends in cancellation (the leader's token was cancelled) and a waiter's own token is not cancelled, that waiter retries the read (it may become the new leader). The leader's request scope (DbContext) stays alive for the whole load, because the leader awaits the load itself.
- **Correctness of sharing:** callers with the same cache identity already receive the same cached value today, so handing them the same loaded value is no new exposure. Per-user keys already include the account id in the key or field (08-catalog §6.3 and the other LLDs' §4 Redis sections), so different users never share a load.
- **Metric:** unchanged. A waiter's read is recorded as `cache="miss"` (it did not come from Redis). No new metric (HLD-ADR-023 D7 proof stays hit/miss latency).
- **Scope of merging:** `ReadCache.GetOrLoadAsync` and `GetOrLoadFieldAsync` (every service), and catalog's three `CatalogCache` reads in `PublicService`: `ListCategories` (`categories`), `GetProduct` (`product:{id}`), `SearchProducts` (`search:{version}:{hash}`). For search, when the version GET failed there is no key; merging then uses the canonical request hash as identity (search results do not depend on the version value itself).

## Tests (TDD inside each task)

- Spread: every TTL set through the helpers is within [0.9 × TTL, TTL]; a computed TTL ≤ 0 stores nothing.
- Merge: N concurrent misses of one key → loader runs once, all N get equal values, each a distinct instance.
- Merge with Redis down: N concurrent calls with a failing GET → loader runs once, nothing is stored.
- Different keys (and per-user fields) → separate loads.
- Loader throws a domain error → every waiter gets that error, nothing stored, the next call loads again.
- Leader cancelled → a waiter with a live token still gets a value (retries); a cancelled waiter stops without affecting the others.
- Map is empty after each load completes (no leak).
- Catalog: concurrent `GetProduct` / `SearchProducts` / `ListCategories` misses → one Postgres load each (integration, existing `ReadCacheTests` style).
- Existing cache tests in every service stay green.

## Docs (approval of this spec approves these edits, applied as built)

- **New HLD-ADR-025** "Cache stampede protection: TTL spread and per-pod miss merging", status Proposed. Records both layers, the options above, and that it **amends HLD-ADR-023**: D3 TTLs become upper bounds (spread down by up to 10%); "no in-process cache" is clarified to allow in-flight load merging, which stores nothing. HLD-ADR-023 stays Accepted and gets one "Amended by HLD-ADR-025" link (no rewrite, per doc/README rules).
- **HLD** §9.5 Redis row and the ADR index table: mention the spread and merging, link HLD-ADR-025.
- **00-reliability §7.8:** TTL row (upper bound, spread [0.9, 1.0]); new "Miss merging" row (rules above); Redis-failure row (merging still applies).
- **08-catalog §6.3:** TTL column note (upper bound) and a line that `ListCategories`, `GetProduct`, `SearchProducts` merge concurrent misses.

## Left to the builder

- Exact names, file layout, and whether merging lives inside `ReadCache` or a small shared class that `ReadCache` and catalog's `PublicService` both use (no copy of the logic in two places).
- How catalog's three reads adopt merging (wrap the load at the call site, or move them onto `ReadCache`), as long as their keys, awaited `SET`, `NOT_FOUND`-not-cached rule, `catalog_cache_hit_ratio` and `catalog_search` metrics stay as they are.
- How tests force concurrency (gated loader, barrier).
