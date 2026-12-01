# HLD-ADR-024: Cursor (keyset) pagination for every list

[Docs](../../README.md) › [High-level design](../high-level-design.md) › [Decision records](README.md)

| | |
|---|---|
| **Status** | Proposed |
| **Date** | 2026-12-01 |
| **Deciders** | Project owner |
| **Related** | HLD-ADR-003, HLD-ADR-017, HLD-ADR-023, [high-level-design.md §7.4](../high-level-design.md#74-paged-lists), [00-reliability §3](../../low-level-design/00-reliability.md#3-component-structure), [08-catalog §4.1, §6.2](../../low-level-design/08-catalog.md#62-search-hld-adr-017) |

## Context
Paged lists read with `OFFSET (page − 1) × size`. Postgres reads and discards every row before the requested page, so a deep page costs as much as reading the whole prefix, and each page also paid a `count(*)` for the total. Staff lists hold far more data than customer lists and grow with every order, return, review and ledger entry. Three lists (identity audit log, launch admin list, notification list) already paged by cursor, each with its own hand-written token and error text.

## Decision drivers
- A page read costs one index seek plus `page_size + 1` rows, whatever the depth.
- One token format and one error in every service.
- No change to filters, sort orders (beyond a trailing id that makes them total), roles or read-cache TTLs.
- Internal gRPC contracts stay as they are (none of them page).

## Considered options
1. Offset paging, as before (status quo)
2. **Shared `PageToken` codec in `Bloom.Shared`; each list writes its own seek predicate**
3. Per-service token helpers, as identity, launch and notification had
4. A generic keyset engine that derives the seek from the `OrderBy` chain

## Decision
Chosen: **option 2**. The owner decided O1 … O5:

| # | Decision |
|---|---|
| O1 | Cursor paging on both sides, customer and staff lists. Offset paging reads the skipped rows, and staff data is much larger. |
| O2 | `total` is dropped from every response (`SearchProductsResponse`, `ListReviewsResponse`, `AdminListProductsResponse`, `AdminListReviewsResponse`), and so are `page` and `page_size` of `SearchProductsResponse`. The end of a list is an empty `next_page_token`. |
| O3 | `SearchProducts` gets a true keyset for every sort: the token carries the last row's sort values and its id. |
| O4 | `AdminListProducts` keeps "newest-updated first" as a keyset on `(updated_at DESC, id ASC)`. A product edited during paging may be skipped or shown twice (accepted). |
| O5 | Scope, request shape, token and indexes as below. |

**Scope (O5): 16 lists.** 13 switch from offset paging: order `ListMyOrders`, `SearchOrders`, `ListCoupons`; fulfillment `ListMyReturns`, `ListReturns`, `ListPackTasks`, `ListDeliveryFailures`; inventory `ListStockLevels`, `GetLedger`; catalog `ListReviews`, `AdminListReviews`, `AdminListProducts`, `SearchProducts`. 3 already used a cursor and move to the shared codec: identity `QueryAuditLog`, launch `AdminListLaunches`, notification `ListNotifications`. Lists that were never paged stay unpaged (`ListStaff`, `ListAddresses`, `ListCategories`, `ListDeadLetterQueues`, per-order and per-task child reads).

**Request and response.** A request carries `page_size` (each list keeps its default and maximum; 0 is the default, outside `1..max` is `VALIDATION_FAILED` on `page_size`) and `page_token` (empty is the first page). `page` is removed and `reserved` by number and name. A response carries `next_page_token`, empty on the last page. `ListNotifications` keeps its fixed page of 20. REST follows from gRPC transcoding (HLD-ADR-003): `pageSize` and `pageToken`.

**Shared codec.** `Bloom.Shared.Paging.PageToken` encodes a tag (which list and, for search, which sort) and an ordered list of key values into an opaque base64url string, and decodes it against the expected tag. Key types: `DateTimeOffset` (UTC ticks), `Guid`, `long`, `int`, `float` (bit-exact) and null. Anything unreadable (not base64url, another list's tag, wrong number or type of values, ticks out of range, trailing bytes) throws one exception that every service maps to `VALIDATION_FAILED` on `page_token` with the text "The page token is not valid."

**Page shape.** Every list reads `page_size + 1` rows. If it gets `page_size + 1`, it returns `page_size` rows and builds `next_page_token` from the last returned row; otherwise the token is empty. A token does not record the request's filters.

**Seek predicate rule.** The predicate starts with a bound on the leading sort column, so Postgres seeks the index instead of reading the skipped rows; the tie part only filters rows equal on that column. With the last row `(T, id)`:

| Sort | Predicate |
|---|---|
| `T DESC, id DESC` | `T <= at AND (T < at OR id < last)` |
| `T ASC, id ASC` | `T >= at AND (T > at OR id > last)` |
| `T DESC, id ASC` | `T <= at AND (T < at OR id > last)` |
| `id ASC` only | `id > last` |

The form `T < at OR (T = at AND id < last)` has the same rows but gives the planner no bound to seek on. Identity and launch had that form and gain the leading bound.

**Indexes.** Each list has an index that matches its filter, sort and id; the new ones are listed in the service LLDs (§4). Filters that are not part of an index (`AdminListProducts.q`, the `ListStockLevels` stock filters, `ListCoupons.active`, `SearchOrders` account and status together, search category, price range and options) apply while the seek walks the index: still no `OFFSET`, but a selective filter reads more rows.

**Search (O3).** The token tag is `search:<sort>`, so a token made under another sort fails. Every `ORDER BY` keeps its columns, ends in `p.id`, and sorts nulls last.

| Sort | Token values |
|---|---|
| `price_asc`, `price_desc` | `min_price_cents` (nullable), `id` |
| `newest`, and `relevance` without `q` | `published_at` (nullable), `id` |
| `rating` | `rating_sum`, `rating_count`, `id` (the ratio is recomputed from the two integers in SQL, so it compares exactly) |
| `relevance` with `q` | rank (`real`), `published_at` (nullable), `id` |

The rows after a token are: key beyond the last row's, or equal with the tail beyond, or null. For a null key: null with the tail beyond. How that runs depends on the index (R5).

### As built (settles or differs from the approved spec)
| # | As built | Why |
|---|---|---|
| R4 | `ix_products_search_price_asc` uses the default `ASC`, which in PostgreSQL is `NULLS LAST`; its `pg_indexes` definition reads `(min_price_cents, id)`. The `DESC` indexes spell `NULLS LAST`. | Same ordering as the query, no extra syntax. |
| R5 | The indexed sorts (`price_asc`, `price_desc`, `newest`, `relevance` without `q`) split the seek. A non-null token runs query A: `k {>=\|<=} v AND (k {>\|<} v OR p.id > x)`, which uses the index. If A returns fewer than `page_size + 1` rows, query B (`k IS NULL`) fills the rest. A null token runs `k IS NULL AND p.id > x`. `rating` and `relevance` with `q` keep the single predicate with `OR k IS NULL`; no index orders them, so the first driver (a page costs one seek plus `page_size + 1` rows) cannot hold for them. | The single predicate has the same rows but its `OR k IS NULL` branch stops the planner from seeking. |
| P1 | Identity and launch keep their LINQ seek and gain the leading bound of the rule above. | Their old form read the skipped rows. |
| P2 | Notification's error text changes from "page_token is not a token this API returned." to the shared text. Its raw SQL row comparison stays. | One text in every service. |
| P3 | `relevance` carries 3 values with `q`, 2 without (it sorts as `newest` then). A relevance token reused after `q` is added or removed has the wrong count and fails. | Follows from the sort changing. |
| P4 | The partial index predicate of the search indexes is the public-visibility predicate of 08-catalog §6.1 without its table alias, and a test keeps it equal to the query's. | The two cannot drift. |

## Pros and cons of the options
### 1. Offset paging
- ✅ Page numbers and totals.
- ❌ Reads every skipped row; a count per request.

### 2. Shared codec, per-list seek predicate
- ✅ One token format and error; each seek is short and easy to test.
- ❌ 16 hand-written seek predicates; each new list must write its own.

### 3. Per-service token helpers
- ✅ No shared code.
- ❌ 3 copies become 16 and drift in format, error text and edge cases.

### 4. Generic keyset engine
- ✅ Fewer lines per list.
- ❌ Opaque, and it cannot express search's raw SQL, nullable price or the rating ratio.

## Consequences
- ✅ A page costs one seek plus `page_size + 1` rows at any depth for unfiltered and indexed-filter reads; the `count(*)` is gone.
- ✅ One token format and one error text in every service.
- ❌ No page numbers, no "jump to page N" and no totals. This is a breaking change for API clients: `page`, `total` and (search) `page_size` of the response are removed, and `page_token` and `next_page_token` are new.
- ❌ A token does not record the filters. A client that changes filters and reuses a token gets the page after that key under the new filters, with no error.
- ❌ Tokens in the previous format of identity, launch and notification are no longer accepted; a client holding one gets `VALIDATION_FAILED` and restarts the list.
- ❌ A product edited while a client pages `AdminListProducts` may be skipped or shown once more (O4). Search by `rating` and by `relevance` with `q` can do the same when a rating or the text rank changes between pages. Under R5, queries A and B are two statements with no shared snapshot, so a product whose price or `published_at` flips between null and non-null between them may be shown twice or skipped once (same class as O4).
- ❌ `relevance` with `q` and `rating` still rank every match: no index orders by them, so the gain there is only the rows not returned.
- ❌ A selective filter that is not part of an index reads more rows during the walk (see Indexes above).
- ❌ New indexes add write cost on `products`, `reviews`, `orders`, `coupons`, `return_requests`, `pack_tasks` and `delivery_failures`. Catalog drops the single-column `ix_products_min_price_cents` and `ix_products_published_at`, which no other query used.
- ⚠️ Indexes are created with plain `CREATE INDEX` in one EF migration per service (order, fulfillment, catalog). The system is not live, so there is no lock concern; a live deployment would need `CONCURRENTLY` in a non-transactional migration.
- ⚠️ A page with a non-null token on an indexed search sort (`price_asc`, `price_desc`, `newest`, `relevance` without `q`) that reaches the end of the non-null keys costs a second query (R5).

## Links
- [HLD-ADR-003](HLD-ADR-003-communication.md)
- [HLD-ADR-017](HLD-ADR-017-postgres-full-text-search.md)
- [HLD-ADR-023](HLD-ADR-023-cache-aside-read-caches.md)
- [high-level-design.md §7.4](../high-level-design.md#74-paged-lists)
- [00-reliability §3](../../low-level-design/00-reliability.md#3-component-structure)
- LLD §5 and §4 of [02-inventory](../../low-level-design/02-inventory.md), [03-order](../../low-level-design/03-order.md), [05-fulfillment](../../low-level-design/05-fulfillment.md), [08-catalog](../../low-level-design/08-catalog.md#62-search-hld-adr-017); [06-identity](../../low-level-design/06-identity.md), [01-launch](../../low-level-design/01-launch.md) and [09-notification](../../low-level-design/09-notification.md) list rows
