# Cache Stampede Protection Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Protect the HLD-ADR-023 read caches against a stampede: a TTL spread of [0.9, 1.0] on every read-cache TTL, and one load per pod per cache identity when many callers miss together (Redis up or down).

**Architecture:** A static `ReadCache.Spread(TimeSpan)` shortens every TTL that `ReadCache` and `CatalogCache.SetAsync` set. A new shared class `MissMerger` (in `Bloom.Shared.Caching`, plumbing per HLD §9.5) holds the loads in flight per pod, in the launch `StateCache` pattern: the first caller runs its own load, the rest await it and each get their own parsed copy. `ReadCache` runs every miss through its own `MissMerger`; `CatalogCache` owns another one for catalog's three older reads in `PublicService`.

**Tech Stack:** .NET / C#, StackExchange.Redis, Google.Protobuf, xUnit v3, Testcontainers (Redis, PostgreSQL).

**Spec:** `docs/superpowers/specs/2026-12-04-cache-stampede-protection-design.md` (approved; commit it on the feature branch in Task 1).

**Branch:** `feat/cache-stampede` from `main`.

## Global Constraints

- Spread: effective TTL = configured TTL × random factor in **[0.9, 1.0]**, downward only; `Random.Shared`. A TTL ≤ 0 still stores nothing (spread applied after that check).
- Merge identity: the full cache identity (`key`, plus `field` for hash reads). A hit never touches the merge map.
- Merging stores nothing after a load ends: the in-flight entry is always removed in a `finally`.
- Redis failure is a miss, never a failed request (HLD-ADR-023). A failed GET skips the store, as today.
- One caller's cancellation never fails another caller. Each caller gets its own instance (never the leader's).
- A waiter's read is recorded `cache="miss"`; no new metric (HLD-ADR-023 D7).
- No call-site changes in the 7 services except catalog's `PublicService` `ListCategories`, `GetProduct`, `SearchProducts`. Catalog keys, the awaited `SET`, the `NOT_FOUND`-not-cached rule, `catalog_read_seconds` and `search_seconds` stay as they are.
- `doc/` is not touched by any task. The spec's §Docs edits are made at Final review step 0 (HLD-ADR-025 Proposed; HLD §9.5 and ADR index; 00-reliability §7.8; 08-catalog §6.3).
- Every design comment in code cites the spec or an ID; once HLD-ADR-025 exists the doc step may switch citations to it.

## Decisions taken in this plan (internal, for owner review)

- `MissMerger` keeps `ConcurrentDictionary<string, TaskCompletionSource<byte[]?>>`. The leader publishes the loaded value as bytes; every waiter parses its own copy, so no caller ever holds a shared instance and nobody can mutate what others read.
- A waiter whose shared load ended in cancellation (own token alive) retries **inside the merger**: it joins a newer load or becomes the leader with its own load. It does not re-run the Redis GET (rare path; the result is the same).
- `ReadCache` gets an optional trailing `CancellationToken ct = default` on its three `GetOrLoad…` methods (no call-site change). Without a token a waiter just waits for the load to end.
- Hash identity inside `ReadCache` is `$"{hash}\0{field}"`, string-key identity is the key.

## Review Focus

1. A caller edits the object it got (per-request fields set after the cache read) → no other caller sees the edit. Pinned in Task 2 (`Each_caller_owns_its_copy`).
2. Load finds nothing (`GetProduct` of a hidden or missing product, concurrent) → every caller gets `NOT_FOUND`, nothing stored, the next call loads again. Pinned in Task 2 (`Null_result_is_shared_and_not_stored`) and Task 4 (`Concurrent_get_product_of_hidden_product_all_not_found`).
3. Leader's request is cancelled mid-load (client gone) while others wait → those others still get a value. Pinned in Task 2 (`Cancelled_leader_hands_over_to_a_live_waiter`).
4. Per-user hash fields of one hash and a string key equal to a hash name → never merged together. Pinned in Task 3 (`Different_fields_and_keys_load_separately`).
5. Redis down while identical searches arrive (no version, so no key) → merged on the canonical request hash; a different page token is a different load. Pinned in Task 4 (`Redis_down_concurrent_searches_merge_on_request_hash`).

---

### Task 1: TTL spread

**Files:**
- Modify: `src/Shared/Bloom.Shared/Caching/ReadCache.cs` (string `SET`, hash `KeyExpire`)
- Modify: `src/Catalog/Bloom.Catalog/Caching/CatalogCache.cs` (`SetAsync`)
- Test: `src/Shared/Bloom.Shared.Tests/ReadCacheTests.cs`, `src/Catalog/Bloom.Catalog.Tests/ReadCacheTests.cs`
- Commit also: `docs/superpowers/specs/2026-12-04-cache-stampede-protection-design.md` (untracked on `main`; it travels with the branch)

