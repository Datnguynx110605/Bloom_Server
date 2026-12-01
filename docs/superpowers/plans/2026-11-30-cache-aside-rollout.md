# Cache-aside Read Caches Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Serve the 20 read endpoints of the spec's scope table from each service's Redis (cache-aside), delete the affected keys after every write that changes them, and measure hit/miss per endpoint.

**Architecture:** One plumbing class `ReadCache` in `Bloom.Shared` (get-or-load of protobuf values, string keys and hash fields, fire-and-forget delete, `<service>_read_seconds` histogram, Redis failure = miss). Each service owns its key names and its invalidation. Writes inside an explicit EF transaction (API writes in `BeginTransactionAsync`, every consumer via `ConsumerHost`) queue deletes with `AfterCommit.Add(...)`; writes outside one delete right after the statement returns. Catalog keeps its `CacheInvalidation` collector and extends it.

**Tech Stack:** .NET 10, EF Core + Npgsql, StackExchange.Redis 3.4.29 (central pin), Google.Protobuf, xUnit v3, Testcontainers (Postgres, Redis 8.2.3, RabbitMQ).

**Spec:** `docs/superpowers/specs/2026-11-30-cache-aside-rollout-design.md`

## Global Constraints

- TTL (D3): **10 min** for public and staff views (`ReadCache.Shared`), **60 s** for per-user data (`ReadCache.PerUser`).
- Only secrets are never cached (D1): credentials, tokens, verification codes, payment data. Payment is untouched.
- Out of scope, stay on Postgres (D8 + spec Non-goals): `AdminGetLaunch`, `ListStockLevels`, `GetLedger`, `SearchOrders`, `ListCoupons`, `GetPricing`, `GetSku`, `LockSkuForStock` (as a read), `GetAvailability`, `ReserveStock`, `HoldAllocation`, `HasUnsettledOrders`, waiting-room join/status, idempotency lookups.
- Cache deletes are fire-and-forget (`CommandFlags.FireAndForget`), never awaited, never logged on failure (D9). No extra awaited Redis round trip on any write path.
- No race guard (D2); TTL bounds staleness. Hash TTL is set only when the hash is created (`EXPIRE … NX`).
- A Redis failure never fails a request: a failed GET is a miss **and** suppresses the SET.
- A service caches only rows it owns (HLD §6, HLD-ADR-004). Live data from other services (prices, availability) is never cached.
- Nothing derived from `now()` is frozen in a cached value, except `GetCoverage`, whose entry TTL is capped at `ends_at − now` (spec scope table).
- Do not cache inside helpers that writers also call (e.g. Catalog `LoadProductAsync`): cache only in the read handler.
- No response content, error code, paging or masking changes.
- Redis connection options in every service = Catalog's today: `AbortOnConnectFail = false`, `ConnectTimeout = AsyncTimeout = SyncTimeout = 1000` ms.
- No change to `doc/` during tasks. Design docs are updated at Final review step 0 (spec §Docs, owner-approved with the spec).
- Never run `colima`; clean up every container a test run leaves behind.

## Rulings made while planning (owner may overrule at plan review)

- R1: `deploy/compose/docker-compose.yml` is the dev infra file with one shared `redis` and no per-service Redis entries, so it is unchanged. The new `order-redis`, `inventory-redis`, `fulfillment-redis` go in `deploy/loadtest/docker-compose.yml` (where every `<service>-redis` lives) and `deploy/e2e/docker-compose.yml` (CPU-cap reset lines).
- R2: Catalog does not implement `IAfterCommitContext`. Its new keys are deleted by the existing `CacheInvalidation` collector (same post-commit semantics), extended to the new keys.
- R3: Catalog's `catalog_read_seconds` histogram moves from the `Bloom.Catalog` meter to the shared `ReadMetrics` (same name, same `endpoint`/`cache` tags), so Catalog's old and new reads record into one instrument. `catalog_cache_hit_ratio` keeps its three kinds; the new Catalog endpoints do not feed it.
- R4: `ListReviews` customer variant and anonymous variant use separate hashes (different TTLs, spec Design); staff callers get the anonymous variant (they get no `MyReview` today).
- R5: Launch does not implement `IAfterCommitContext`. Every `launches` writer already calls `StateCache.DropAsync` right after its commit; that call becomes fire-and-forget `Drop` and also deletes the admin list key. `CreateLaunch` (no explicit tx) calls it after `SaveChanges`.
- R6: Launch keeps its own Redis connection options (`BacklogPolicy.FailFast`, default timeouts). It serves the waiting room hot path (~20k reads/s); FailFast already makes a down Redis fail at once, so the admin-list fallback is fast. The spec's "copy Catalog's options" applies to the other six services. *(revises a Claude's call in the spec)*
- R7: Test hosts of Identity, Launch, Order, Inventory and Fulfillment get their own logical Redis database (Catalog's pattern: container `--databases 4096`, `NextRedisDatabase()`, `RedisConnectionString(n)`, `t.Redis` = the host's database), because their new keys are global (no random id) and would leak between parallel test hosts. Notification keeps one shared database (its new keys all carry a random account id).
- R8: Writers that only insert a row no cached read could have seen yet need no delete, because NOT_FOUND is never cached: Identity `CompleteSignUp`, Order checkout claim, Inventory receipt and new-serial adjustment.
- R9: Identity has no account-deleted consumer (it publishes the event). `DeleteAccount` runs in the API in a transaction and deletes its own keys. Identity worker mode still needs Redis, for `AuditConsumer`.
- R10: Order's checkout pricing read of `express_fee_cents` (`CheckoutService.cs:172`) stays live; only the admin `GetCheckoutSettings` handler is cached.

## Test gotchas (all tasks)

- Test-side writes (`t.NewDb()`, `Seed.*` direct SQL, `AgeAsync`, `t.SqlAsync`, E2E `Db.BackdateAsync`) bypass invalidation. A test that reads a cached endpoint, writes directly, then reads again must delete the key itself (or read only after the direct write). Fix existing tests that break this way by deleting the key in the test, never by weakening the cache.
- TTLs are real Redis time; the `FakeTimeProvider` does not move them.
- `AfterCommit.Add` must be called after `BeginTransactionAsync` (the interceptor clears queued actions when a transaction starts).

## Review Focus

