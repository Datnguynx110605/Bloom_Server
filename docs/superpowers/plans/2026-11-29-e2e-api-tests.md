# E2E flow and API tests Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Prove, against a running Bloom stack over a real port, that every HLD §8 flow works (happy and unhappy paths, acted out as real users) and that every public endpoint behaves as its LLD says.

**Architecture:** A new xUnit v3 project `src/E2E/Bloom.E2E.Tests` talks only HTTP to the gateway at `BLOOM_E2E_URL` (`http://127.0.0.1:8088`), plus Mailpit (email codes and links), the fakes (Google ID tokens, Stripe pay, Shippo tracking) and Postgres (backdating timestamps only). The stack is the load-test compose stack with a new `deploy/e2e/docker-compose.yml` overlay. Fulfillment gets a `Fulfillment:Shippo:BaseUrl` setting so it can reach a new Shippo fake in `Bloom.LoadTest.Fakes`.

**Tech Stack:** .NET 10, xUnit v3, `System.Net.Http`, Npgsql (backdating), `System.Net.WebSockets.ClientWebSocket`, docker compose (Colima).

**Spec:** in-chat design approved by the owner on 2026-11-29 (bounded task; no spec file). Summary of what was decided:
- Stack: approach A. The e2e overlay on top of `deploy/compose/docker-compose.yml` + `deploy/loadtest/docker-compose.yml`, project name `bloom-e2e`. It drops grafana, loki, tempo and prometheus, removes CPU caps, publishes Postgres, MinIO and the fakes on loopback, and points Fulfillment at the Shippo fake.
- Shippo: the owner chose a configurable base URL (default today's `https://api.goshippo.com/`, like `Payment:Stripe:BaseUrl`) plus a fake.
- Time-based paths: the owner chose to backdate the one timestamp a sweep reads, directly in that service's Postgres; the real workers do the rest.
- Assertions: only what a user sees (HTTP responses, Mailpit emails, notifications API and hub). The DB is written only to backdate and is never read for assertions.
- No stack: the tests skip with a clear reason when `BLOOM_E2E_URL` is unset; the project builds with the solution.
- Out of scope: load, stress and spike tests (never run them).

Design it rests on: HLD §8.1–8.5 (flows), LLD 07 §5.1 (routes), each service LLD §5 (interfaces and error reasons) and §11 (test cases), 00-reliability §8 (error format), BI-01/BI-03 (no oversell, no double charge).

## Global Constraints

- `doc/` is read-only. Never create, edit, move or delete anything under `doc/` (AGENTS.md §9).
- Service code: the only allowed production change is Task 1 (`Fulfillment:Shippo:BaseUrl`). Nothing else under `src/*/Bloom.<Service>/` changes.
- **When a test shows the code disagrees with the docs:** keep the assertion as the doc states it and mark the test `[Fact(Skip = "DOC-MISMATCH <rule/req id>: <one line>")]`. Record it in the ledger with the doc line and the observed response. Never change service code or weaken the assertion to make it pass. The owner decides (AGENTS.md §8).
- Every test cites the rule, requirement or route it proves in its name or a one-line comment (for example `// ORD-R13`, `// LLD 07 §5.1`).
- Never run `deploy/loadtest/k6/load.js`, `spike.js` or `stress.js`.
- Never run any `colima` command. If `docker info` fails, stop and report "start Colima".
- No container may outlive the command that started it (user CLAUDE.md). The stack is started only by `deploy/e2e/run.sh`: it runs up, then the tests, then `down -v --remove-orphans` in a `trap`, all in one foreground command.
- Do not edit `deploy/compose/docker-compose.yml`, `deploy/loadtest/docker-compose.yml` or `deploy/docker/Dockerfile`. All stack changes go in `deploy/e2e/docker-compose.yml`. The one exception is that the fakes project gains files.
- `TreatWarningsAsErrors` is on: the build must be warning-free.
- Docker VM is 2 CPUs / ~3.8 GiB. If containers are OOM-killed (`docker inspect` `OOMKilled=true`), stop and report; do not tune service memory.
- Test isolation: every test creates its own customers, products, launches and coupons with a unique suffix (`Guid.NewGuid().ToString("N")[..8]`). It never depends on another test's data or on run order, so the suite can run twice on one stack.
- Every simulated user sends its own `X-Forwarded-For` (gateway trusts `LT_SUBNET`, LLD 07 §6.4) so production rate limits apply per user, as in real life. Customers use `100.64.x.y`, staff `100.127.255.x` and anonymous `100.96.x.y`, the ranges `deploy/loadtest/k6/lib/ip.js` uses. Every request sends `Origin: http://loadtest.bloom.test`.

## Review Focus

1. **Cold-start 504s.** The first call to a just-started service can exceed the gateway's upstream timeout. A GET, or a POST that carries an `Idempotency-Key`, that answers 504 is retried (at most 10, 1 s apart) by the shared client, and nothing else is. Test: `Infrastructure` self-test `RetriesOnlySafeRequestsOn504` (Task 3).
2. **Eventual consistency.** Effects carried by messages (order Paid after the webhook, stock after a receipt, a notification after an event) are awaited with `Poll.UntilAsync(probe, 30 s)`, never `Task.Delay`. A timeout message names what was awaited and its last value. Test: `PollReportsLastValueOnTimeout` (Task 3).
3. **TOTP replay.** Two staff sign-ins inside one 30 s step can be refused as a replay. `Staff.SignInAsync` waits for the next step and retries once, as `adminToken()` in `deploy/loadtest/k6/lib/auth.js` does. Test: `AdminSignsInTwiceInARow` (Task 3).
4. **Idempotency replays.** Every mutating endpoint that takes `Idempotency-Key` is tested with the same key twice, which must give the same result and one effect, and with the same key and another body, which must give the documented error. Tests are listed per route in Tasks 6 to 8.
5. **Presigned upload host.** Catalog signs MinIO URLs for host `minio:9000`. The test PUTs to `127.0.0.1:9000` with header `Host: minio:9000` so the SigV4 signature still matches. Test: `ImageUploadConfirmPublishes` (Task 5).

---

### Task 1: `Fulfillment:Shippo:BaseUrl` setting

**Files:**
- Modify: `src/Fulfillment/Bloom.Fulfillment/FulfillmentOptions.cs` (`ShippoOptions`, `Validate`)
- Modify: `src/Fulfillment/Bloom.Fulfillment/FulfillmentApp.cs:63-66`
- Modify: `src/Fulfillment/Bloom.Fulfillment/Shippo/ShippoClient.cs:9`
- Modify: `src/Fulfillment/Bloom.Fulfillment/appsettings.json` (add `"BaseUrl": "https://api.goshippo.com/"` under `Fulfillment:Shippo`)
- Test: the existing options/shell test class in `src/Fulfillment/Bloom.Fulfillment.Tests` (`ShellTests.cs`)

**Interfaces:**
- Produces: config key `Fulfillment__Shippo__BaseUrl` (absolute http/https URL ending in `/`), used by Task 2's overlay.

- [ ] **Step 1: Write the failing tests:** `ShippoBaseUrlDefaultsToShippo` (no override gives `https://api.goshippo.com/`), `ShippoBaseUrlOverrideIsUsed` (an override changes the `IShippo` client's `BaseAddress`) and `ShippoBaseUrlMustBeAbsoluteHttp` (`Validate` throws naming `Fulfillment:Shippo:BaseUrl` for `/v1` or `ftp://x`). Mirror how `Payment:Stripe:BaseUrl` is validated and tested in `src/Payment`.
- [ ] **Step 2:** Run `dotnet test src/Fulfillment/Bloom.Fulfillment.Tests --filter ShippoBaseUrl`. Expected: FAIL.
- [ ] **Step 3:** Add `public string BaseUrl { get; set; } = "https://api.goshippo.com/";` to `ShippoOptions`, validate it, and use `new Uri(options.Shippo.BaseUrl)` at registration. Delete `ShippoClient.BaseAddress` if nothing else uses it (grep first; `FakeShippo` builds absolute `next` URLs, so keep its value consistent).
- [ ] **Step 4:** Run the whole `Bloom.Fulfillment.Tests`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(fulfillment): configurable Shippo base URL for the e2e fake`.

### Task 2: Shippo fake and e2e controls in the fakes

**Files:**
- Create: `deploy/loadtest/fakes/Bloom.LoadTest.Fakes/ShippoFake.cs`
- Modify: `deploy/loadtest/fakes/Bloom.LoadTest.Fakes/Program.cs`, `Webhooks.cs`
- Test: `deploy/loadtest/fakes/Bloom.LoadTest.Fakes.Tests/FakesTests.cs`

**Interfaces:**
- Produces, served at `http://fakes:8080`, published by Task 3 on `127.0.0.1:8090`:
  - `/shippo/shipments/`, `/shippo/transactions/` (POST and paged GET, newest first, absolute `next` built from the request's own base), `/shippo/refunds/` and `/shippo/tracks/{carrier}/{number}`. These are the 5 calls `ShippoClient` makes, in Shippo's JSON shapes. Port the shapes from `src/Fulfillment/Bloom.Fulfillment.Tests/Infrastructure/FakeShippo.cs`. Rates must include both `Fulfillment__Shippo__StandardToken` and `ExpressToken` from the load-test env. A new label's tracking status is `PRE_TRANSIT`.
  - `POST /_e2e/shippo/tracks/{number}` with body `{ "status": "TRANSIT"|"DELIVERED"|"RETURNED"|"FAILURE"|"UNKNOWN", "substatus"?: string }`. It sets the status that `tracks/` returns, then POSTs `{"data":{"tracking_number":"<number>"}}` to `Fakes:Shippo:WebhookUrl` (`http://gateway:8080/webhooks/shippo/<secret>`). It returns the gateway's status code.
  - `GET /_e2e/shippo/labels?metadata=bloom:<shipmentId>` returns `{ trackingNumber, transactionId, voided }` so tests can find the tracking number a shipment got.
  - `POST /_e2e/stripe/sessions/{id}/pay` pays the session now (`StripeFake.Pay`) and delivers the signed `checkout.session.completed` webhook through the existing delivery code. It returns `{ delivered: bool }`, and 409 when the session is no longer open.
  - `POST /_e2e/stripe/sessions/{id}/webhook` delivers the completed webhook again for an already paid session (Stripe's at-least-once replay, BI-03).
- With `Fakes:Stripe:PayFraction=0` (set by the e2e overlay) nothing pays itself, so the tests decide every payment. Load-test behaviour is unchanged at the default of 1.

- [ ] **Step 1: Write the failing tests** in `FakesTests.cs`, using the project's existing `FakesApp.Build` pattern:
  - `ShippoLabelRoundTrip`: shipments, then transactions, then `SUCCESS` with a tracking number and `label_url`, then listed by `transactions/`.
  - `ShippoTrackControlChangesStatusAndPostsWebhook`: a capture endpoint receives the body with the tracking number, and `tracks/` then returns `DELIVERED`.
  - `ShippoRefundVoidsLabel`.
  - `StripeManualPayDeliversWebhookOnce`.
  - `StripeManualPayOnExpiredSessionIs409`.
  - `StripeWebhookReplayResendsSameSession`.
- [ ] **Step 2:** Run `dotnet test deploy/loadtest/fakes/Bloom.LoadTest.Fakes.Tests`. Expected: the new tests FAIL.
- [ ] **Step 3:** Implement `ShippoFake` (in-memory and thread-safe like `StripeFake`) and map the routes in `FakesApp.Build`. Extract the "pay + sign + POST with retries" part of `Webhooks.DeliverAsync` into a method the `_e2e` endpoint awaits.
- [ ] **Step 4:** Run the fakes tests. Expected: PASS.
- [ ] **Step 5:** Commit `test(fakes): Shippo fake and e2e payment/tracking controls`.

### Task 3: E2E stack overlay, run script and test infrastructure

**Files:**
- Create: `deploy/e2e/docker-compose.yml`, `deploy/e2e/run.sh` (executable), `deploy/e2e/README.md`
- Create: `src/E2E/Bloom.E2E.Tests/Bloom.E2E.Tests.csproj` and `src/E2E/Bloom.E2E.Tests/Infrastructure/{Stack.cs, Client.cs, Users.cs, Mailpit.cs, Fakes.cs, Db.cs, Poll.cs, Errors.cs}`
- Create: `src/E2E/Bloom.E2E.Tests/SmokeTests.cs`, `src/E2E/Bloom.E2E.Tests/InfrastructureTests.cs`
- Modify: `Bloom.slnx` (add the project), `Directory.Packages.props` (only if Npgsql is not already pinned)

**Interfaces:**
- Produces (all tests use these; exact names):
  - `Stack.Require()`: calls `Assert.Skip("BLOOM_E2E_URL is not set: start the stack with deploy/e2e/run.sh")` when unset. Exposes `Stack.Gateway` (`Uri`), `Stack.Mailpit` (`http://127.0.0.1:8025`), `Stack.Fakes` (`http://127.0.0.1:8090`), `Stack.Postgres(string db)` (connection string to `127.0.0.1:55432`, user/password from the dev compose), `Stack.Env(string name)` (reads `deploy/loadtest/loadtest.env` for `LT_*` values: admin email/password/TOTP, webhook secrets).
  - `sealed class Client` (one per simulated user): `Client(string ip, string? token = null)`. `SendAsync(HttpMethod, string path, object? body = null, Guid? idempotencyKey = null, IDictionary<string,string>? headers = null) -> Task<HttpResponseMessage>` sets Origin, `X-Forwarded-For`, Bearer and a cookie container for `bloom_rt`, and retries 504 only per Review Focus 1. Helpers: `GetJsonAsync`, `PostJsonAsync`, `PutJsonAsync`, `DeleteAsync` (each returns `JsonElement` after asserting 2xx with the body in the failure message), `Token` (settable).
  - `Errors`: `ExpectErrorAsync(this HttpResponseMessage, int status, string reason) -> Task<JsonElement>` and `ExpectValidationAsync(this HttpResponseMessage, string field)`, the same contract as `src/Order/Bloom.Order.Tests/Infrastructure/Api.cs`. `ExpectGatewayErrorAsync(status, reason)` covers the gateway's own errors (LLD 07 §5.3).
  - `Users`:
    - `Users.GoogleCustomerAsync(string? email = null) -> Task<Customer>` (fake ID token, then `POST /api/auth/google`).
    - `Users.PasswordCustomerAsync() -> Task<Customer>` (sign-up start, then the code from Mailpit, then verify, then complete).
    - `Users.AdminAsync() -> Task<Staff>` (password, then TOTP, with the Review Focus 3 retry).
    - `Users.StaffAsync(string role) -> Task<Staff>` (the admin invites, the invitation link comes from Mailpit, accept, MFA enrolment with the secret the response returns, then sign-in). Use the role strings the identity LLD defines.
    - `record Customer(Client Http, Guid Id, string Email)` and `record Staff(Client Http, Guid Id, string Email, string Role, string TotpBase32)`.
  - `Mailpit.WaitForAsync(string to, string subjectContains, TimeSpan? timeout = null) -> Task<MailpitMessage>`, with `record MailpitMessage(string Subject, string Text, string Html)` and `string ExtractCode()` / `Uri ExtractLink(string pathContains)`.
  - `Fakes`: `GoogleIdTokenAsync(email, name)`, `PayAsync(string sessionId)`, `ReplayWebhookAsync(string sessionId)`, `TrackAsync(string trackingNumber, string status, string? substatus = null)`, `LabelAsync(Guid shipmentId)`. Plus `static string SessionIdFromCheckoutUrl(string url)` (last path segment of `https://checkout.stripe.test/{id}`).
  - `Db.BackdateAsync(string db, string sql, params object[] args)` runs one parameterised `UPDATE`, asserts exactly 1 row was affected, and is used only to move timestamps into the past.
  - `Poll.UntilAsync<T>(Func<Task<T>> probe, Func<T, bool> done, string what, TimeSpan? timeout = null) -> Task<T>` (default 30 s, 250 ms interval).
  - `Catalog` builders, used by Tasks 5 to 11: `Shop.ProductAsync(Staff admin, long priceCents = 19900, int stock = 10, bool publish = true) -> Task<(Guid ProductId, Guid SkuId)>` and `Shop.LaunchAsync(Staff admin, int allocation, int purchaseLimit, int stock, TimeSpan opensIn, int admissionRate) -> Task<(Guid LaunchId, Guid ProductId, Guid SkuId)>`. Request shapes come from `deploy/loadtest/k6/lib/admin.js`.
- Overlay `deploy/e2e/docker-compose.yml`:
  - Postgres `ports: !override ["127.0.0.1:55432:5432"]`; minio `["127.0.0.1:9000:9000"]`; fakes `["127.0.0.1:8090:8080"]`.
  - `grafana`, `loki`, `tempo` and `prometheus` under `profiles: [e2e-off]`. Keep the otel-collector: services export to it, and it is cheap.
  - `cpus: !reset null` on every service that sets it. Memory limits stay as they are.
  - `Fulfillment__Shippo__BaseUrl: http://fakes:8080/shippo/` on fulfillment-api and fulfillment-worker, with `extra_hosts: !reset []`.
  - fakes env: `Fakes__Stripe__PayFraction: "0"`, `Fakes__Shippo__WebhookUrl: http://gateway:8080/webhooks/shippo/${LT_SHIPPO_WEBHOOK_SECRET}`.
- `run.sh [dotnet test args...]`:
  - Checks `docker info` and exits 2 with "start Colima" on failure.
  - `COMPOSE="docker compose -p bloom-e2e --env-file deploy/loadtest/loadtest.env -f deploy/compose/docker-compose.yml -f deploy/loadtest/docker-compose.yml -f deploy/e2e/docker-compose.yml"`.
  - `trap '$COMPOSE --profile loadtest --profile e2e-off down -v --remove-orphans' EXIT`.
  - `$COMPOSE up -d --build --wait` (retried once on failure, per the load-test README), then a wait until a gateway `GET /api/admin/launches` with an admin token answers non-5xx. Use a 90 s bound instead of a blind 70 s sleep: RabbitMQ is the reason.
  - `BLOOM_E2E_URL=http://127.0.0.1:8088 dotnet test src/E2E/Bloom.E2E.Tests "$@"`, then it exits with the test exit code.
  - Never start the `k6` or `verify` services.
- [ ] **Step 1: Write `InfrastructureTests`** (these need no stack):
  - `RetriesOnlySafeRequestsOn504`, against a local `HttpListener` or `TestServer` stub answering 504 twice then 200. A GET gets 3 calls. A POST without a key gets 1 call and returns the 504.
  - `PollReportsLastValueOnTimeout`.
  - `SessionIdFromCheckoutUrlTakesLastSegment`.
  - `ExtractCodeFindsSixDigits`.
- [ ] **Step 2: Write `SmokeTests`** (they need the stack):
  - `GatewayIsReady`: `/readyz` gives 200.
  - `UnknownRouteIs404`: LLD 07 §5.1 "anything else".
  - `AdminSignsInTwiceInARow`.
  - `GoogleCustomerSeesProfile`: `/api/me/profile` gives 200 with the email.
  - `PasswordCustomerSignsUpViaMailpitCode`.
  - `StaffInvitationGivesWorkingStaffOfRole` with role `warehouse`.
- [ ] **Step 3:** Implement the infrastructure, the overlay, `run.sh` and the README. The README covers what the stack is, the one command, its cleanup, and the DOC-MISMATCH skip convention.
- [ ] **Step 4:** Run `dotnet test src/E2E/Bloom.E2E.Tests` without the env var. Expected: `InfrastructureTests` pass and the smoke tests are skipped with the reason. Then run `deploy/e2e/run.sh --filter "FullyQualifiedName~SmokeTests"`. Expected: all pass, and afterwards `docker ps -a --filter name=bloom-e2e` and `docker volume ls --filter name=bloom-e2e` list nothing.
- [ ] **Step 5:** Commit `test(e2e): stack overlay, run script and test infrastructure`.

**Tasks 4 to 8: API tests.** One test class per route group. Every route in the inventory below gets:
- (a) a happy call asserting the documented response shape and status;
- (b) no token, answering 401 from the gateway, except public routes;
- (c) a wrong-kind caller (customer on staff routes, staff on customer routes, staff of a role LLD 07 §5.1 excludes), answering 403;
- (d) at least one bad input answering `VALIDATION_FAILED` that names the field;
- (e) every error reason the owning LLD §5 lists for that endpoint that a black-box user can trigger.

Read the owning LLD §5 and §11 first: their test-case IDs are the checklist. Reasons that only internal states can trigger are skipped, and listed as such in a comment at the top of the class. Group (b) and (c) into `[Theory]` tables per class.

### Task 4: API tests: identity and gateway edges

**Files:** Create `src/E2E/Bloom.E2E.Tests/Api/IdentityApiTests.cs` and `src/E2E/Bloom.E2E.Tests/Api/GatewayApiTests.cs`
**Routes:**
- `/api/auth/*`: sign-up start, verify, complete; sign-in; google; password-reset request and confirm; `staff/mfa`; `staff/invitations/accept`.
- `POST /auth/refresh`: needs the cookie, and checks Origin.
- `/api/me/*`: profile, email and email/confirm, password, google link and unlink, addresses GET/PUT/DELETE, account DELETE, sign-out, sign-out-everywhere.
- `/api/admin/staff/*`: invitations, members, role, deactivate, reactivate, reset-mfa.
- `/api/admin/audit/entries`.
- Gateway: CORS preflight from an allowed and a foreign Origin, the request body limit (LLD 07 §6.5), the `auth` rate-limit policy answering 429 with `Retry-After` when one IP exceeds it, a revoked session rejected after sign-out-everywhere (LLD 07 §6.2, §6.3, polled), and `/healthz`.
- [ ] Write the tests, run `deploy/e2e/run.sh --filter "FullyQualifiedName~Api.IdentityApiTests|FullyQualifiedName~Api.GatewayApiTests"` until they pass or are DOC-MISMATCH-skipped, then commit `test(e2e): identity and gateway API tests`.

### Task 5: API tests: catalog

**Files:** Create `src/E2E/Bloom.E2E.Tests/Api/CatalogApiTests.cs`
**Routes:**
- Public: `/api/catalog/categories`, `/products` (paging, search, filter), `/products/by-slug/{slug}`, `/products/{id}/reviews`.
- Reviews: `PUT` and `DELETE /api/reviews/{product_id}` (REV rules: a review needs a delivered purchase. Satisfy that by driving one order to Delivered with the Task 10 flow helper, or assert the documented refusal if no helper exists yet).
- Admin: every `/api/admin/catalog/*` route: categories, products CRUD, options, eligibility, publish, archive, reactivate, skus, price, active, images upload/confirm/order/delete, review moderation hide/unhide (Support and Admin only).
- Include `ImageUploadConfirmPublishes` (Review Focus 5) and version conflicts on stale `version` (00-reliability §9).
- [ ] Write, run with filter `Api.CatalogApiTests`, and commit `test(e2e): catalog API tests`.

### Task 6: API tests: order and payment

**Files:** Create `src/E2E/Bloom.E2E.Tests/Api/OrderApiTests.cs` and `src/E2E/Bloom.E2E.Tests/Api/PaymentApiTests.cs`
**Routes:**
- `/api/cart`, `/api/cart/lines` PUT and DELETE.
- `POST /api/checkout`: the `checkout` policy, `Idempotency-Key` required, same-key replay, and same key with another body.
- `/api/orders`, `/api/orders/{id}`, `/api/orders/{id}/cancel`.
- `/api/admin/orders`, `/{id}`, `/{id}/cancel`.
- `/api/admin/coupons` CRUD and deactivate, plus a coupon applied at checkout (PRM rules).
- `/api/admin/settings/checkout` and `/express-fee` (Admin only).
- `/api/admin/payments/{order_id}`.
- `POST /webhooks/stripe` with a bad signature (rejected) and a duplicate event (one effect, BI-03).
- [ ] Write, run with filter `Api.OrderApiTests|Api.PaymentApiTests`, and commit `test(e2e): order and payment API tests`.

### Task 7: API tests: launch and inventory

**Files:** Create `src/E2E/Bloom.E2E.Tests/Api/LaunchApiTests.cs` and `src/E2E/Bloom.E2E.Tests/Api/InventoryApiTests.cs`
**Routes:**
- `GET /api/launches/{id}`; waiting-room POST and GET (`wr-join` and `wr-status` policies).
- Every `/api/admin/launches/*` route: list, create, get, products, skus, allocation, purchase-limit, release-date, launch-time, admission-rate, publish. This includes edits refused after publish or after opening, per LLD 01 §5.
- `/api/admin/inventory/receipts`, `/adjustments` (the `Idempotency-Key` replay), `/stock`, `/ledger/{sku}`, `/serials/{serial}`, with the per-method role narrowing from LLD 02 §5 for Warehouse, Catalog manager and Support.
- [ ] Write, run with filter `Api.LaunchApiTests|Api.InventoryApiTests`, and commit `test(e2e): launch and inventory API tests`.

### Task 8: API tests: fulfillment, notification, DLQ, Shippo webhook

**Files:** Create `src/E2E/Bloom.E2E.Tests/Api/FulfillmentApiTests.cs`, `src/E2E/Bloom.E2E.Tests/Api/NotificationApiTests.cs` and `src/E2E/Bloom.E2E.Tests/Api/DlqApiTests.cs`
**Routes:**
- Every `/api/admin/fulfillment/*` route: tasks, start, serials, unassign, replace, complete, handover, returns, receive, inspection, decision, returned-to-sender, lost, dismiss, failures, warranty.
- `/api/returns` POST and GET; `/api/warranty/{serial}`.
- `/api/notifications`, `unread-count`, `read`, `read-all`, `ws-ticket`.
- The hub `/api/notifications/hub`: a valid one-time ticket connects; a reused ticket, a missing ticket and a foreign Origin are refused (LLD 09 §5, LLD 07 §5.1).
- `/api/admin/dlq/{service}/*` for all 8 services: list queues, list messages, replay, replay-all, delete. Admin only. An empty DLQ is the happy case; an unknown queue or message gives the documented reason.
- `POST /webhooks/shippo/{secret}`: a wrong secret gives 404, no tracking number gives 400, an unknown tracking number gives 200, and a body over 64 KB gives 413 (`ShippoWebhook.cs` and LLD 05 §6.3).
- [ ] Write, run with filter `Api.FulfillmentApiTests|Api.NotificationApiTests|Api.DlqApiTests`, and commit `test(e2e): fulfillment, notification and DLQ API tests`.

**Tasks 9 to 11: flow tests.** Each test acts out real users step by step through the gateway. Customers browse, add to cart, check out, pay through the fake, and wait for emails and notifications. Staff pick, pack, hand over and decide. Each step asserts what that user would see. Unhappy paths are separate tests in the same class. Read HLD §8.x and every participant's LLD §6 first.

### Task 9: Flows: launch → checkout (HLD §8.1) and pre-order stock arrival (HLD §8.5)

**Files:** Create `src/E2E/Bloom.E2E.Tests/Flows/LaunchFlowTests.cs` and `src/E2E/Bloom.E2E.Tests/Flows/PreorderFlowTests.cs`
**Happy paths:**
- Customers join before opening, poll status until admitted, check out with the pass, pay, and see the order *Awaiting stock* plus the confirmation email.
- Receiving goods allocates them to the oldest backorders first (INV-R10), and the order becomes *Paid* and ready to fulfil once the launch is released (LCH-R19).

**Unhappy paths:**
- Checkout without a pass, with another user's pass, and reusing a consumed pass.
- An expired pass, by backdating its expiry in the launch DB.
- Over the purchase limit.
- Sold out: allocation 2, 3 admitted buyers, and the third gets `SOLD_OUT`, with held + sold never above allocation (BI-01).
- A checkout replay with the same `Idempotency-Key` gives the same order.
- A waiting pre-order cancelled before stock arrives: the backorder is removed and the unit is not allocated to it.
- [ ] Write, run with filter `Flows.LaunchFlowTests|Flows.PreorderFlowTests`, and commit `test(e2e): launch and pre-order flows`.

### Task 10: Flows: regular purchase, payment and expiry (HLD §8.2), cancellation (HLD §8.3)

**Files:** Create `src/E2E/Bloom.E2E.Tests/Flows/PurchaseFlowTests.cs`, `src/E2E/Bloom.E2E.Tests/Flows/PaymentFlowTests.cs` and `src/E2E/Bloom.E2E.Tests/Flows/CancellationFlowTests.cs`. Also create `src/E2E/Bloom.E2E.Tests/Infrastructure/Journeys.cs` with `Journeys.DeliveredOrderAsync(Customer, Staff admin) -> Task<(Guid OrderId, string Serial, Guid ShipmentId)>`, which Tasks 5 and 11 reuse.
**Happy path:** browse, cart, checkout (standard and express shipping), pay, *Paid*. Warehouse staff start the task, assign serials, complete and hand over. The tracking control moves the shipment to *Delivered*. Each status change brings the customer an email and a notification, and the warranty shows the serial.

**Unhappy paths:**
- Never pay, then backdate the order's payment deadline: the expiry sweep cancels it, stock is released, and the cancel email arrives.
- A late payment after expiry gets refunded automatically (HLD §8.2 else-branch) and the customer is told the reservation expired.
- A duplicate webhook replay gives one charge and one Paid transition (BI-03).
- Checkout of more than the stock, an inactive SKU, and an expired or used-up coupon.
- The customer cancels before packing: refund, release, and coupon use restored.
- Support cancels after packing but before pickup.
- The customer's cancel after packing is refused with the documented reason.
- [ ] Write, run with filter `Flows.PurchaseFlowTests|Flows.PaymentFlowTests|Flows.CancellationFlowTests`, and commit `test(e2e): purchase, payment and cancellation flows`.

### Task 11: Flows: return → refund (HLD §8.4) and delivery failure

**Files:** Create `src/E2E/Bloom.E2E.Tests/Flows/ReturnFlowTests.cs` and `src/E2E/Bloom.E2E.Tests/Flows/DeliveryFailureFlowTests.cs`
**Happy path:** from `Journeys.DeliveredOrderAsync`, the customer asks for a return and gets a return label (fake). Tracking moves it to *In transit*, then *Received*. Warehouse records the inspection, Support decides, the refund amount follows RET-R06/R07/R13/R14, the order shows *Returned* or *Partially returned*, and the refund email arrives.

**Unhappy paths:**
- A return outside the window, by backdating the delivery time.
- A second return of the same unit.
- A rejected inspection, so no refund.
- Delivery failure (ORD-R12, R13, R17): the parcel is returned to sender and the documented refund or reship follows; the parcel is marked lost; a failure is dismissed.
- [ ] Write, run with filter `Flows.ReturnFlowTests|Flows.DeliveryFailureFlowTests`, and commit `test(e2e): return and delivery-failure flows`.

### Task 12: Full run and cleanup

- [ ] Run `deploy/e2e/run.sh` (the whole suite) once. Record passed, failed and skipped counts, and every DOC-MISMATCH skip with its reason, in the ledger.
- [ ] Verify cleanup. `docker ps -a --filter name=bloom-e2e` and `docker volume ls --filter name=bloom-e2e` must list nothing. Then remove the images this work built (`docker image ls --filter reference='bloom-lt-*'`), plus `grafana/k6` and `curlimages/curl` only if this work pulled them.
- [ ] Commit any README fixes `docs(e2e): ...` (never under `doc/`).