**Interfaces:**
- Produces: `public static TimeSpan ReadCache.Spread(TimeSpan ttl)` → `ttl × [0.9, 1.0]`.

- [ ] **Step 1: Write the failing tests** (Shared `ReadCacheTests`)

```csharp
[Fact]
public void Spread_stays_within_ninety_to_hundred_percent_and_varies()
{
    var samples = Enumerable.Range(0, 1000).Select(_ => ReadCache.Spread(ReadCache.Shared)).ToList();
    Assert.All(samples, s => Assert.InRange(s, ReadCache.Shared * 0.9, ReadCache.Shared));
    Assert.True(samples.Distinct().Count() > 1);
}

[Fact]
public async Task String_and_hash_ttls_are_spread_below_the_configured_ttl()
{
    // Fill 20 string keys and 20 hashes with ReadCache.Shared; every TTL read back is in [0.9 × Shared − 2 s, Shared],
    // and the string TTLs are not all equal (rounded to whole seconds).
}
```

Catalog `ReadCacheTests`: `Product_ttl_is_spread` — `GET /api/catalog/products/{id}` on a seeded product; `KeyTimeToLiveAsync(CatalogCache.ProductKey(id))` in `[540 − 2 s, 600 s]`.

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/Shared/Bloom.Shared.Tests --filter "FullyQualifiedName~ReadCacheTests"`
Expected: build error (`Spread` not defined).

- [ ] **Step 3: Implement `ReadCache.Spread` and apply it** in `ReadCache` string `StringSet` (after the `t > TimeSpan.Zero` check), hash `KeyExpire(hash, Spread(ttl), ExpireWhen.HasNoExpiry, …)`, and `CatalogCache.SetAsync` (`ReadCache.Spread(Ttl)`). One line: `ttl * (0.9 + 0.1 * Random.Shared.NextDouble())`.

- [ ] **Step 4: Run to verify they pass**

Run: `dotnet test src/Shared/Bloom.Shared.Tests --filter "FullyQualifiedName~ReadCacheTests"` and `dotnet test src/Catalog/Bloom.Catalog.Tests --filter "FullyQualifiedName~ReadCacheTests"`
Expected: PASS, including the existing TTL tests.

- [ ] **Step 5: Commit**

```bash
git add docs/superpowers/specs/2026-12-04-cache-stampede-protection-design.md docs/superpowers/plans/2026-12-04-cache-stampede-protection.md \
  src/Shared/Bloom.Shared/Caching/ReadCache.cs src/Catalog/Bloom.Catalog/Caching/CatalogCache.cs \
  src/Shared/Bloom.Shared.Tests/ReadCacheTests.cs src/Catalog/Bloom.Catalog.Tests/ReadCacheTests.cs
git commit -m "feat(cache): spread read-cache TTLs down to 90%"
```

---

### Task 2: `MissMerger`

**Files:**
- Create: `src/Shared/Bloom.Shared/Caching/MissMerger.cs`
- Test: `src/Shared/Bloom.Shared.Tests/MissMergerTests.cs` (pure unit tests, no containers)

**Interfaces:**
- Produces:

```csharp
public sealed class MissMerger
{
    /// <param name="store">Run by the leader only, for a non-null value, before its entry is removed; null skips the store.</param>
    /// <returns>The leader gets its loaded instance; each waiter gets its own copy parsed from the leader's bytes. Null passes through.</returns>
    public Task<T?> LoadAsync<T>(string identity, MessageParser<T> parser, Func<Task<T?>> load, Func<T, Task>? store, CancellationToken ct)
        where T : class, IMessage<T>;
}
```

Algorithm (not determined by the signature):

```
loop:
  mine = new TaskCompletionSource<byte[]?>(RunContinuationsAsynchronously)
  if _loads.TryAdd(identity, mine):                     // leader: awaits its own load, so its request scope stays alive
     try   value = await load(); mine.SetResult(value?.ToByteArray()); if value != null && store != null: await store(value); return value
     catch OperationCanceledException: mine.TrySetCanceled(); throw
     catch e: mine.TrySetException(e); _ = mine.Task.Exception /* observed: no waiter may exist */; throw
     finally _loads.TryRemove(KeyValuePair(identity, mine))
  if !_loads.TryGetValue(identity, out running): continue  // removed in between
  try   bytes = await running.Task.WaitAsync(ct); return bytes is null ? null : parser.ParseFrom(bytes)
  catch OperationCanceledException when !ct.IsCancellationRequested: continue  // leader cancelled: retry
