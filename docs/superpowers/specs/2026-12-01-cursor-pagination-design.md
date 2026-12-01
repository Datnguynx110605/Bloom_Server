# Cursor pagination for every list — Design

Status: approved by the owner (2026-12-01) · Branch `feat/cursor-pagination` (stacked on `feat/cache-aside`, PR #27) · Architectural task

## Intent

Offset paging (`page`, `page_size` → `OFFSET (page-1)*size`) makes Postgres read and discard every row before the requested page, so a deep page costs as much as reading the whole prefix. Staff lists hold far more data than customer lists and grow with every order. The owner wants every paged list, customer and staff, to use cursor (keyset) paging: the next page seeks past the last row seen through an index and reads only one page.

## Goals

- G1. Every paged list endpoint takes `page_size` + `page_token` and returns `next_page_token`; an empty `next_page_token` means the last page.
- G2. A page read costs one index seek plus `page_size + 1` rows, whatever the depth, when the list's filters are absent or are the leading columns of its index (see the endpoint table). Filters that are not indexed (`AdminListProducts.q`, `ListStockLevels` stock filters, `ListCoupons.active`, `SearchOrders` account + status together, search category / price range / options) are applied while the seek walks the index: still no `OFFSET`, but a selective filter reads more rows. Search by `relevance` and `rating` ranks every match (no index orders by them).
- G3. One shared token codec in `Bloom.Shared`, replacing the three hand-written copies (identity, launch, notification).
- G4. Docs as built: a new HLD ADR for the convention, LLD list rows, read-cache key tables and index lists updated.

## Non-goals

- Lists that are not paged today stay unpaged: `ListStaff`, `ListAddresses`, `ListCategories`, `ListDeadLetterQueues`, and the per-order / per-task child reads.
- No "jump to page N" and no page numbers anywhere.
- Internal gRPC contracts (`*_internal.proto`) are unchanged; none of them page.
- No change to filters, sort orders (except what the keyset needs to be total), roles, or read-cache TTLs.

## Anti-goals

- A cursor that still reads the skipped rows (an offset hidden inside the token, or a seek with no matching index on a growing staff table).
- A `count(*)` per request (owner: totals are dropped).
- Different token formats or error texts per service.

## Constraints

- AGENTS.md §1/§7/§8: API contracts and the data model change, so this is a **DESIGN CHANGE**: HLD-ADR-024 (Proposed) records it; LLD rows follow it. Docs are written as built at the end (workflow Final review step 0) and need the owner's approval.
- Proto changes follow protobuf rules: removed fields are `reserved` (number and name); new fields take new numbers.
- REST shape comes from gRPC JSON transcoding (HLD-ADR-003): query parameters `pageSize` / `pageToken` follow from the field names, no gateway route change.
- Read caches of HLD-ADR-023 keep working: cache fields that embed `{page}` switch to the token.
- Owner rule: no load, stress or spike tests; Docker wiped at the end.

## Approaches

| | Approach | Trade-off |
|---|---|---|
| **A (chosen)** | Shared `PageToken` codec in `Bloom.Shared`; each endpoint writes its own seek predicate (LINQ, or SQL for search) and fetches `page_size + 1` rows | 16 short hand-written seek predicates, each easy to read and test; one token format and one error |
| B | Keep per-service token helpers like today's three | 3 copies become 16; error texts and edge cases drift |
| C | Generic keyset engine that derives the seek from the `OrderBy` chain | Fewer lines per endpoint but opaque; still cannot cover search's raw SQL, nullable price or the rating ratio |

Owner picked **A**.

## Decided by the owner

| # | Decision |
|---|---|
| O1 | Cursor paging on both sides: customer and staff lists. Reason: offset paging reads the skipped rows; staff data is much larger. |
| O2 | `total` is dropped from every response (`SearchProductsResponse`, `ListReviewsResponse`, `AdminListProductsResponse`, `AdminListReviewsResponse`); `SearchProductsResponse.page` / `page_size` go too. The end of a list = empty `next_page_token`. |
| O3 | `SearchProducts` gets a true keyset for every sort: the token carries the last row's sort value(s) + id. |
| O4 | `AdminListProducts` keeps "newest-updated first": keyset on `(updated_at, id)`. A product edited during paging may be skipped or repeated once (accepted). |
| O5 | Approved proposals: scope (13 offset lists switch, 3 cursor lists move to the shared codec — 16 in total, the endpoint table; unpaged lists stay unpaged); request = `page_size` (today's limits and defaults) + `page_token`; old fields removed and reserved; opaque base64url token, an unreadable token or one made for another list / sort → `VALIDATION_FAILED` on `page_token`; an index per list matching filter + sort + `id`; new HLD-ADR-024 and LLD updates. |
| O6 | Approach A. |

## Design

### Shared token codec (`Bloom.Shared`)

- `PageToken` (new, `Bloom.Shared/Paging/`): encodes a **tag** (which list and, for search, which sort) and an ordered list of key values into base64url; decodes them back with the expected tag.
- Key value types: `DateTimeOffset` (UTC ticks), `Guid`, `long`, `int`, `float` (round-trip exact), and null (for the nullable sort keys of search).
- Decode failure (not base64url, wrong tag, wrong number or type of values, out-of-range ticks) → one exception the service maps to its own `VALIDATION_FAILED` with field `page_token` and the message "The page token is not valid." (today's text in identity and launch).
- `page_size`: each service keeps its own limits; a request `page_size` of 0 means the default, outside `1..max` → `VALIDATION_FAILED` on `page_size` (unchanged rule).
- Every list reads `size + 1` rows: if it gets `size + 1`, it returns `size` and sets `next_page_token` from the last returned row; otherwise `next_page_token` is empty.
- A token does not record the filters. A client that changes filters and reuses a token gets the page after that key under the new filters (no error). Builder's call recorded here; the ADR states it.

### Endpoint table

Sort orders are today's, made total by the trailing id. "Index" = the index the seek walks; **new** ones are added by this work.

| Service | Endpoint | Who | Sort (keyset) | Size default / max | Index |
|---|---|---|---|---|---|
| order | `ListMyOrders` | Customer | `created_at DESC, id DESC` | 50 / 100 | `(account_id, created_at)` exists |
| order | `SearchOrders` | Support, Admin | `created_at DESC, id DESC` | 50 / 100 | `(account_id, created_at)` exists (account filter); `number` unique (one row); **new** `(status, created_at, id)`; **new** `(created_at, id)` |
| order | `ListCoupons` | Catalog manager, Admin | `created_at DESC, id DESC` | 50 / 100 | **new** `(created_at, id)` |
| fulfillment | `ListMyReturns` | Customer | `created_at DESC, id DESC` | 50 / 100 | `(account_id, created_at)` exists |
| fulfillment | `ListReturns` | Warehouse | `created_at ASC, id ASC` | 50 / 100 | **new** `(status, created_at, id)`; **new** `(created_at, id)` |
| fulfillment | `ListPackTasks` | Warehouse | `created_at ASC, id ASC` | 50 / 100 | **new** `(status, created_at, id) WHERE NOT cancelled_before_arrival`; **new** `(created_at, id) WHERE NOT cancelled_before_arrival` |
| fulfillment | `ListDeliveryFailures` | Support, Admin | `created_at ASC, shipment_id ASC` | 50 / 100 | **new** `(status, created_at, shipment_id)`; **new** `(created_at, shipment_id)` |
| inventory | `ListStockLevels` | Stock viewers | `sku_id ASC` | 50 / 100 | PK `sku_id` exists |
| inventory | `GetLedger` | Warehouse, Admin | `created_at DESC, id DESC` | 50 / 100 | `(sku_id, created_at, id)` exists |
| catalog | `ListReviews` | Public | `created_at DESC, id DESC` | 20 / 50 (gains `page_size`) | `(product_id, created_at)` exists |
| catalog | `AdminListReviews` | Support, Admin | `created_at DESC, id DESC` | 50 / 100 | `(product_id, created_at)` exists (product filter); **new** `(status, created_at, id)`; **new** `(created_at, id)` |
| catalog | `AdminListProducts` | Catalog manager, Admin | `updated_at DESC, id ASC` | 50 / 100 | **new** `(updated_at DESC, id ASC)` (mixed direction: `IsDescending(true, false)`; filters `status`, `category_id`, `q` apply on the walk) |
| catalog | `SearchProducts` | Public | per sort, below | 24 / 48 | **new** partial indexes for `price_asc`, `price_desc`, `newest` (below); none for relevance / rating |
| identity | `QueryAuditLog` | Admin | `occurred_at DESC, id DESC` | 50 / 200 | exists; moves to the shared codec |
| launch | `AdminListLaunches` | Catalog manager, Admin | `created_at DESC, id DESC` | 20 / 100 | small table; moves to the shared codec |
| notification | `ListNotifications` | Customer | `created_at DESC, id DESC` | fixed 20 (no `page_size`, unchanged) | `(account_id, created_at)` exists; moves to the shared codec |

`ListReviews` page size: today fixed at 20 with no request field. Builder's call: `page_size` default 20, max 50.

### Search keyset (`SearchProducts`)

The token tag is `search:<sort>`; a token made under another sort → `VALIDATION_FAILED` on `page_token`. The seek predicate is added to the existing parameterized SQL (`PublicService.QueryAsync`), values as parameters. Every ORDER BY keeps today's columns and ends in `p.id ASC`.

| Sort | ORDER BY (today, unchanged) | Token values |
|---|---|---|
| `price_asc` | `min_price_cents ASC NULLS LAST, id` | `min_price_cents` (nullable), `id` |
| `price_desc` | `min_price_cents DESC NULLS LAST, id` | same |
| `newest` (and `relevance` without `q`) | `published_at DESC NULLS LAST, id` | `published_at` (nullable), `id` |
| `rating` | `rating_sum::numeric / NULLIF(rating_count, 0) DESC NULLS LAST, rating_count DESC, id` | `rating_sum`, `rating_count`, `id` (the ratio is recomputed from the two ints in SQL, so it compares exactly) |
| `relevance` with `q` | `ts_rank_cd(search_vector, tsquery) DESC, published_at DESC NULLS LAST, id` | rank (`real`, round-trip), `published_at` (nullable), `id` |

- NULLS LAST seek: when the last row's key is non-null, the next page is `key beyond last OR (key = last AND tail beyond) OR key IS NULL`; when it is null, the next page is `key IS NULL AND tail beyond`.
- Relevance must still rank every text match (no index orders by `ts_rank_cd`); the gain there is only the rows not returned. Recorded in the ADR.
- The search read cache key (`search:{catalogVersion}:{hash(request)}`) hashes the canonical request, which now holds `page_token` instead of `page`; a catalog write still retires every cached page.
- The count query is removed (O2).
- Indexes (builder-check call, under O5 "an index per list matching filter + sort + id"): three **new** partial indexes on `products`, each `WHERE` the public-visibility predicate of `Visibility.PublicProductSql` (immutable, so allowed in a partial index): `(min_price_cents ASC NULLS LAST, id ASC)`, `(min_price_cents DESC NULLS LAST, id ASC)`, `(published_at DESC NULLS LAST, id ASC)`. They **replace** `ix_products_min_price_cents` and `ix_products_published_at` (single-column ascending: a backward scan gives NULLS FIRST, so they cannot serve the DESC NULLS LAST sorts; no other query uses them). 08-catalog §4.1 updated as built.

### Proto changes

For each switched request: remove `page`, add `page_token` (string); keep `page_size` (add it to `ListReviewsRequest`). For each response: add `next_page_token`; remove `total` (and `page`, `page_size` from `SearchProductsResponse`). Removed fields are `reserved` by number and name. Requests and responses that already have `page_token` / `next_page_token` keep their numbers.

### Read caches (HLD-ADR-023)

Only the cache *field* changes; keys, TTLs and invalidation stay. Lists whose field is `{status}:{skip}:{take}` or `{page}:{size}` (order `orders:{accountId}`, fulfillment `returns:{accountId}`, `returns`, `pack_tasks`, `failures`) use `{filters}:{size}:{page_token}`; SHA-256 fields of the canonical request (catalog, identity) hash the request with its token. An empty token is the first page.

### Indexes and migrations

One EF migration per service that gets new indexes (order, fulfillment, catalog), declared with `HasIndex` like the existing ones (names `ix_<table>_<cols>`). Plain `CREATE INDEX` inside the migration. Builder's call: the system is not live yet and these tables are small; `CONCURRENTLY` would need a non-transactional migration and is left for a later, live deployment.

### Docs (applied at the end, as built)

- New **HLD-ADR-024** "Cursor (keyset) pagination for every list" (Proposed): context = offset cost; decision = O1–O5; consequences = no page numbers, no totals, filter-changed tokens not rejected, edited products may skip/repeat, relevance still ranks all matches. HLD §7 gets a one-line convention + ADR table row; `doc/README.md` and the HLD header range → `HLD-ADR-001 … 024`.
- LLD rows: `02-inventory` §5 (`ListStockLevels`, `GetLedger`); `03-order` §5 (`ListMyOrders`, `SearchOrders`, `ListCoupons`) and its cache key table; `05-fulfillment` §5 (`ListMyReturns`, `ListPackTasks`, `ListReturns`, `ListDeliveryFailures`) and cache key table; `08-catalog` §4.1 indexes, §5 (`SearchProducts`, `ListReviews`, `AdminListProducts`, `AdminListReviews`), §6.2 ("Offset pagination" → keyset per sort), §6.3 fields; `06-identity`, `01-launch`, `09-notification` rows point at the shared codec; §4 index lists of order, fulfillment, catalog.
- 00-reliability: one line in §3 for `Bloom.Shared.Paging` (plumbing, like §7.8).

## Tests (TDD per task)

Per list endpoint: first page with `next_page_token` when more rows exist; following the token returns the next rows with no gap or repeat; last page has an empty token; rows that tie on the sort timestamp are split correctly across pages; unreadable token and token of another list → `VALIDATION_FAILED` on `page_token`; `page_size` bounds unchanged. Search: every sort across ≥ 3 pages including NULL prices / unpublished / unrated products, and a token from another sort rejected. Shared codec: round-trip of every value type, null, tamper and wrong-tag cases. Schema tests assert the new indexes. E2E API tests updated to the new fields so they compile (not run: no stack, same as PR #27). No load tests.

## Settled after the builder check (builder's calls, owner may correct)

- B1. Search gets the three partial indexes above and loses the two single-column ones (O5 applied to search).
- B2. Mixed-direction sorts (`AdminListProducts`, search) get indexes with matching per-column direction; same-direction sorts use plain ascending indexes (scanned backward for DESC).
- B3. The endpoint table is authoritative: "exists" indexes without a trailing `id` (`(account_id, created_at)` for orders and returns, `(product_id, created_at)` for reviews, notifications) stay; ties on `created_at` inside one account or product are few and sorted in memory.
- B4. G2 holds for unfiltered and indexed-filter reads (G2 text above); tests assert the indexes exist and pages are correct, not row-read counts.
- B5. Scope count: 13 offset lists + 3 cursor lists = 16 (the endpoint table).

## Left to the builder

- `PageToken` API shape and file layout; how each service maps its exception to its own `VALIDATION_FAILED`.
- Exact tag strings, as long as each list has its own and search adds the sort.
- Index names; whether a new two-column index can be dropped because an existing one already serves it (must be justified in the task review).
- Task split across services.
