# Cursor Pagination Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every paged list (the 16 rows of the spec's endpoint table) takes `page_size` + `page_token`, returns `next_page_token`, and reads one index seek plus `page_size + 1` rows; one shared token codec replaces the three hand-written ones.

**Architecture:** `Bloom.Shared.Paging.PageToken` encodes a tag + up to three typed key values as base64url and decodes them with the expected tag and types, throwing `InvalidPageTokenException` otherwise. Each service maps that exception to its own `VALIDATION_FAILED` on `page_token`, writes its own seek predicate (LINQ; raw SQL for search and notifications) and reads `size + 1` rows. New indexes come in one EF migration per service (order, fulfillment, catalog).

**Tech Stack:** .NET 10, gRPC + JSON transcoding (HLD-ADR-003), EF Core 10 + Npgsql, xUnit v3, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-01-cursor-pagination-design.md` (approved 2026-12-01)

## Global Constraints

- Request: `page_size` (0 = the list's default; outside `1..max` → `VALIDATION_FAILED` on `page_size`, today's message per service) + `page_token` (string, "" = first page). Response: `next_page_token`, "" = last page.
- Bad token (not base64url, wrong tag, wrong count or types of values, null where the key is not nullable, trailing bytes, ticks out of range) → `VALIDATION_FAILED`, field `page_token`, message exactly **"The page token is not valid."** (`PageToken.InvalidMessage`) in every service.
- A token does not record filters; a token reused under other filters returns the page after its key, no error.
- No `count(*)` anywhere: `total` is dropped from every response; `SearchProductsResponse.page` / `page_size` too.
- Proto: removed fields are `reserved` by number **and** name; new fields take the numbers given per task. Fields that already exist keep their numbers.
- Sizes (default / max): every list 50 / 100, except `ListReviews` 20 / 50 (gains `page_size`), `SearchProducts` 24 / 48, `QueryAuditLog` 50 / 200, `AdminListLaunches` 20 / 100, `ListNotifications` fixed 20 (no `page_size`).
- Sort orders and filters are unchanged; each ends in its id column (endpoint table).
- A bad token or page size fails **before** the read cache is touched.
- Read caches (HLD-ADR-023): only the cache *field* changes; keys, TTLs and invalidation stay.
- Migrations: plain `CREATE INDEX` (no `CONCURRENTLY`), one migration per service, created with `dotnet tool run dotnet-ef migrations add <Name> --project src/<Svc>/Bloom.<Svc>`.
- Internal gRPC contracts (`*_internal.proto`) are unchanged. Unpaged lists stay unpaged.
- Never touch `doc/` during tasks (AGENTS.md §9). Docs are written at Final review step 0.
- No load, stress or spike tests. Never run `colima`. Clean up every container a test run leaves.

## Seek predicate rule (all LINQ lists)

The predicate must start with a bound on the leading sort column, so Postgres seeks the index instead of reading the skipped rows (spec anti-goal); the tie part only filters rows equal on that column. With last row `(at, id)`:

| Sort | Predicate |
|---|---|
| `T DESC, Id DESC` | `x.T <= at && (x.T < at \|\| x.Id.CompareTo(id) < 0)` |
| `T ASC, Id ASC` | `x.T >= at && (x.T > at \|\| x.Id.CompareTo(id) > 0)` |
| `T DESC, Id ASC` | `x.T <= at && (x.T < at \|\| x.Id.CompareTo(id) > 0)` |
| `Id ASC` only | `x.Id.CompareTo(id) > 0` |

`Guid.CompareTo` translates to SQL uuid `<` / `>` (already used by identity and launch), so the comparison and the `ORDER BY` both use PostgreSQL's uuid order.

Page shape (every list): `Take(size + 1)`; return the first `size` rows; if `size + 1` came back, `next_page_token = PageToken.Encode(tag, <last returned row's keys>)`.

## Token tags (exact strings)

`orders.mine`, `orders.search`, `coupons`, `returns.mine`, `returns`, `pack_tasks`, `delivery_failures`, `stock_levels`, `ledger`, `reviews`, `admin.reviews`, `admin.products`, `search:<sort>` (sort after defaulting: `relevance`, `price_asc`, `price_desc`, `newest`, `rating`), `audit`, `launches`, `notifications`.

## Rulings made while planning (owner may overrule at plan review)

- P1: Identity and launch keep their LINQ seek but gain the leading bound of the rule above; today's `a < x OR (a = x AND id < y)` form reads the skipped rows.
- P2: Notification's error message changes from "page_token is not a token this API returned." to the shared text (spec: one text in every service). Its raw-SQL row comparison `(created_at, id) < (…)` stays; it already seeks.
- P3: `SearchProducts` `relevance` with `q` carries 3 values, without `q` 2 (it is `newest` then). A relevance token reused after adding or removing `q` has the wrong value count → `VALIDATION_FAILED` on `page_token`.
- P4: The search partial-index predicate is `Visibility.PublicProductSql` without the `p.` alias, as a new constant `Visibility.PublicProductIndexSql` next to it, plus a unit assertion that `PublicProductSql == PublicProductIndexSql` with every column prefixed by `p.` (so the two cannot drift).
- P5: All catalog index changes (reviews, admin products, search) go in Task 6's migration, so Catalog has one migration (spec: one per service).
- P6: Tests for each service's lists live in a new `PagingTests.cs` in that service's test project; existing tests that set `Page` or read `Total` are updated to the token API (or deleted when they only tested the `page` field's validation).

## Test commands (all tasks)

`dotnet test` finds 0 tests locally. Build, then run the test exe:

```bash
dotnet build src/<Svc>/Bloom.<Svc>.Tests -v q
src/<Svc>/Bloom.<Svc>.Tests/bin/Debug/net10.0/Bloom.<Svc>.Tests -class Bloom.<Svc>.Tests.PagingTests
```

Full suite of a service: the same exe without `-class`. E2E: build only (`dotnet build src/E2E/Bloom.E2E.Tests -v q`), never run (no stack).

Test-side seeding (`t.NewDb()`, direct SQL) bypasses cache invalidation: seed before the first read, or delete the list's cache key in the test.

## Review Focus

1. A LINQ seek without the leading bound (rule above) returns correct pages but still reads every skipped row — no test sees it. Reviewer greps every `PageToken.Decode` call site and checks the predicate shape against the table.
2. Rows that tie on the sort timestamp across a page boundary (uuid order vs .NET `Guid` order, wrong comparison direction on the tail). Test in every task: `Ties_on_<column>_split_across_pages_without_gap_or_repeat` — 5 rows with the same timestamp, `page_size` 2, walk all pages, assert the ids equal one `ORDER BY` of the table.
3. Search NULLS LAST at a page boundary: the last non-null row ends a page, the next page must start with the null rows, and a token made from a null-key row must continue inside the nulls. Test (Task 7): `Price_sort_page_boundary_on_last_priced_product_continues_into_unpriced`.
4. A decoded timestamp must be UTC (offset zero): Npgsql refuses a non-UTC `DateTimeOffset` for `timestamptz`, which would turn a valid token into a 500. Test (Task 1): `Decoded_timestamp_is_utc_with_same_ticks` with an input at offset +07:00.
5. Two lists sharing a response type (`ListMyOrders`, `SearchOrders` → `ListOrdersResponse`) or a cache hash must not accept each other's tokens or collide on a cache field. Tests (Task 3): `My_orders_token_is_refused_by_search_orders`; each task's cache-field assertion that page 1 and page 2 are different fields.

---

## Task 1: Shared `PageToken` codec

**Files:**
- Create: `src/Shared/Bloom.Shared/Paging/PageToken.cs`
- Test: `src/Shared/Bloom.Shared.Tests/PageTokenTests.cs` (pure unit tests, no containers)

**Interfaces:**
- Produces (namespace `Bloom.Shared.Paging`):
  - `public sealed class InvalidPageTokenException() : Exception(PageToken.InvalidMessage)`
  - `public static class PageToken`
    - `public const string InvalidMessage = "The page token is not valid.";`
    - `public static string Encode(string tag, params object?[] keys)` — key types `DateTimeOffset` (stored as `UtcTicks`), `Guid`, `long`, `int`, `float`, or `null`; any other type → `ArgumentException` (a programming error, not a client error).
    - `public static T1 Decode<T1>(string token, string tag)`
    - `public static (T1, T2) Decode<T1, T2>(string token, string tag)`
    - `public static (T1, T2, T3) Decode<T1, T2, T3>(string token, string tag)`
    - `T` is one of the key types or its `Nullable<>`; a null value decodes only into a `Nullable<>` slot. Any failure → `InvalidPageTokenException`. Decoded `DateTimeOffset` has `Offset == TimeSpan.Zero`.
- Format (builder's call, spec "left to the builder"): base64url of `[tag length byte][tag UTF-8][per value: type byte + fixed-width big-endian payload]`; type bytes 0 null, 1 DateTimeOffset (int64 ticks), 2 Guid (16 bytes, big-endian), 3 long, 4 int, 5 float (int32 bits). Decode checks tag, count, each type byte against `T`, ticks within `0..DateTime.MaxValue.Ticks`, and no trailing bytes.

- [ ] **Step 1: Write the failing tests** in `PageTokenTests.cs`:
  - `Round_trips_every_key_type` — `[Theory]` over one value of each type; `Decode<T>(Encode("t", v), "t") == v`. Float case uses `0.1f` and `float.Epsilon` (bit-exact).
  - `Round_trips_three_keys_with_null` — `Encode("search:price_asc", null, guid)` → `Decode<long?, Guid>` gives `(null, guid)`; `Encode("t", 7f, (DateTimeOffset?)null, guid)` → `Decode<float, DateTimeOffset?, Guid>`.
  - `Decoded_timestamp_is_utc_with_same_ticks` — encode `new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(7)).AddTicks(10)`; decoded `.Offset == TimeSpan.Zero` and `.UtcTicks` equal.
  - `Token_is_url_safe` — encoded string matches `^[A-Za-z0-9_-]+$`.
  - `Refuses_bad_tokens` — `[Theory]`, each throws `InvalidPageTokenException` with message `"The page token is not valid."`: `"!!!"`, `""`-padded junk `"AAAA"`, a token of tag `"a"` decoded as `"b"`, a 2-value token decoded with 3 types, a 2-value token decoded with 1 type, `(DateTimeOffset, Guid)` token decoded as `(long, Guid)`, a null value decoded into non-nullable `long`, a valid token with one byte appended (re-encoded), ticks `-1` and `DateTime.MaxValue.Ticks + 1` (hand-built bytes).
  - `Encode_rejects_unsupported_type` — `Encode("t", "text")` throws `ArgumentException`.
- [ ] **Step 2: Run** `dotnet build src/Shared/Bloom.Shared.Tests -v q` — expected: build FAIL (`PageToken` not defined).
- [ ] **Step 3: Implement** `PageToken.cs` per the Interfaces block (`System.Buffers.Text.Base64Url`, `BinaryPrimitives`; catch `FormatException`, `ArgumentException`, `ArgumentOutOfRangeException`, `IndexOutOfRangeException` from decoding and rethrow `InvalidPageTokenException`).
- [ ] **Step 4: Run** `src/Shared/Bloom.Shared.Tests/bin/Debug/net10.0/Bloom.Shared.Tests -class Bloom.Shared.Tests.PageTokenTests` — expected: PASS.
- [ ] **Step 5: Commit** `feat(shared): PageToken cursor codec`

---

## Task 2: Identity, Launch, Notification move to the shared codec

**Files:**
- Modify: `src/Identity/Bloom.Identity/Services/AdminService.cs:172-218` (`QueryAuditLog`; delete `WritePageToken` / `ReadPageToken`)
- Modify: `src/Launch/Bloom.Launch/Services/AdminService.cs:66-80, 353-366` (`AdminListLaunches`; delete the two helpers)
- Modify: `src/Notification/Bloom.Notification/Services/CustomerService.cs:25-51, 86-104` (`ListNotifications`; delete `Token`, `ParseToken`, `TokenBytes`)
- Modify: tests that assert the old notification message: `src/Notification/Bloom.Notification.Tests/ApiTests.cs`, `ShellTests.cs`; E2E `src/E2E/Bloom.E2E.Tests/Api/NotificationApiTests.cs` (grep `"page_token is not a token"`)
- Test: `src/Identity/Bloom.Identity.Tests/PagingTests.cs`, `src/Launch/Bloom.Launch.Tests/PagingTests.cs`, `src/Notification/Bloom.Notification.Tests/PagingTests.cs`

**Interfaces:**
- Consumes: `PageToken.Encode`, `PageToken.Decode<DateTimeOffset, Guid>`, `InvalidPageTokenException`, `PageToken.InvalidMessage` (Task 1).
- Tags: `audit`, `launches`, `notifications`. Protos unchanged (these already have `page_token` / `next_page_token`). Cache fields unchanged.
- Each service catches `InvalidPageTokenException` at the decode call and throws its `XErrors.Validation("page_token", PageToken.InvalidMessage)`; decode stays before the cache call.
- Seek: identity and launch per the rule table (`T DESC, Id DESC`, ruling P1); notification keeps its raw SQL.

- [ ] **Step 1: Write the failing tests**, in each service's `PagingTests.cs` (seed rows directly, then read through the existing test client):
  - `Ties_on_<occurred_at|created_at>_split_across_pages_without_gap_or_repeat` — 5 rows with one timestamp, `page_size` 2 (notification: 25 rows, 5 sharing the timestamp of positions 19–23, fixed size 20), walk pages; ids in order equal `ORDER BY <t> DESC, id DESC` from SQL; last page has `next_page_token == ""`.
  - `Token_of_another_list_is_refused` — `PageToken.Encode("ledger", DateTimeOffset.UtcNow, Guid.NewGuid())` → `VALIDATION_FAILED`, field `page_token`, message `"The page token is not valid."`.
  - Notification only: `Unreadable_token_has_the_shared_message` — `"!!!"` → same error and message.
  - `Next_page_token_is_a_shared_codec_token` — first page with more rows: `PageToken.Decode<DateTimeOffset, Guid>(response.NextPageToken, "<tag>")` equals the last returned row's `(timestamp, id)`.
- [ ] **Step 2: Run** each `PagingTests` class — expected FAIL (`Next_page_token_is_a_shared_codec_token` throws on today's tokens; notification's message differs).
- [ ] **Step 3: Implement** the three handlers on the shared codec; update the old-message assertions in the listed tests.
- [ ] **Step 4: Run** the full Identity, Launch and Notification suites — expected all PASS. Build E2E.
- [ ] **Step 5: Commit** `refactor(identity,launch,notification): shared page token codec`

---

## Task 3: Order — `ListMyOrders`, `SearchOrders`, `ListCoupons`

**Files:**
- Modify: `src/Order/Bloom.Order/Protos/order.proto` (messages below)
- Modify: `src/Order/Bloom.Order/Errors/Inputs.cs:36-43` (`Paging` → `PageSize`, add `After`)
- Modify: `src/Order/Bloom.Order/Domain/Views.cs:145-156` (`OrderPageAsync`)
- Modify: `src/Order/Bloom.Order/Services/CustomerService.cs:15-22`, `StaffService.Orders.cs:24-37`, `StaffService.Coupons.cs:30-43`
- Modify: `src/Order/Bloom.Order/Data/OrderDbContext.cs` (indexes), new migration `CursorPaging`
- Modify: existing Order tests using `Page` (grep `Page =`, `ListMyOrders`, `SearchOrders`, `ListCoupons` in `OrderTests.cs`, `CouponTests.cs`, `ReadCacheTests.cs`), `SchemaTests.cs` (indexes)
- Modify: E2E `src/E2E/Bloom.E2E.Tests/Api/OrderApiTests.cs` (lines ~641-649, 744-754, 868-869: replace `page=` with a `pageToken` walk; delete the `page=-1` asserts), `Api/OrderFlow.cs:82` (fulfillment tasks loop → follow `nextPageToken`; it is a fulfillment route, keep it compiling for Task 4)
- Test: `src/Order/Bloom.Order.Tests/PagingTests.cs`

**Interfaces:**
- Proto:
  - `ListMyOrdersRequest`: `reserved 1; reserved "page";` add `string page_token = 3;`
  - `SearchOrdersRequest`: `reserved 4; reserved "page";` add `string page_token = 6;`
  - `ListOrdersResponse`: add `string next_page_token = 2;`
  - `ListCouponsRequest`: `reserved 2; reserved "page";` add `string page_token = 4;`
  - `ListCouponsResponse`: add `string next_page_token = 2;`
- `Inputs.PageSize(int pageSize) → int` (0 → 50, outside 0..100 → today's `page_size` error).
- `Inputs.After(string token, string tag) → (DateTimeOffset At, Guid Id)?` — null for "", else `PageToken.Decode<DateTimeOffset, Guid>`, mapping `InvalidPageTokenException` to `OrderErrors.Validation("page_token", PageToken.InvalidMessage)`.
- `Views.OrderPageAsync(IQueryable<OrderRow> orders, (DateTimeOffset At, Guid Id)? after, int size, string tag, CancellationToken ct) → Task<Api.ListOrdersResponse>`.
- Tags: `orders.mine`, `orders.search`, `coupons`. Sort `created_at DESC, id DESC`.
- `ListMyOrders` cache field: `$"{size}:{request.PageToken}"` (was `{page}:{take}`).
- Indexes: `orders (status, created_at, id)` `ix_orders_status_created_id`; `orders (created_at, id)` `ix_orders_created_id`; `coupons (created_at, id)` `ix_coupons_created_id`. Existing `ix_orders_account_created` stays (B3).

- [ ] **Step 1: Write the failing tests** in `PagingTests.cs`:
  - `My_orders_walk_three_pages` — 5 orders, `page_size` 2: pages of 2, 2, 1; tokens non-empty, non-empty, empty; ids newest first, no repeat.
  - `Ties_on_created_at_split_across_pages_without_gap_or_repeat` — for `SearchOrders` with `status` filter and for `ListCoupons` (5 rows, same `created_at`, size 2).
  - `Search_orders_unfiltered_and_by_account_page_the_same_way` — one walk each, compared with SQL order.
  - `My_orders_token_is_refused_by_search_orders` and `Unreadable_token_is_refused` (`"!!!"`) → `VALIDATION_FAILED` `page_token`, shared message, for all three lists.
  - `Page_size_bounds_unchanged` — 0 → 50 rows max, 101 and -1 → `VALIDATION_FAILED` `page_size`.
  - `My_orders_pages_are_separate_cache_fields` — after reading page 1 and page 2, hash `CacheKeys.Orders(account)` has fields `"2:"` and `"2:<token>"`.
  - In `SchemaTests`: the three new index definitions are present (pattern of the existing index test).
- [ ] **Step 2: Run** `PagingTests` — expected: build FAIL (`PageToken` property missing).
- [ ] **Step 3: Implement** proto, `Inputs`, `Views.OrderPageAsync`, the three handlers, `HasIndex` declarations and the migration; update the listed existing and E2E tests.
- [ ] **Step 4: Run** the full Order suite — expected all PASS. Build E2E.
- [ ] **Step 5: Commit** `feat(order): cursor paging for orders and coupons`

---

## Task 4: Fulfillment — `ListMyReturns`, `ListReturns`, `ListPackTasks`, `ListDeliveryFailures`

**Files:**
- Modify: `src/Fulfillment/Bloom.Fulfillment/Protos/fulfillment.proto`
- Modify: `src/Fulfillment/Bloom.Fulfillment/Errors/Inputs.cs:22-28` (`Paging` → `PageSize`, add `After`)
- Modify: `Services/CustomerService.cs:118-128`, `Services/WarehouseService.Returns.cs:21-35`, `Services/WarehouseService.Packing.cs:26-40`, `Services/SupportService.cs:145-158`
- Modify: `src/Fulfillment/Bloom.Fulfillment/Data/FulfillmentDbContext.cs` (indexes), new migration `CursorPaging`
- Modify: existing tests using `Page` (grep in `ReadCacheTests.cs`, `DeliveryFailureTests.cs`, `PackingTests.cs`, others), `SchemaTests.cs`
- Modify: E2E `Api/FulfillmentApiTests.cs`, `Flows/ReturnFlow.cs`, `Api/OrderFlow.cs` (if Task 3 left `page=` there)
- Test: `src/Fulfillment/Bloom.Fulfillment.Tests/PagingTests.cs`

**Interfaces:**
- Proto (each request: `reserved <n>; reserved "page";`; each response: `string next_page_token = 2;`):
  - `ListMyReturnsRequest`: reserve 1, `string page_token = 3;`
  - `ListReturnsRequest`, `ListPackTasksRequest`, `ListDeliveryFailuresRequest`: reserve 2, `string page_token = 4;`
- `Inputs.PageSize(int pageSize) → int`, `Inputs.After(string token, string tag) → (DateTimeOffset At, Guid Id)?` — same contract as Task 3, mapping to `FulfillmentErrors.Validation`.
- Tags and sorts: `returns.mine` (`created_at DESC, id DESC`); `returns`, `pack_tasks` (`created_at ASC, id ASC`); `delivery_failures` (`created_at ASC, shipment_id ASC`, the token's Guid is the shipment id).
- Cache fields: `ListMyReturns` `$"{size}:{request.PageToken}"`; `ListReturns`, `ListPackTasks`, `ListDeliveryFailures` `$"{status}:{size}:{request.PageToken}"` (status "" when absent).
- Indexes: `return_requests (status, created_at, id)` `ix_return_requests_status_created_id`, `(created_at, id)` `ix_return_requests_created_id`; `pack_tasks (status, created_at, id)` `ix_pack_tasks_status_created_id` and `(created_at, id)` `ix_pack_tasks_created_id`, both `HasFilter("NOT cancelled_before_arrival")`; `delivery_failures (status, created_at, shipment_id)` `ix_delivery_failures_status_created_shipment`, `(created_at, shipment_id)` `ix_delivery_failures_created_shipment`. `ix_return_requests_account_created` stays (B3).

- [ ] **Step 1: Write the failing tests** in `PagingTests.cs`, for each of the four lists:
  - `<List>_walks_three_pages` — 5 rows, size 2: 2, 2, 1 rows, last token empty, order as the sort above.
  - `<List>_ties_on_created_at_split_across_pages_without_gap_or_repeat` — 5 rows, same `created_at`, size 2 (for the three staff lists, once with the `status` filter).
  - `Pack_tasks_cancelled_before_arrival_never_appear` — 3 tasks, the middle one cancelled before arrival, size 1: two pages, the cancelled id absent.
  - `Token_of_another_list_is_refused` — a `returns.mine` token sent to `ListReturns` → `VALIDATION_FAILED` `page_token`, shared message; `"!!!"` the same.
  - `Pages_are_separate_cache_fields` — `ListReturns` page 1 and 2 are fields `":2:"` and `":2:<token>"` of `CacheKeys.Returns`.
  - In `SchemaTests`: the six new index definitions (pack-task pair with their `WHERE`).
- [ ] **Step 2: Run** `PagingTests` — expected: build FAIL.
- [ ] **Step 3: Implement** proto, `Inputs`, the four handlers, indexes and migration; update the listed existing and E2E tests.
- [ ] **Step 4: Run** the full Fulfillment suite — expected all PASS. Build E2E.
- [ ] **Step 5: Commit** `feat(fulfillment): cursor paging for returns, pack tasks and delivery failures`

---

## Task 5: Inventory — `ListStockLevels`, `GetLedger`

**Files:**
- Modify: `src/Inventory/Bloom.Inventory/Protos/warehouse.proto`
- Modify: `src/Inventory/Bloom.Inventory/Services/WarehouseService.Reads.cs:30-76` and its `Paging` helper (→ `PageSize`)
- Modify: existing tests using `Page` in `WarehouseReadTests.cs`
- Modify: E2E `Api/InventoryApiTests.cs` (~380-402, 420-434: token walk instead of `page=2` / `page=3`; delete `page=-1` asserts)
- Test: `src/Inventory/Bloom.Inventory.Tests/PagingTests.cs`

**Interfaces:**
- Proto: `ListStockLevelsRequest` `reserved 5; reserved "page";` `string page_token = 7;`; `GetLedgerRequest` `reserved 4; reserved "page";` `string page_token = 6;`; both responses `string next_page_token = 2;`.
- Tags: `stock_levels` (one key: `Guid` sku id, `PageToken.Decode<Guid>`; seek `r.Item.SkuId.CompareTo(after) > 0`), `ledger` (`created_at DESC, id DESC`). Invalid token → `InventoryErrors.Validation("page_token", PageToken.InvalidMessage)`.
- No new index (PK `sku_id`; `(sku_id, created_at, id)` exists). No cache (these two are not cached).

- [ ] **Step 1: Write the failing tests** in `PagingTests.cs`:
  - `Stock_levels_walk_in_sku_order` — 5 stock items, size 2: 2, 2, 1, ids equal `ORDER BY sku_id` from SQL; also with `has_backorders` filter set (the filter applies on the walk).
  - `Ledger_ties_on_created_at_split_across_pages_without_gap_or_repeat` — 5 entries for one sku, same `created_at`, size 2.
  - `Ledger_from_to_window_pages` — entries inside and outside `from`/`to`; walk returns only the inside ones.
  - `Token_of_another_list_is_refused` — a `ledger` token on `ListStockLevels`, and `"!!!"` on `GetLedger` → `VALIDATION_FAILED` `page_token`, shared message.
- [ ] **Step 2: Run** `PagingTests` — expected: build FAIL.
- [ ] **Step 3: Implement** proto and the two handlers; update the listed tests.
- [ ] **Step 4: Run** the full Inventory suite — expected all PASS. Build E2E.
- [ ] **Step 5: Commit** `feat(inventory): cursor paging for stock levels and ledger`

---

## Task 6: Catalog — `ListReviews`, `AdminListReviews`, `AdminListProducts`, all catalog indexes

**Files:**
- Modify: `src/Catalog/Bloom.Catalog/Protos/public.proto` (`ListReviews*` only; search is Task 7), `Protos/admin.proto`
- Modify: `src/Catalog/Bloom.Catalog/Validation/Inputs.cs:46-52` (`Paging` → `PageSize(int size, int @default, int max)`, add `After`)
- Modify: `Services/PublicService.cs:78-115` (`ListReviews`), `Services/AdminService.Reviews.cs:26-50`, `Services/AdminService.Products.cs:153-192`
- Modify: `src/Catalog/Bloom.Catalog/Domain/Visibility.cs` (add `PublicProductIndexSql`, ruling P4)
- Modify: `src/Catalog/Bloom.Catalog/Data/CatalogDbContext.cs:45-50, 105-106`, new migration `CursorPaging`
- Modify: existing tests reading `Total` or setting `Page` for these three (grep in `ReviewTests.cs`, `ProductAdminTests.cs`, `ReadCacheTests.cs`), `SchemaTests.cs:177-190`
- Modify: E2E `Api/CatalogApiTests.cs` (these three endpoints)
- Test: `src/Catalog/Bloom.Catalog.Tests/PagingTests.cs`

**Interfaces:**
- Proto:
  - `ListReviewsRequest`: `reserved 2; reserved "page";` add `int32 page_size = 3; string page_token = 4;`
  - `ListReviewsResponse`: `reserved 2; reserved "total";` add `string next_page_token = 4;` (`my_review` stays 3, on every page as today)
  - `AdminListProductsRequest`: `reserved 4; reserved "page";` add `string page_token = 6;`; response `reserved 2; reserved "total";` add `string next_page_token = 3;`
  - `AdminListReviewsRequest`: `reserved 3; reserved "page";` add `string page_token = 5;`; response `reserved 2; reserved "total";` add `string next_page_token = 3;`
- `Inputs.PageSize(int size, int @default, int max) → int` (keeps today's `page_size` message), `Inputs.After(string token, string tag) → (DateTimeOffset At, Guid Id)?` mapping to `CatalogErrors.Validation`.
- Tags/sorts/sizes: `reviews` (`created_at DESC, id DESC`, 20 / 50), `admin.reviews` (same, 50 / 100), `admin.products` (`updated_at DESC, id ASC`, 50 / 100). Count queries removed. Cache fields unchanged (`ReadCache.Field(request)` hashes the token).
- `Visibility.PublicProductIndexSql` (`const string`): `PublicProductSql` with no `p.` prefixes.
- Indexes:
  - `reviews (status, created_at, id)` `ix_reviews_status_created_id`; `reviews (created_at, id)` `ix_reviews_created_id`.
  - `products (updated_at DESC, id ASC)` `ix_products_updated_desc_id` (`IsDescending(true, false)`).
  - Search (used by Task 7), each `HasFilter(Visibility.PublicProductIndexSql)`: `(min_price_cents ASC NULLS LAST, id ASC)` `ix_products_search_price_asc`; `(min_price_cents DESC NULLS LAST, id ASC)` `ix_products_search_price_desc` (`IsDescending(true, false)`, `HasNullSortOrder(NullsLast, …)`); `(published_at DESC NULLS LAST, id ASC)` `ix_products_search_newest`.
  - Drop `ix_products_min_price_cents` and `ix_products_published_at` (spec B1).

- [ ] **Step 1: Write the failing tests** in `PagingTests.cs`:
  - `Reviews_walk_three_pages_and_my_review_on_each` — 5 visible reviews + the caller's hidden one, size 2: 2, 2, 1 visible rows; `MyReview` set on every page.
  - `Reviews_page_size_default_20_max_50` — 0 → 20, 51 → `VALIDATION_FAILED` `page_size`.
  - `Admin_reviews_ties_on_created_at_split_across_pages_without_gap_or_repeat` — unfiltered and with `status`.
  - `Admin_products_newest_updated_first_with_id_ascending_on_ties` — 5 products, 3 sharing `updated_at`, size 2: ids equal `ORDER BY updated_at DESC, id ASC` from SQL; also with `q` matching 3 of them.
  - `Token_of_another_list_is_refused` — `reviews` token on `AdminListReviews`, `"!!!"` on `AdminListProducts` → `VALIDATION_FAILED` `page_token`, shared message.
  - `Public_index_sql_matches_query_sql` — `Visibility.PublicProductSql == Regex.Replace(PublicProductIndexSql, @"\b(kind|launch_stage|status)\b", "p.$1")`.
  - In `SchemaTests`: the six new index definitions (search ones with `NULLS LAST` and `WHERE`), and `(min_price_cents)` / `(published_at)` single-column indexes absent.
- [ ] **Step 2: Run** `PagingTests` — expected: build FAIL.
- [ ] **Step 3: Implement** protos, `Inputs`, the three handlers, `Visibility.PublicProductIndexSql`, indexes and migration; update the listed tests. Keep `Inputs.Paging` only if `SearchProducts` still needs it until Task 7 (then Task 7 deletes it).
- [ ] **Step 4: Run** the full Catalog suite — expected all PASS. Build E2E.
- [ ] **Step 5: Commit** `feat(catalog): cursor paging for reviews and admin product list`

---

## Task 7: Catalog — `SearchProducts` keyset per sort

**Files:**
- Modify: `src/Catalog/Bloom.Catalog/Protos/public.proto` (`SearchProducts*`)
- Modify: `src/Catalog/Bloom.Catalog/Services/PublicService.cs:117-245` (`SearchProducts`, `CardRow`, `QueryAsync`)
- Modify: `src/Catalog/Bloom.Catalog/Validation/Inputs.cs` (delete `Paging` if unused)
- Modify: existing tests reading `Total` / `Page` of search (grep `SearchProducts`, `.Total` in `SearchTests.cs`, `ReadCacheTests.cs`, `ProductPageTests.cs`)
- Modify: E2E `Api/CatalogApiTests.cs`, `Flows/PurchaseFlowTests.cs` (search fields)
- Test: `src/Catalog/Bloom.Catalog.Tests/PagingTests.cs` (search section)

**Interfaces:**
- Consumes: `Inputs.PageSize`, `PageToken` (Tasks 1, 6); indexes from Task 6.
- Proto: `SearchProductsRequest` `reserved 7; reserved "page";` add `string page_token = 9;`. `SearchProductsResponse` `reserved 2, 3, 4; reserved "total", "page", "page_size";` add `string next_page_token = 5;`.
- Canonical request (cache key): `PageToken = request.PageToken`, `PageSize = size` (no `Page`). The token is decoded before the cache lookup.
- Tag `search:<sort>`; token values per sort (spec "Search keyset"):
  - `price_asc`, `price_desc`: `Decode<long?, Guid>` (`min_price_cents`, `id`)
  - `newest`, `relevance` without `q`: `Decode<DateTimeOffset?, Guid>` (`published_at`, `id`)
  - `rating`: `Decode<int, int, Guid>` (`rating_sum`, `rating_count`, `id`)
  - `relevance` with `q`: `Decode<float, DateTimeOffset?, Guid>` (`ts_rank_cd` as `real`, `published_at`, `id`)
- `CardRow` gains `PublishedAt` (`DateTimeOffset?`) and `Rank` (`float?`; `ts_rank_cd(...) AS "Rank"` for relevance with `q`, else `NULL::real AS "Rank"`, since `SqlQueryRaw` needs every column). `ORDER BY` stays today's text, ending `p.id`. `LIMIT size + 1`, no `OFFSET`; count query removed.
- Seek SQL: one private builder over the sort's key list `(string Sql, bool Desc, bool Nullable)` and the decoded values, appended to `where`, every value via `P(...)`. The algorithm (NULLS LAST; the last key is `p.id ASC`):

```text
After(i):                      # rows strictly after the token, from key i on
  if i is the id key:  "p.id > {v_i}"
  if v_i is null:      "({k_i} IS NULL AND After(i+1))"            # nulls sort last
  else:                "({k_i} {op} {v_i} OR ({k_i} = {v_i} AND After(i+1))" + (nullable ? " OR {k_i} IS NULL" : "") + ")"
  op = "<" for DESC, ">" for ASC
```

  Key lists: price — `p.min_price_cents` (ASC or DESC, nullable); newest — `p.published_at` (DESC, nullable); rating — ratio `p.rating_sum::numeric / NULLIF(p.rating_count, 0)` (DESC, nullable; the value side is `{sum}::numeric / NULLIF({count}, 0)`, null when count is 0), then `p.rating_count` (DESC); relevance — `ts_rank_cd(p.search_vector, {tsquery})` (DESC, not nullable, value passed as `float`), then `p.published_at` (DESC, nullable).

- [ ] **Step 1: Write the failing tests** in `PagingTests.cs`:
  - `Search_<sort>_walks_all_pages_in_sql_order` — `[Theory]` over the five sorts (relevance with `q`): seed 7 public products incl. 2 without price (no active SKU), 2 unpublished-but-public (`announced` / `preorder_open`, `published_at` null), 2 unrated, and 2 sharing a price / `published_at` / rating; size 3 → 3 pages (3, 3, 1); concatenated ids equal the same `ORDER BY` run as plain SQL; last token empty.
  - `Price_sort_page_boundary_on_last_priced_product_continues_into_unpriced` — 3 priced + 2 unpriced, size 3: page 1 ends on the last priced row, page 2 holds exactly the 2 unpriced; and a token made from an unpriced row (size 1 walk) continues inside the nulls.
  - `Search_token_of_another_sort_is_refused` — a `price_asc` token with `sort=newest` → `VALIDATION_FAILED` `page_token`, shared message; relevance token reused without `q` → same (ruling P3).
  - `Search_filters_apply_on_the_walk` — category + price range: walk returns exactly the matching ids.
  - `Search_pages_are_separate_cache_entries` — page 1 and page 2 read twice each: second reads are hits, and they return different items.
- [ ] **Step 2: Run** `PagingTests` — expected: build FAIL (`PageToken` missing on the search request).
- [ ] **Step 3: Implement** proto, canonical request, `CardRow` fields, the seek builder and `LIMIT size + 1`; update the listed tests.
- [ ] **Step 4: Run** the full Catalog suite — expected all PASS. Build E2E.
- [ ] **Step 5: Commit** `feat(catalog): keyset paging for product search`

---

## After the last task

Final review step 0 (workflow): write the docs listed in spec §Docs as built — new `HLD-ADR-024` (Proposed), HLD §7 convention line + ADR range `001 … 024` (HLD header, `doc/README.md`), LLD rows of `02-inventory`, `03-order`, `05-fulfillment`, `08-catalog` (§4.1 indexes, §5, §6.2, §6.3), `06-identity`, `01-launch`, `09-notification`, cache-key tables, `00-reliability` §3 line for `Bloom.Shared.Paging` — including rulings P1–P6 and the seek predicate rule.