```

- [ ] **Step 1: Write the failing tests.** A gated loader: `TaskCompletionSource<ChargeResponse?> gate`, `int loads`. Calls are started synchronously one after another, so every waiter has joined before `gate` is released.

| Test | Assertions |
|---|---|
| `Concurrent_misses_run_one_load_and_get_distinct_equal_copies` | 8 calls, release gate with `Charge("c")` → `loads == 1`; all 8 equal `Charge("c")`; 8 distinct references |
| `Each_caller_owns_its_copy` | 3 calls; after release, set `ChargeId = "x"` on result 0 → results 1 and 2 still `"c"` |
| `Store_runs_once_for_the_leader_and_not_for_null` | 4 calls with a counting store → store count 1; repeat with gate result `null` → all 4 get `null`, store count unchanged |
| `Null_result_is_shared_and_not_stored` | as above plus a later call runs the loader again (`loads == 2`) |
| `Load_error_reaches_every_caller_and_next_call_loads_again` | gate `SetException(new RpcException(new Status(StatusCode.NotFound, "x")))` → all 4 throw `RpcException` with `NotFound`; next call → `loads == 2` |
| `Different_identities_load_separately` | `"a"` and `"b"` in flight together → `loads == 2` |
| `Cancelled_waiter_stops_alone` | waiter with a `CancellationTokenSource` cancelled before release → it throws `OperationCanceledException`; leader and another waiter get the value; `loads == 1` |
| `Cancelled_leader_hands_over_to_a_live_waiter` | leader's loader is `() => gate.Task.WaitAsync(leaderCts.Token)`; a waiter with a live token passes its own loader returning `Charge("w")`; cancel `leaderCts` → leader throws `OperationCanceledException`, waiter gets `Charge("w")` |
| `Entry_is_removed_after_every_outcome` | after a success, an error and a cancellation, a new call for the same identity runs its loader (no leftover entry) |

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/Shared/Bloom.Shared.Tests --filter "FullyQualifiedName~MissMergerTests"`
Expected: build error (`MissMerger` not defined).

- [ ] **Step 3: Implement `MissMerger`** per the interface and algorithm above. Class comment: why it is not a cache (stores nothing after a load ends; spec §Constraints, HLD-ADR-023) and the `StateCache` pattern it follows.

- [ ] **Step 4: Run to verify they pass**

Run: same command. Expected: PASS (run it 3× to catch races: `for i in 1 2 3; do dotnet test … || break; done`).

- [ ] **Step 5: Commit**

```bash
git add src/Shared/Bloom.Shared/Caching/MissMerger.cs src/Shared/Bloom.Shared.Tests/MissMergerTests.cs
git commit -m "feat(cache): merge concurrent misses of one key per pod"
```

---

### Task 3: `ReadCache` merges its misses

**Files:**
- Modify: `src/Shared/Bloom.Shared/Caching/ReadCache.cs`
- Test: `src/Shared/Bloom.Shared.Tests/ReadCacheTests.cs`

**Interfaces:**
- Consumes: `MissMerger.LoadAsync` (Task 2), `ReadCache.Spread` (Task 1).
- Produces: the three `GetOrLoadAsync` / `GetOrLoadFieldAsync` overloads each gain a trailing `CancellationToken ct = default`; nothing else in their signatures changes.

- [ ] **Step 1: Write the failing tests.** Gated loader with a `started` signal: the test awaits `started`, waits 500 ms more so every caller has passed its GET, then releases the gate.

