# Read projections on API read endpoints — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** every API read handler that queries Postgres projects only the columns its response needs into a projection record, and one mapper turns that record into the proto response.

**Spec:** `docs/superpowers/specs/2026-11-29-read-projections-design.md` (approved). Read it before any task.

**Tech Stack:** .NET 10, EF Core (Npgsql), gRPC (Google.Protobuf).

## Global Constraints

- Internal refactor only. No change to any `.proto`, API, message, entity, `DbContext`, migration, or anything under `doc/` (AGENTS.md §9).
- Responses must be byte-for-byte the same: values, optional-field presence (`HasX`), repeated-field order, paging, totals, privacy masking, error codes and error paths.
- Only API read handlers and the view builders they call. Leave write paths (tracked loads that modify), consumers, workers and Redis reads alone.
- Pattern (spec approach A):
  - `.Select(x => new XxxRow(x.A, x.B, ...))` — `sealed record` with only the fields the response (or a check) uses. Keep `AsNoTracking()` where present (harmless, consistent).
  - One static mapper per response shape taking the record (`ToProto(XxxRow)` or the existing `XxxView` name). Keep the mapper where the old entity mapper lived.
  - Where a write handler returns the same proto from an entity it just saved, add `static XxxRow From(Entity e)` on the record and call the record mapper — do not keep a second entity mapper.
  - Domain helpers that take a whole entity only for a check (e.g. `Visibility.IsPublic(Product)`) — project the fields the check reads; add an overload on the projection or move the check into the query, whichever is the smaller diff and keeps the rule in one place.
  - Raw-SQL reads that already select explicit columns (e.g. Catalog search `CardRow`) are already projections: leave them.
  - EF's final `.Select` may only call members EF can translate or client-evaluate at the top level; do mapping (Timestamp, optional fields, `ToString("D")`) in the mapper, not in the query.
- **Do not run `dotnet test`.** The owner's other session runs the test suites. Verify with `dotnet build -c Release` from the worktree root (`TreatWarningsAsErrors` is on). Do not start the app.
- Worktree: `/Users/datnguynx/Project/Bloom/Bloom_Server/.claude/worktrees/feat+read-projections`, branch `feat/read-projections`. Commit each task as `refactor(<service>): project read queries`.

## Review Focus

- A response field silently lost or defaulted because the projection omitted a column the mapper (or a check) reads.
- Optional-field presence changed (`null` vs `0`/`""`), ordering or tie-breaks changed, `Total` counts changed.
- Customer privacy masking in Order history and any other caller-dependent field still applied.
- Write handlers that share a mapper still return identical protos via `Row.From(entity)`.
- Nothing outside API reads touched; no proto/schema/doc change.
- No duplicated mappers left behind; no dead entity mappers.

---

## Task 1: Catalog

**Files:** `src/Catalog/Bloom.Catalog/Services/PublicService.cs`, `ProductViews.cs`, `CustomerService.cs` (`ToProto(ReviewRow)`), `InternalService.cs`, `AdminService.Products.cs` (`AdminGetProduct`, `AdminListProducts`), `AdminService.Reviews.cs` (`AdminListReviews`), `AdminService.Categories.cs` / `AdminService.Skus.cs` / `AdminService.Images.cs` only where they share a mapper with a read (`PublicService.ToProto(CategoryRow)`, `ToProto(Sku, …)`, `ImageToProto`); `Domain/Visibility.cs` if a check needs a projected overload.

Reads: `ListCategories`, `GetProduct` (via `ProductViews.LoadPublicAsync`, `ProductOptions.LoadAsync`), `ListReviews` (incl. the product visibility check and `MyReview`), `SearchProducts` (option-value lookup; raw SQL already projected), `GetPricing`, `GetSku`, `AdminGetProduct`, `AdminListProducts`, `AdminListReviews`.

- [ ] Project each read; one record + mapper per response shape; writes reuse via `From`.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.

## Task 2: Order

**Files:** `src/Order/Bloom.Order/Domain/Views.cs`, `Services/CartService.cs`, `CustomerService.cs`, `StaffService.Orders.cs`, `StaffService.Coupons.cs`.

Reads: `GetCart` (`Views.CartAsync` cart lines), `ListMyOrders` / `SearchOrders` (`OrderPageAsync`), `GetOrder` customer + staff (`OrderAsync`: order, lines, history — keep the masking), `ListCoupons` (`CouponView`), `GetCheckoutSettings` (`SettingsView`). `OwnOrders` stays an `IQueryable` scope; project after it.

- [ ] Project each read; writes returning `Coupon` / `CheckoutSettings` reuse via `From`.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.

## Task 3: Fulfillment

**Files:** `src/Fulfillment/Bloom.Fulfillment/Domain/Views.cs`, `Services/CustomerService.cs`, `WarehouseService.Packing.cs`, `WarehouseService.Returns.cs`, `SupportService.cs`.

Reads: `ListMyReturns`, `GetCoverage` (customer + support), `ListPackTasks`, `ListReturns`, `ListDeliveryFailures`, and the `Views` builders they call.

- [ ] Project each read; writes sharing a view reuse via `From`.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.

## Task 4: Inventory

**Files:** `src/Inventory/Bloom.Inventory/Services/StockService.cs`, `WarehouseService.Reads.cs`.

Reads: `GetAvailability`, `ListStockLevels`, `GetLedger` (`ToView(LedgerRow)`), `GetSerial`.

- [ ] Project each read.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.

## Task 5: Identity

**Files:** `src/Identity/Bloom.Identity/Services/AccountService.cs`, `AdminService.cs`.

Reads: `GetMe`, `ListAddresses`, `ListStaff`, `QueryAuditLog`. Never project secrets (password hashes, TOTP secrets) into a read record.

- [ ] Project each read; writes sharing a mapper (e.g. address create/update) reuse via `From`.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.

## Task 6: Launch

**Files:** `src/Launch/Bloom.Launch/Domain/Views.cs`, `Services/CustomerService.cs`, `AdminService.cs`.

Reads: `GetLaunch`, `AdminGetLaunch`, `AdminListLaunches` and the `Views` builders they call. `GetWaitingRoomStatus` and anything served from Redis/`StateCache` stays as is. Admin write handlers that return the launch view reuse the projected loader/mapper.

- [ ] Project each Postgres read.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.

## Task 7: Payment + Notification

**Files:** `src/Payment/Bloom.Payment/Services/StaffService.cs`; `src/Notification/Bloom.Notification/Services/CustomerService.cs`.

Reads: `GetPayment`; `ListNotifications`, `GetUnreadCount` (already a count — leave if so). `GetWsTicket` only if it reads Postgres rows.

- [ ] Project each read.
- [ ] `dotnet build -c Release` green.
- [ ] Commit.