1. A writer the map misses (or a new one) leaves a stale read for up to the TTL. Each task's writer table is the checklist; the reviewer checks every `ExecuteUpdate`/`ExecuteDelete`/`SaveChanges`/raw SQL touching a cached table against it (`grep` per table).
2. Per-user data served to the wrong user: Order `GetOrder` customer hit and Fulfillment `GetCoverage` customer hit must check ownership from the cached value and return the same NOT_FOUND as today; `ListReviews` `MyReview` must never leak across customers. Tests: Task 6 `Get_order_cached_for_owner_is_not_found_for_another_customer`, Task 8 `Coverage_cached_for_owner_is_not_found_for_another_customer`, Task 2 `List_reviews_customer_variant_carries_my_review_and_is_per_user`.
3. A cached value that freezes the clock: `GetCoverage` `active` past `ends_at`. Test: Task 8 `Active_coverage_entry_expires_by_ends_at`.
4. Redis down or slow must not fail or slow any read or write beyond the ~1 s connect/timeout budget (writes: not at all, deletes are fire-and-forget). Tests: each task's `Redis_down_*` test covers reads and one write.
5. Rolled-back work must not leave its deletes queued for a later transaction, and deletes queued before a transaction began are lost. Test: Task 1 `Delete_after_commit_runs_on_commit_only`.

---

## Task 1: Shared `ReadCache`, `ReadMetrics`, `BloomRedis`