| Test | Assertions |
|---|---|
| `Concurrent_misses_run_one_load` | 8 concurrent `GetOrLoadAsync` on one key → `loads == 1`; all equal; distinct references; key stored; `svc_read_seconds` `cache="miss"` count 8 |
| `Redis_down_concurrent_misses_run_one_load` | `BloomRedis.Connect("127.0.0.1:1,connectTimeout=200")`, 8 calls → `loads == 1`; then one more call → `loads == 2` (nothing stored, nothing left in flight) |
| `Different_fields_and_keys_load_separately` | in flight together: hash `h` field `a`, hash `h` field `b`, string key `h` → `loads == 3` |
| `Concurrent_load_error_reaches_all_and_stores_nothing` | 4 calls, gate throws `InvalidOperationException` → all 4 throw it; key absent; `svc_read_seconds` count 0 |

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/Shared/Bloom.Shared.Tests --filter "FullyQualifiedName~ReadCacheTests"`
Expected: FAIL (`loads` equals 8 / 3+ instead of 1).

- [ ] **Step 3: Route `ReadThroughAsync`'s miss through a private `MissMerger`** (field in `ReadCache`, a singleton). Pass `identity` (key, or `$"{hash}\0{field}"`), `ct`, and as `store` the existing store wrapped in its Redis-failure `catch`, or `null` when the GET failed. Metrics unchanged: hit as today, every merged return recorded as miss.

- [ ] **Step 4: Run to verify they pass**

Run: same command. Expected: PASS, including every existing `ReadCacheTests` case.

- [ ] **Step 5: Commit**

```bash
git add src/Shared/Bloom.Shared/Caching/ReadCache.cs src/Shared/Bloom.Shared.Tests/ReadCacheTests.cs
git commit -m "feat(cache): ReadCache merges concurrent misses"
```

---

### Task 4: Catalog's three reads merge their misses

**Files:**
- Modify: `src/Catalog/Bloom.Catalog/Caching/CatalogCache.cs`, `src/Catalog/Bloom.Catalog/Services/PublicService.cs` (`ListCategories`, `GetProduct`, `SearchProducts`)
- Test: `src/Catalog/Bloom.Catalog.Tests/ReadCacheTests.cs`

**Interfaces:**
- Consumes: `MissMerger.LoadAsync` (Task 2).
- Produces: `public Task<T?> CatalogCache.LoadOnceAsync<T>(string identity, MessageParser<T> parser, Func<Task<T?>> load, string? storeKey, CancellationToken ct) where T : class, IMessage<T>` — a private `MissMerger` (CatalogCache is a singleton); `storeKey` null skips the `SetAsync`.

Call sites (only the miss branch changes; GET, `hit`, `metrics.Read` stay):
- `ListCategories`: identity and store key `CategoriesKey`; the existing tree-building code becomes the load.
- `GetProduct`: identity `ProductKey(id)`; load `views.LoadPublicAsync(productId, ct)`; null still ends in `NOT_FOUND` after `metrics.Read`.
- `SearchProducts`: identity `key ?? $"search:{ReadCache.Field(canonical)}"`; store key `failed ? null : key`; `metrics.Search(...)` moves inside the load (it times the query, which only the leader runs).

- [ ] **Step 1: Write the failing integration tests.** Force overlap with Postgres: a test transaction takes `LOCK TABLE <t> IN ACCESS EXCLUSIVE MODE`; send 8 concurrent requests; `Poll.UntilAsync` until a backend of this database waits on a lock (`pg_stat_activity` where `datname = current_database() AND wait_event_type = 'Lock'`); wait 500 ms; assert that count is **1**; commit; await all.

| Test | Table locked | Assertions |
|---|---|---|
| `Concurrent_list_categories_misses_run_one_query` | `categories` | 1 waiting backend; 8 × 200 with equal bodies |
| `Concurrent_get_product_misses_run_one_query` | `products` | 1 waiting backend; 8 × 200 with equal bodies; `product:{id}` stored |
| `Concurrent_get_product_of_hidden_product_all_not_found` | `products` (product seeded hidden) | 1 waiting backend; 8 × 404; `product:{id}` absent |
| `Concurrent_search_misses_run_one_query` | `products` | 1 waiting backend; 8 × 200 equal; `search_seconds` count 1 |
| `Redis_down_concurrent_searches_merge_on_request_hash` | `products`; host with `Catalog:Redis` = `127.0.0.1:1,abortConnect=false,connectTimeout=200` (as in `SearchTests.Redis_down_search_still_served`) | 8 identical + 1 with another `page_size` → 2 waiting backends; all 200; `search_seconds` count 2 |

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test src/Catalog/Bloom.Catalog.Tests --filter "FullyQualifiedName~ReadCacheTests"`
Expected: FAIL (8 waiting backends instead of 1).

- [ ] **Step 3: Implement `CatalogCache.LoadOnceAsync` and adopt it** at the three call sites as listed.

- [ ] **Step 4: Run to verify they pass**

Run: `dotnet test src/Catalog/Bloom.Catalog.Tests` (whole module: `SearchTests`, `ProductPageTests`, `CategoryTests`, `PagingTests` cover the unchanged behaviour)
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Catalog/Bloom.Catalog/Caching/CatalogCache.cs src/Catalog/Bloom.Catalog/Services/PublicService.cs src/Catalog/Bloom.Catalog.Tests/ReadCacheTests.cs
git commit -m "feat(catalog): merge concurrent misses of categories, product and search"
```

---

## After the tasks

- Full verification: `dotnet build -c Release` and `dotnet test --no-build -c Release --max-parallel-test-modules 2` (CI's commands; all 7 services' cache tests must stay green).
- Final review step 0: the spec's §Docs edits, as built.