**Files:**
- Create: `src/Shared/Bloom.Shared/Caching/ReadCache.cs` (`ReadCache`, `ReadMetrics`, `BloomRedis`, `AddBloomReadCache`)
- Modify: `src/Shared/Bloom.Shared/Bloom.Shared.csproj` (add `<PackageReference Include="StackExchange.Redis" />`)
- Modify: `src/Shared/Bloom.Shared.Tests/Bloom.Shared.Tests.csproj` (add `Testcontainers.Redis`)
- Test: `src/Shared/Bloom.Shared.Tests/ReadCacheTests.cs` (own `RedisContainer` `redis:8.2.3`, started in the class's `IAsyncLifetime`; use an existing message from `Protos/test.proto` as the value type)

**Interfaces:**
- Produces (namespace `Bloom.Shared.Caching`):
  - `public sealed class ReadCache(IConnectionMultiplexer redis, ReadMetrics metrics)`
    - `public static readonly TimeSpan Shared = TimeSpan.FromMinutes(10);` `public static readonly TimeSpan PerUser = TimeSpan.FromSeconds(60);`
    - `Task<T> GetOrLoadAsync<T>(string endpoint, string key, MessageParser<T> parser, TimeSpan ttl, Func<Task<T>> load) where T : class, IMessage<T>`
    - `Task<T> GetOrLoadAsync<T>(string endpoint, string key, MessageParser<T> parser, Func<T, TimeSpan> ttl, Func<Task<T>> load)` — a TTL `<= 0` stores nothing.
    - `Task<T> GetOrLoadFieldAsync<T>(string endpoint, string hash, string field, MessageParser<T> parser, TimeSpan ttl, Func<Task<T>> load)` — `HSET` then `EXPIRE hash ttl NX` (`ExpireWhen.HasNoExpiry`).
    - `void Delete(params RedisKey[] keys)` — one `KeyDelete(keys, CommandFlags.FireAndForget)`; no-op for zero keys; swallows `RedisException` and `TimeoutException`.
    - `void DeleteAfterCommit(IAfterCommitContext context, params RedisKey[] keys)` — `context.AfterCommit.Add(() => { Delete(keys); return Task.CompletedTask; })`. The write-path rule: inside an explicit transaction use this; outside one call `Delete` right after the statement.
    - `static string Field(IMessage request)` — lower-hex SHA-256 of `request.ToByteArray()` (same encoding as `CatalogCache.SearchKey`).
  - `public sealed class ReadMetrics(IMeterFactory meterFactory, BloomOptions options)` — histogram `$"{options.ServiceName}_read_seconds"`, unit `s`, on meter `BloomMetrics.MeterName`; `public void Record(string endpoint, bool hit, double seconds)` with tags `endpoint`, `cache` = `hit` | `miss`.
  - `public static class BloomRedis { public static IConnectionMultiplexer Connect(string configuration); }` — `ConfigurationOptions.Parse` + the Global Constraints options (copy `CatalogApp.cs:66-71`, incl. its comments).
  - `public static IServiceCollection AddBloomReadCache(this IServiceCollection services)` — singletons `ReadMetrics` and `ReadCache`; the service registers `IConnectionMultiplexer` itself.
- Rules inside `GetOrLoad*`: GET → hit: parse, record hit, return. Miss: `await load()`, SET with TTL unless the GET failed, record miss, return. A failure is `RedisException or TimeoutException` (`RedisTimeoutException` derives from `TimeoutException`). An exception from `load` propagates; nothing is stored and nothing is recorded. Elapsed time covers the whole call (`Stopwatch.GetTimestamp`).

- [ ] **Step 1: Write the failing tests** in `ReadCacheTests.cs`:
  - `Miss_loads_stores_with_ttl_then_hit_skips_load` — first call runs `load` once; key exists with `0 < TTL <= 60s` for `PerUser`; second call returns an equal value and `load` count stays 1.
  - `Hash_fields_share_one_delete` — two fields of one hash filled; `Delete(hash)`; both calls load again.
  - `Hash_ttl_is_set_once` — fill field `a` (TTL 60 s), `KeyExpire(hash, 5s)` by hand, fill field `b`; hash TTL is still `<= 5s`.
  - `Ttl_func_zero_or_negative_stores_nothing` — `Func<T,TimeSpan>` returning `TimeSpan.Zero` → key does not exist after the call.
  - `Load_exception_propagates_and_stores_nothing`.
  - `Redis_down_reads_through_and_delete_does_not_throw` — multiplexer from `BloomRedis.Connect("127.0.0.1:1,connectTimeout=200")`; `GetOrLoadAsync` returns the loaded value on two calls (`load` count 2); `Delete("k")` returns without throwing in under 100 ms.
  - `Hit_and_miss_are_recorded` — with `MetricCapture` and `ServiceName = "svc"`: `svc_read_seconds` has one `cache=miss` and one `cache=hit` sample tagged `endpoint=e`.
  - `Delete_after_commit_runs_on_commit_only` — with `TestDbContext` + `AfterCommitInterceptor` (pattern `AfterCommitTests.cs`): key set; begin tx, `DeleteAfterCommit(ctx, key)`, rollback → key still exists; begin tx, `DeleteAfterCommit`, commit → key gone.
- [ ] **Step 2: Run** `dotnet test src/Shared/Bloom.Shared.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected: build FAIL (`ReadCache` not defined).
- [ ] **Step 3: Implement** `ReadCache.cs` per the Interfaces block; add the package references.
- [ ] **Step 4: Run** the same filter — expected: PASS (8 tests).
- [ ] **Step 5: Commit** `feat(shared): ReadCache cache-aside helper and read metric`

---

## Task 2: Catalog — `ListReviews`, `AdminListProducts`, `AdminGetProduct`, `AdminListReviews`

**Files:**
- Modify: `src/Catalog/Bloom.Catalog/CatalogApp.cs:66-73` (use `BloomRedis.Connect`, call `AddBloomReadCache()`)
- Modify: `src/Catalog/Bloom.Catalog/Caching/CatalogCache.cs` (new key helpers; `InvalidateAsync` → fire-and-forget `Invalidate`)
- Modify: `src/Catalog/Bloom.Catalog/Caching/CacheInvalidation.cs:35-39` (call `Invalidate`, no await)
- Modify: `src/Catalog/Bloom.Catalog/Observability/CatalogMetrics.cs` (drop own `_read`; record through `ReadMetrics`)
- Modify: `src/Catalog/Bloom.Catalog/Services/PublicService.cs:79` (`ListReviews`), `Services/AdminService.Products.cs:141,149`, `Services/AdminService.Reviews.cs:25`
- Modify (writer gaps): `Services/AdminService.Products.cs:57`, `Services/AdminService.Images.cs:44`, `Services/AdminService.Skus.cs:190`, `Services/CustomerService.cs:60,95`, `Services/InternalService.cs:82`, `Consumers/AccountDeletedConsumer.cs:17`, `Worker/ImageCleanupJob.cs:8,34-35,48`
- Test: `src/Catalog/Bloom.Catalog.Tests/ReadCacheTests.cs` (new); existing `ProductPageTests`, `SearchTests`, `CategoryTests`, `ReviewTests` must still pass.

**Interfaces:**
- Consumes: Task 1 `ReadCache`, `ReadMetrics`, `BloomRedis`, `AddBloomReadCache`.
- Keys (static helpers on `CatalogCache`), all values protobuf:

| Endpoint (`endpoint` tag) | Key | TTL | Field |
|---|---|---|---|
| `AdminGetProduct` (`admin_get_product`) | string `admin:product:{id}` | Shared | — |
| `AdminListProducts` (`admin_list_products`) | hash `admin:products` | Shared | `ReadCache.Field(request)` |
| `AdminListReviews` (`admin_list_reviews`) | hash `admin:reviews` | Shared | `ReadCache.Field(request)` |
| `ListReviews`, anonymous or staff caller (`list_reviews`) | hash `reviews:{productId}` | Shared | `ReadCache.Field(request)` |
| `ListReviews`, customer caller (`list_reviews`) | hash `reviews:{productId}:customer` | PerUser | `{accountId}:{ReadCache.Field(request)}` |

- `CatalogCache.Invalidate(IReadOnlyCollection<Guid> products, bool categories, bool listings)` (replaces `InvalidateAsync`): for each product deletes `product:{id}`, `admin:product:{id}`, `reviews:{id}`, `reviews:{id}:customer`; if any product, also `admin:products` and `admin:reviews`; `categories` → `categories`; `listings` → `INCR catalog:version` with `CommandFlags.FireAndForget`. One `ReadCache.Delete` call. Never throws, never logs (D9).
- The cache wraps only the handler bodies (`AdminGetProduct` at `AdminService.Products.cs:141-147`, not `LoadProductAsync`). `ListReviews` NOT_FOUND (hidden product) is thrown by the loader and so never cached.

**Writer map** (IN-TX = explicit transaction, deletes via `CacheInvalidation` at commit; OUT = delete directly after the statement with `CatalogCache.Invalidate`):

| Writer | file:line | Affects | Tx | Change |
|---|---|---|---|---|
| UpdateProduct, ChangeStatus (publish/archive/reactivate), SetOptions, CreateSku, Update/SetSkuPrice/SetSkuActive, ConfirmImage, ReorderImages, DeleteImage | `AdminService.Products.cs:102,135`; `AdminService.Skus.cs:97,132,215`; `AdminService.Images.cs:69,99,115` (via `InvalidateProductAsync` `Skus.cs:221-228`) | AGP, ALP, LR (visibility) | IN-TX | none (already `Product(id)` + `Listings()`) |
| HideReview / UnhideReview, review create, rating-changing edit/delete | `AdminService.Reviews.cs:76`; `CustomerService.cs:84,100,61` (via `ChangeRatingAsync` `:112-117`) | LR, ALR, AGP | IN-TX | none |
| `LaunchStageChangedConsumer` | `Consumers/LaunchStageChangedConsumer.cs:41-42` | LR, ALP, AGP | IN-TX (ConsumerHost) | none |
| CreateProduct | `AdminService.Products.cs:57` | ALP, AGP | IN-TX | add `invalidation.Product(row.Id)`; drop the "nothing to invalidate" comment |
| CreateImageUpload | `AdminService.Images.cs:44` | AGP | IN-TX | add `invalidation.Product(productId)` |
| SetPlanEligibility | `AdminService.Skus.cs:190` | AGP (plan), ALP | IN-TX | add `invalidation.Product(planId)` |
| UpsertMyReview edit (text-only, or hidden review) | `CustomerService.cs:94-95` | LR, ALR | IN-TX | `invalidation.Product(productId)` unconditionally |
| DeleteMyReview (hidden review) | `CustomerService.cs:60` | LR, ALR | IN-TX | `invalidation.Product(productId)` unconditionally |
| `AccountDeletedConsumer` reviews anonymise | `Consumers/AccountDeletedConsumer.cs:17` | LR, ALR | IN-TX (ConsumerHost) | `RETURNING product_id` (`db.Database.SqlQuery<Guid>`), `invalidation.Product(p)` per distinct id |
| `LockSkuForStock` serialized lock | `Services/InternalService.cs:82` | AGP | OUT (no tx by design) | `RETURNING id`, then `cache.Invalidate([id], false, false)` |
| `ImageCleanupJob` stale pending images | `Worker/ImageCleanupJob.cs:34-35,48` | AGP | OUT | also select `ProductId`; after `ExecuteDeleteAsync`, `cache.Invalidate(distinct productIds, false, false)`; fix class comment `:8` |
| `ReviewerNameConsumer`, `OrderDeliveredConsumer`, category create/update | — | none of the four | — | none |

- [ ] **Step 1: Write the failing tests** in `Bloom.Catalog.Tests/ReadCacheTests.cs` (copy patterns: hit/miss metrics `ProductPageTests.cs:185`; key exists → write → key gone `ProductPageTests.cs:91-107`; consumer `ConsumerTests.cs:147-161` with `Consume.Async`; Redis down `ProductPageTests.cs:200` with `Config["Catalog:Redis"] = "127.0.0.1:1,abortConnect=false,connectTimeout=200"`):
  - `Admin_get_product_hit_then_miss_metrics` — two GETs → `catalog_read_seconds` one `miss`, one `hit`, `endpoint=admin_get_product`; `admin:product:{id}` exists.
  - `Admin_get_product_serves_cache_until_write` — GET; change `products.name` by direct SQL; GET returns the old name; `UpdateProduct` via API; key gone; GET returns the API value.
  - `Create_image_upload_and_lock_and_cleanup_drop_admin_product` — `admin:product:{id}` set by a GET is gone after each of: `CreateImageUpload`; internal `LockSkuForStock` (OUT path); `ImageCleanupJob` run on a backdated pending image (OUT path).
  - `Admin_list_products_dropped_by_create_product` — GET list fills `admin:products`; `CreateProduct`; hash gone; list now contains the new product.
  - `Admin_list_reviews_and_list_reviews_dropped_by_text_only_edit` — fill `admin:reviews` and `reviews:{p}`; customer edits only text; both hashes gone.
  - `Delete_hidden_review_drops_review_lists`.
  - `List_reviews_customer_variant_carries_my_review_and_is_per_user` — customer A and B read page 1; each sees only their own `MyReview`; field `{A}:…` exists in `reviews:{p}:customer` with hash TTL `<= 60s`; anonymous read fills `reviews:{p}` with TTL `> 60s`.
  - `Account_deleted_consumer_drops_review_lists` — via `Consume.Async<AccountDeletedConsumer>`; lists show "Former customer" right after.
  - `Launch_stage_change_drops_list_reviews` — fill `reviews:{p}` and `admin:products`; `LaunchStageChangedConsumer` via `Consume.Async` → both gone.
  - `Redis_down_new_reads_still_served` — all four endpoints answer 200 with Redis unreachable.
- [ ] **Step 2: Run** `dotnet test src/Catalog/Bloom.Catalog.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement** the Interfaces block and the writer-map "Change" column. `CatalogMetrics` constructor takes `ReadMetrics`; `Read()` calls `readMetrics.Record(...)` then the hit-ratio counters (unchanged `Kinds`).
- [ ] **Step 4: Run** `dotnet test src/Catalog/Bloom.Catalog.Tests` — expected: all PASS (new + existing).
- [ ] **Step 5: Commit** `feat(catalog): cache admin product/review views and review pages`

---

## Task 3: Identity — `GetMe`, `ListAddresses`, `ListStaff`, `QueryAuditLog`

**Files:**
- Modify: `src/Identity/Bloom.Identity/IdentityApp.cs:46` (interceptor), `:79-84` (move the `IConnectionMultiplexer` registration out of `if (api)`, use `BloomRedis.Connect`, `AddBloomReadCache()`)
- Modify: `src/Identity/Bloom.Identity/IdentityOptions.cs:54-56` (`Identity:Redis` required in both modes)
- Modify: `src/Identity/Bloom.Identity/Data/IdentityDbContext.cs:10-11` (`IAfterCommitContext`, `public AfterCommitActions AfterCommit { get; } = new();`)
- Create: `src/Identity/Bloom.Identity/Caching/CacheKeys.cs` (static key helpers)
- Modify: handlers `Services/AccountService.cs:37-55,120-126`, `Services/AdminService.cs:48-70,139-185`; writers per the table
- Modify tests infra: `Bloom.Identity.Tests/Infrastructure/Containers.cs` (`--databases 4096`, `RedisConnectionString(int)`, `NextRedisDatabase()`), `TestIdentity.cs:59` (per-host database, expose `Redis`), and the 7 test usages of `containers.Redis.GetDatabase()` (`SignInTests`, `StaffAdminTests`, `SignUpTests`, `AccountTests`) → the host's `t.Redis` (R7)
- Test: `src/Identity/Bloom.Identity.Tests/ReadCacheTests.cs`

**Interfaces:**
- Consumes: Task 1 (`ReadCache`, `DeleteAfterCommit`, `BloomRedis`, `AddBloomReadCache`).
- Keys: `me:{accountId}` string, PerUser, `get_me` · `addresses:{accountId}` string, PerUser, `list_addresses` · `staff` string, Shared, `list_staff` · `audit` hash, Shared, field `ReadCache.Field(request)`, `query_audit_log`. Metric `identity_read_seconds`.

**Writer map** (IN-TX → `cache.DeleteAfterCommit(db, …)` after the tx begins; OUT → `cache.Delete(…)` right after the save/statement):

| Writer | file:line | Keys | Tx |
|---|---|---|---|
| SignInWithGoogle (link path) | `Services/AuthService.cs:152`, save `:155` | `me:{id}` | OUT |
| ResetPassword | `AuthService.cs:179` (tx `:180-183`) | `me:{id}` | IN-TX |
| ConfirmEmailChange | `AccountService.cs:89-92` | `me:{id}` | OUT |
| LinkGoogle / UnlinkGoogle | `AccountService.cs:103-104` / `:115-116` | `me:{caller}` | OUT |
| UpsertAddress (incl. default clearing) | `AccountService.cs:142-176` | `addresses:{caller}` | IN-TX |
| DeleteAddress | `AccountService.cs:184` (lone `ExecuteDelete`) | `addresses:{caller}` | OUT |
| DeleteAccount | `AccountService.cs:212-226` | `me:{id}`, `addresses:{id}` | IN-TX |
| ChangeStaffRole | `AdminService.cs:77-86` (not the no-op return `:79`) | `me:{target}`, `staff`, `audit` | IN-TX |
| DeactivateStaff / ReactivateStaff / ResetStaffMfa | `AdminService.cs:94-102` / `:110-117` / `:125-134` | `staff`, `audit` | IN-TX |
| InviteStaff | `AdminService.cs:42-44` | `audit` | OUT |
| VerifyStaffMfa (`last_sign_in_at`) | `Services/StaffService.cs:41-42` | `staff` | OUT |
| AcceptStaffInvitation / MFA re-enrol | `StaffService.cs:70-90` / `:103-109` | `staff` | IN-TX |
| `AuditConsumer` insert | `Audit/AuditConsumer.cs:24-30`, only when the insert count is 1 | `audit` | IN-TX (ConsumerHost, worker) |
| CompleteSignUp, ChangePassword, credential rehash, customer SignIn, `CleanupJob`, `RevokeAllAsync` | — | none (R8, or not returned) | — |

- [ ] **Step 1: Write the failing tests** in `ReadCacheTests.cs`:
  - `Get_me_hit_then_miss_metrics` — two `GET /api/me` → `identity_read_seconds` one miss, one hit, `endpoint=get_me`; `me:{id}` TTL `<= 60s`.
  - `Get_me_dropped_by_email_change_and_google_unlink` (OUT paths) — after each write the next `GetMe` shows the new value.
  - `List_addresses_dropped_by_upsert_and_delete` — upsert (IN-TX) and delete (OUT) each remove `addresses:{id}`.
  - `Delete_account_drops_me_and_addresses`.
  - `List_staff_dropped_by_role_change_and_staff_sign_in` — `staff` gone after `ChangeStaffRole`; refilled; gone after a staff MFA sign-in.
  - `Query_audit_log_pages_cached_and_dropped_by_audit_consumer` — two different filters fill two fields of `audit`; run `AuditConsumer` from the host's services in its own scope and transaction, then commit (add `Infrastructure/Consume.cs`, a copy of `Bloom.Notification.Tests/Infrastructure/Consume.cs:17-29`) → `audit` gone; a duplicate message (insert count 0) leaves a refilled `audit`.
  - `Worker_mode_connects_redis` — a worker host resolves `ReadCache`; `Identity:Redis` missing in worker mode fails validation.
  - `Redis_down_reads_and_writes_still_work` — `Identity:Redis = "127.0.0.1:1,connectTimeout=200"`: `GetMe`, `ListStaff` answer; `DeleteAddress` succeeds.
- [ ] **Step 2: Run** `dotnet test src/Identity/Bloom.Identity.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement** per Interfaces and the writer map; update test infra per R7.
- [ ] **Step 4: Run** `dotnet test src/Identity/Bloom.Identity.Tests` — expected all PASS (incl. `ShellTests`, which may need `Identity:Redis` in its worker config).
- [ ] **Step 5: Commit** `feat(identity): cache profile, addresses, staff list and audit log`

---

## Task 4: Launch — `AdminListLaunches`

**Files:**
- Modify: `src/Launch/Bloom.Launch/WaitingRoom/StateCache.cs:54-64` (`DropAsync` → `void Drop(Guid launchId)`), `WaitingRoom/RedisKeys.cs` (add `AdminLaunches = "admin:launches"`)
- Modify: `src/Launch/Bloom.Launch/LaunchApp.cs:49-56` (keep its connection options, R6; add `AddBloomReadCache()`)
- Modify: `Services/AdminService.cs:61-78` (handler), `:48-50` (CreateLaunch), drop call sites `:96,:124,:308`, `Worker/AdmissionWorker.cs:111`, `Worker/StageScheduler.cs:78`
- Modify tests infra: `Bloom.Launch.Tests/Infrastructure/Containers.cs:17` (`--databases 4096`, `RedisConnectionString(int)`, `NextRedisDatabase()`), `TestLaunch.cs:90,123,132` (per-host database; `t.Redis` = that database; R7)
- Test: `src/Launch/Bloom.Launch.Tests/ReadCacheTests.cs`

**Interfaces:**
- Consumes: Task 1 `ReadCache`.
- Key: hash `admin:launches`, Shared, field `$"{size}|{request.PageToken}"` with the normalized size (0 → 20), `endpoint=admin_list_launches`. Validation errors (bad size/token) are thrown before the cache. Metric `launch_read_seconds`.
- `StateCache.Drop(Guid launchId)`: one `ReadCache.Delete(RedisKeys.State(launchId), RedisKeys.AdminLaunches)`; never awaited, never logged (D9). It stays called right after each commit (R5).

**Writer map** (all `launches`-row writers; nothing else writes `launches`):

| Writer | file:line | Path |
|---|---|---|
| CreateLaunch | `Services/AdminService.cs:48-50` | OUT (implicit tx) → `Drop(id)` after `SaveChangesAsync` (new) |
| AddLaunchProduct / AddLaunchSku | `AdminService.cs:88-96` / `:115-124` | after commit → `Drop` (existing site) |
| SetAllocation, SetPurchaseLimit, SetReleaseDate, SetLaunchTime, SetAdmissionRate, PublishLaunch | `EditAsync` `AdminService.cs:293-310` | after commit `:308` (existing site) |
| `StageScheduler.TransitionAsync` | `Worker/StageScheduler.cs:64-78` | after commit `:78` (existing site, worker) |
| `AdmissionWorker.TryCloseAsync` | `Worker/AdmissionWorker.cs:141-146`, drop `:111` | after commit (existing site, worker) |

- [ ] **Step 1: Write the failing tests**:
  - `Admin_list_launches_hit_then_miss_metrics` — `launch_read_seconds` one miss, one hit; `admin:launches` TTL `> 60s` and `<= 600s`.
  - `Create_launch_drops_admin_list` — list, create, list shows the new launch.
  - `Edit_and_scheduler_drop_admin_list` — `SetLaunchTime` (API) and `t.RunSchedulerAsync()` stage change (worker) each remove `admin:launches`.
  - `Redis_down_admin_list_still_served` — `Launch:Redis = "127.0.0.1:1,connectTimeout=500"`: list answers 200.
  - Update the existing `DropAsync` tests (`AdminEditTests.cs:361-374` pattern) for the fire-and-forget `Drop`: a failed drop no longer logs a warning.
- [ ] **Step 2: Run** `dotnet test src/Launch/Bloom.Launch.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement** per Interfaces and the writer map; test infra per R7.
- [ ] **Step 4: Run** `dotnet test src/Launch/Bloom.Launch.Tests` — expected all PASS.
- [ ] **Step 5: Commit** `feat(launch): cache the admin launch list`

---

## Task 5: Notification — `ListNotifications`, `GetUnreadCount`

**Files:**
- Modify: `src/Notification/Bloom.Notification/NotificationApp.cs:45-50` (`BloomRedis.Connect`, `AddBloomReadCache()`)
- Modify: `Services/CustomerService.cs:23-50` (handlers), `:59-60` (MarkRead), `:68-69` (MarkAllRead); `Consumers/EventConsumer.cs:131-140` (account deleted), `:168-180` (Notify)
- Test: `src/Notification/Bloom.Notification.Tests/ReadCacheTests.cs` (shared Redis is fine, R7)

**Interfaces:**
- Keys: hash `notifications:{accountId}`, PerUser, field `ReadCache.Field(request)`, `endpoint=list_notifications` · string `unread:{accountId}`, PerUser, `endpoint=get_unread_count`. Every writer deletes both. Metric `notification_read_seconds`.

**Writer map:**

| Writer | file:line | Path |
|---|---|---|
| `Notify` insert | `Consumers/EventConsumer.cs:168-174`, only when `created.Count == 1` (next to the push at `:175-180`) | IN-TX (ConsumerHost) → `DeleteAfterCommit` |
| Account deleted | `EventConsumer.cs:131-136` | IN-TX → `DeleteAfterCommit` |
| MarkRead / MarkAllRead | `Services/CustomerService.cs:59-60` / `:68-69` (lone `ExecuteUpdate`) | OUT → `Delete` right after the statement |
| `DailyPurge` | `Worker/DailyPurge.cs:45-47` | none: 60 s TTL bounds it (spec) |

- [ ] **Step 1: Write the failing tests**:
  - `Unread_count_and_list_hit_then_miss_metrics` — `notification_read_seconds` hit/miss per endpoint; both keys TTL `<= 60s`.
  - `Mark_read_drops_both_keys` and `Mark_all_read_drops_both_keys` — next reads show `read` / count 0.
  - `New_notification_drops_both_keys` — via `Consume.Async` of an order event: count goes up by 1 immediately.
  - `Duplicate_event_keeps_cache` — a duplicate (`ON CONFLICT DO NOTHING`) leaves the keys.
  - `Account_deleted_drops_both_keys`.
  - `Redis_down_reads_and_mark_read_still_work`.
- [ ] **Step 2: Run** `dotnet test src/Notification/Bloom.Notification.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test src/Notification/Bloom.Notification.Tests` — expected all PASS.
- [ ] **Step 5: Commit** `feat(notification): cache notification list and unread count`

---

## Task 6: Order — Redis infra + `GetCart`, `GetOrder`, `ListMyOrders`, `GetCheckoutSettings`

**Files:**
- Modify: `src/Order/Bloom.Order/Bloom.Order.csproj` (`StackExchange.Redis`), `OrderOptions.cs:6-34` (`public string Redis { get; set; } = "";`, `Require("Order:Redis", Redis)` in both modes), `appsettings.json` (`"Redis": "order-redis:6379"`)
- Modify: `OrderApp.cs:42` (singleton `AfterCommitInterceptor` + `AddInterceptors`, pattern `PaymentApp.cs:40-41`), register `IConnectionMultiplexer` via `BloomRedis.Connect(options.Redis)` in both modes, `AddBloomReadCache()`
- Modify: `Data/OrderDbContext.cs:10` (`IAfterCommitContext`)
- Create: `Caching/CacheKeys.cs`; `Protos/order_cache.proto` (internal, `GrpcServices="None"`): `message CachedCart { int64 version = 1; repeated CachedCartLine lines = 2; }` with the `CartLineRow` fields (`line_no, kind, sku_id, parent_line_no, quantity`)
- Modify: `Domain/Views.cs:47-69` (split `CartAsync` into `LoadCartRowsAsync` (DB, lines 49-52) and the live enrichment; writers keep calling `CartAsync` uncached), handlers `Services/CartService.cs:17-21`, `Services/CustomerService.cs:13-25`, `Services/StaffService.Orders.cs:14-19`, `Services/StaffService.Coupons.cs:119-123`
- Modify: `Domain/Transitions.cs` (inject `ReadCache`; `MoveAsync` also selects `account_id`; `MoveLockedAsync` takes `Guid accountId` and, on success, queues the order's keys) and its caller `Services/CheckoutService.cs:236` (pass `order.AccountId`)
- Modify: `deploy/loadtest/docker-compose.yml` (`Order__Redis: order-redis:6379` in `x-order-env`; `order-redis: *redis`), `deploy/e2e/docker-compose.yml` (`order-redis: {cpus: !reset null}`) (R1)
- Modify tests infra: `Bloom.Order.Tests.csproj` (`Testcontainers.Redis`), `Infrastructure/Containers.cs` (Redis `redis:8.2.3 --databases 4096`, Catalog pattern), `TestOrder.cs:114-124` (`["Order:Redis"]` per-host database; expose `Redis`)
- Test: `src/Order/Bloom.Order.Tests/ReadCacheTests.cs`

**Interfaces:**
- Keys (`CacheKeys`): `cart:{accountId}` string `CachedCart`, PerUser, `get_cart` · `order:{orderId}:customer` string `Order`, PerUser, `get_order` · `order:{orderId}:staff` string `Order`, Shared, `get_order` · hash `orders:{accountId}`, PerUser, field `$"{page}:{size}"` after `Inputs.Paging` normalization, `list_my_orders` · `checkout-settings` string, Shared, `get_checkout_settings`. Metric `order_read_seconds`.
- `GetCart`: cache only the `CachedCart` (DB rows); pricing (Catalog) and availability (Inventory) stay live on every call (CHK-R18). Empty cart (no lines) is cached too and still makes no upstream call.
- `GetOrder` customer: the loader uses today's scoped query (`OwnOrders`, NOT_FOUND for `creating`/foreign → not cached). On a hit, `order.AccountId != caller` → the same NOT_FOUND as today.
- Helper: `CacheKeys.Order(Guid orderId)` returns both `order:{id}:*` keys.

**Writer map** (all IN-TX; ConsumerHost for consumers; worker sweeps run inside a batch tx):

| Writer | file:line | Keys |
|---|---|---|
| Every status change (placement, checkout failure, cancel, payment succeeded, packing started, shipped, delivered, delivery failed, return decided, pre-order promotion, expiry and creating sweeps) | `Domain/Transitions.cs:51-68` (`MoveLockedAsync`) — one hook | `order:{id}:*`, `orders:{accountId}` |
| ReturnRequested / ReturnClosed (`version` bump) | `Consumers/FulfillmentConsumers.cs:75-80` / `:95-100` | `order:{id}:*` |
| ReturnDecided `returned_qty` | `FulfillmentConsumers.cs:125-126` | `order:{id}:*` |
| RefundCompleted `refunded_cents` | `Consumers/SagaConsumers.cs:46-47` | `order:{id}:*` |
| StockAllocated `stock_allocated`, `version` | `Consumers/PreorderConsumers.cs:26-27` | `order:{id}:*` |
| LaunchStageChanged batch `launch_released`, `version` | `PreorderConsumers.cs:65-70` (own batch tx `:62`, use the `RETURNING` ids) | `order:{id}:*` per row |
| AccountDeleted `ship_to` masking | `Consumers/AccountDeletedConsumer.cs:20-25` → add `RETURNING id` | `order:{id}:*` per row |
| AccountDeleted cart delete | `AccountDeletedConsumer.cs:26-27` | `cart:{accountId}` |
| UpsertCartLine / RemoveCartLine | `Services/CartService.cs:53-74` / `:84-89` | `cart:{caller}` |
| Payment cart cleanup | `Consumers/PaymentConsumers.cs:81-82` | `cart:{order.AccountId}` |
| SetExpressFee | `Services/StaffService.Coupons.cs:131-138` | `checkout-settings` |
| Checkout claim (creating), payment id | `CheckoutService.cs:66-83`, `:279` | none (R8; `payment_id` not returned) |

- [ ] **Step 1: Write the failing tests**:
  - `Get_cart_caches_rows_but_prices_stay_live` — two `GetCart`: `order_read_seconds` miss then hit for `get_cart`; change the fake Catalog price between them → second response shows the new price.
  - `Cart_writes_drop_cart` — upsert line and remove line each remove `cart:{id}`; payment-succeeded consumer cart cleanup too.
  - `Get_order_cached_for_owner_is_not_found_for_another_customer` — owner reads (fills `order:{id}:customer`); another customer gets NOT_FOUND with today's message.
  - `Creating_order_is_not_cached_for_customer` — customer NOT_FOUND leaves no key; after placement the customer sees it.
  - `Status_change_drops_order_and_list` — `ListMyOrders` + `GetOrder` filled; `ShipmentShippedConsumer` via `Consume.Async` → both gone; next reads show `shipped`.
  - `Refund_completed_drops_order` — `refunded_cents` visible right after the consumer.
  - `Expiry_sweep_drops_order_and_list` — via `t.Sweeps().RunExpiryAsync()` (worker host).
  - `Account_deleted_masks_ship_to_in_cached_staff_view` — staff `GetOrder` filled; consumer → `[deleted]` on next read.
  - `Checkout_settings_cached_and_dropped_by_set_express_fee`.
  - `Redis_down_reads_and_checkout_still_work` — `Order:Redis = "127.0.0.1:1,connectTimeout=200"`: all four reads answer; an upsert cart line succeeds.
- [ ] **Step 2: Run** `dotnet test src/Order/Bloom.Order.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement** per Interfaces, the writer map and the infra files.
- [ ] **Step 4: Run** `dotnet test src/Order/Bloom.Order.Tests` — expected all PASS (`ShellTests` key-missing cases now include `Order:Redis`).
- [ ] **Step 5: Commit** `feat(order): Redis read caches for cart, orders and checkout settings`

---

## Task 7: Inventory — Redis infra + `GetSerial`

**Files:**
- Modify: `src/Inventory/Bloom.Inventory/Bloom.Inventory.csproj` (`StackExchange.Redis`), `InventoryOptions.cs:8-24` (`Redis`, required both modes), `appsettings.json` (`"Redis": "inventory-redis:6379"`), `InventoryApp.cs:40-41` (register `IConnectionMultiplexer` via `BloomRedis.Connect`, `AddBloomReadCache()`; `IAfterCommitContext` already there)
- Modify: `Services/WarehouseService.Reads.cs:76-88` (handler); writers per the table
- Modify: `deploy/loadtest/docker-compose.yml` (`Inventory__Redis: inventory-redis:6379` in `x-inventory-env`; `inventory-redis: *redis`), `deploy/e2e/docker-compose.yml` (`inventory-redis: {cpus: !reset null}`)
- Modify tests infra: `Bloom.Inventory.Tests.csproj` (`Testcontainers.Redis`), `Infrastructure/Containers.cs` (Redis, Catalog pattern), `TestInventory.cs:70-77` (`["Inventory:Redis"]` per-host database; expose `Redis`) (R7: tests reuse literal serials like `ABC123` across hosts)
- Test: `src/Inventory/Bloom.Inventory.Tests/ReadCacheTests.cs`

**Interfaces:**
- Key: `serial:{normalized}` string `SerialUnitView`, Shared, `endpoint=get_serial`; key built after `Inputs.Serial` normalization. NOT_FOUND not cached. Metric `inventory_read_seconds`.

**Writer map** (all IN-TX → `DeleteAfterCommit`):

| Writer | file:line | Serials |
|---|---|---|
| AdjustStock decrease / lost back in stock | `Services/WarehouseService.Adjustments.cs:44-47` / `:57-60` | `a.Serial` |
| Assign / Unassign / Replace serial | `Services/PackingService.cs:97-100` (`SetAsync`, one hook) | each serial set |
| `ShipmentShippedConsumer` | `Consumers/ShipmentShippedConsumer.cs:48-51` | bulk → add `RETURNING serial` |
| `ReleaseReservationConsumer` | `Consumers/ReleaseReservationConsumer.cs:66-69` | bulk → `RETURNING serial` |
| `LostInTransitConsumer` | `Consumers/LostInTransitConsumer.cs:52-55` | bulk → `RETURNING serial` |
| `CustomerReturnConsumer` | `Consumers/CustomerReturnConsumer.cs:29-33` | known |
| `ReturnedToSenderConsumer` | `Consumers/ReturnedToSenderConsumer.cs:40-44` | known |
| Receipt / new-serial adjustment | `WarehouseService.Receipts.cs:89-93`, `Adjustments.cs:67-73` | none (R8) |

Where a bulk statement's affected-row count is used afterwards, use the `RETURNING` list's count instead (same value).

- [ ] **Step 1: Write the failing tests**:
  - `Get_serial_hit_then_miss_metrics` — `inventory_read_seconds` miss then hit; key `serial:ABC123` for input `" abc123 "`.
  - `Adjustment_and_packing_drop_serial` — `AdjustStock` lost, then `AssignSerial` → each removes the key; reads show the new status.
  - `Shipped_consumer_drops_every_shipped_serial` — two assigned serials on one ref; `Consume.Async<ShipmentShippedConsumer>` → both keys gone.
  - `Rolled_back_consumer_keeps_serial_cached` — `Consume.Async(..., commit: false)` leaves the key.
  - `Redis_down_get_serial_still_served`.
- [ ] **Step 2: Run** `dotnet test src/Inventory/Bloom.Inventory.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test src/Inventory/Bloom.Inventory.Tests` — expected all PASS.
- [ ] **Step 5: Commit** `feat(inventory): Redis read cache for serial lookup`

---

## Task 8: Fulfillment — Redis infra + `ListMyReturns`, `ListReturns`, `GetCoverage`, `ListPackTasks`, `ListDeliveryFailures`

**Files:**
- Modify: `src/Fulfillment/Bloom.Fulfillment/Bloom.Fulfillment.csproj` (`StackExchange.Redis`), `FulfillmentOptions.cs:4-45` (`Redis`, required), `appsettings.json` (`"Redis": "fulfillment-redis:6379"`), `FulfillmentApp.cs:45` (interceptor, `BloomRedis.Connect`, `AddBloomReadCache()`), `Data/FulfillmentDbContext.cs:8` (`IAfterCommitContext`)
- Create: `Caching/CacheKeys.cs`; `Protos/fulfillment_cache.proto` (internal): `message CachedCoverage { Coverage coverage = 1; string account_id = 2; }`
- Modify: handlers `Services/CustomerService.cs:115,125`, `Services/WarehouseService.Returns.cs:19`, `Services/WarehouseService.Packing.cs:25`, `Services/SupportService.cs:142,277`; writers per the tables
- Modify: `deploy/loadtest/docker-compose.yml` (`Fulfillment__Redis: fulfillment-redis:6379` in `x-fulfillment-env`; `fulfillment-redis: *redis`), `deploy/e2e/docker-compose.yml` (`fulfillment-redis: {cpus: !reset null}`)
- Modify tests infra: `Bloom.Fulfillment.Tests.csproj` (`Testcontainers.Redis`), `Infrastructure/Containers.cs` (Catalog pattern), `TestFulfillment.cs:105-125` (`DefaultConfig` gains `Fulfillment:Redis`; per-host database; expose `Redis`; `ShellTests.cs:18` uses it)
- Test: `src/Fulfillment/Bloom.Fulfillment.Tests/ReadCacheTests.cs`

**Interfaces:**
- Keys (`CacheKeys`), page fields use the normalized `(skip, take)` from `Inputs.Paging`:
  - hash `returns:{accountId}`, PerUser, field `$"{skip}:{take}"`, `list_my_returns`
  - hash `returns`, Shared, field `$"{status}:{skip}:{take}"`, `list_returns`
  - hash `pack-tasks`, Shared, same field shape, `list_pack_tasks`
  - hash `delivery-failures`, Shared, same field shape, `list_delivery_failures`
  - `coverage:{serial}:customer` string `CachedCoverage`, PerUser, and `coverage:{serial}:staff` string `Coverage`, Shared, both `get_coverage`. Metric `fulfillment_read_seconds`.
- `GetCoverage`: the loader reads the coverage as staff does today (no ownership filter) plus `order_accounts.account_id` for the customer variant, and computes the status with DB `now()` as `Views.cs:131` does. TTL func: for a returned `active` coverage `min(variant TTL, ends_at − dbNow)`, else the variant TTL. Customer hit with `account_id != caller` → the same NOT_FOUND ("The coverage") as today. A missing serial is NOT_FOUND, not cached.
- Helpers on a singleton `public sealed class FulfillmentCache(ReadCache cache)` in `Caching/`, each queuing through `cache.DeleteAfterCommit(db, …)`: `void DropReturns(FulfillmentDbContext db, Guid accountId)` → `returns:{accountId}` + `returns`; `Task DropReturnAsync(FulfillmentDbContext db, Guid returnRequestId, CancellationToken ct)` selects `account_id` inside the tx, then `DropReturns`; `void DropCoverage(FulfillmentDbContext db, string serial)` → both coverage keys; `void DropPackTasks(FulfillmentDbContext db)`; `void DropFailures(FulfillmentDbContext db)`.

**Writer map** (every writer is IN-TX → `DeleteAfterCommit`):

| Writer | file:line | Keys |
|---|---|---|
| RequestReturn (+ plan-only decision) | `Services/CustomerService.cs:64-82` (`:97`, `:111`) | `returns:{caller}`, `returns` (+ coverage via RefundEngine row below) |
| Label worker `requested → label_issued`, return `label_url` | `Worker/LabelWorker.cs:70-75`, `:101` (tx `:55`) | `DropReturnAsync` |
| Shippo webhook `label_issued → in_transit` | `Services/ShippoWebhook.cs:164-167` | `DropReturnAsync` |
| Receive / inspect | `Services/WarehouseService.Returns.cs:40` (add `account_id` to `RETURNING`), `:90-110` | `DropReturns` / `DropReturnAsync` |
| DecideReturn | `Services/SupportService.cs:53` (add `account_id` to `RETURNING`), `:71-102` | `DropReturns` |
| Expiry sweep | `Worker/Sweeps.cs:79` (add `account_id` to `RETURNING`) | `DropReturns` |
| AccountDeleted expire returns | `Consumers/AccountDeletedConsumer.cs:42-44` | `DropReturns(payload account)` |
| Coverage insert (CompletePacking) | `Services/WarehouseService.Packing.cs:157` | `DropCoverage` per scanned serial |
| Coverage serial move (reship) | `WarehouseService.Packing.cs:182` | old and new serial |
| Delivered → active | `Services/ShippoWebhook.cs:198-201` (add `RETURNING serial`) | `DropCoverage` per row |
| Cancel pack task → coverage cancelled | `Services/InternalService.cs:45-48` (add `RETURNING serial`) | `DropCoverage` per row |
| `CancelCoverageAsync` / `ResolveFailureAsync` coverages | `Domain/RefundEngine.cs:133` / `:117` (add `RETURNING serial`) | `DropCoverage` per row |
| Pack task insert (only when inserted) | `Consumers/ReadyToFulfillConsumer.cs:25-35` | `pack-tasks` |
| Cancel pack task | `InternalService.cs:30-33` | `pack-tasks` |
| Start / scan / unassign / replace / complete packing | `WarehouseService.Packing.cs:47`, `:74`, `:95`, `:121`, `:144` | `pack-tasks` |
| Handover | `Domain/Handover.cs:21` (one hook for both callers) | `pack-tasks` |
| Reship task insert | `SupportService.cs:247-252` | `pack-tasks` |
| Failure upsert / dismiss | `Domain/Failures.cs:58` (`UpsertAsync`) / `:45` (`DismissAsync`) | `delivery-failures` |
| Resolve by refund / reship | `RefundEngine.cs:121-125` / `SupportService.cs:225-229` | `delivery-failures` |
| Marker insert, `ship_to` update, shipment voids, `order_accounts` writes | — | none (not in any response; `order_accounts.account_id` is written once) |

- [ ] **Step 1: Write the failing tests**:
  - `List_my_returns_hit_then_miss_and_dropped_by_label_worker` — `fulfillment_read_seconds` miss/hit; `Seed.RunLabelWorkerAsync` → `returns:{id}` gone, `label_url` visible.
  - `Staff_lists_dropped_by_their_writers` — `ListReturns` dropped by receive; `ListPackTasks` dropped by start packing and by `ReadyToFulfillConsumer`; `ListDeliveryFailures` dropped by the possibly-lost sweep and by dismiss.
  - `Coverage_cached_for_owner_is_not_found_for_another_customer` — owner reads (fills customer key); another customer gets NOT_FOUND "The coverage".
  - `Active_coverage_entry_expires_by_ends_at` — `ends_at` 3 s ahead (set before the first read): key TTL `<= 3s`; after it passes, read shows `expired`.
  - `Coverage_dropped_by_delivery_and_refund_cancel` — `pending_delivery` → webhook delivered → `active` read at once; refund cancel → `cancelled` at once.
  - `Redis_down_reads_and_packing_still_work`.
  - Existing `CoverageTests.D30_coverage_past_end_reads_expired` uses `AgeAsync` (test-side write): delete the coverage keys in that test after aging if it read before.
- [ ] **Step 2: Run** `dotnet test src/Fulfillment/Bloom.Fulfillment.Tests --filter "FullyQualifiedName~ReadCacheTests"` — expected FAIL.
- [ ] **Step 3: Implement** per Interfaces, writer map and infra files.
- [ ] **Step 4: Run** `dotnet test src/Fulfillment/Bloom.Fulfillment.Tests` — expected all PASS.
- [ ] **Step 5: Commit** `feat(fulfillment): Redis read caches for returns, coverage and staff lists`

---

## After the last task

Final review step 0 (workflow): update the design docs listed in spec §Docs as built (new `HLD-ADR-023`, HLD §9.5/§10, `08-catalog` §5/§6.3, Redis key tables and `<service>_read_seconds` in `06-identity`, `01-launch`, `09-notification`, new Redis sections in `03-order`, `02-inventory`, `05-fulfillment`, `00-reliability` read-cache section), including rulings R1–R10.
