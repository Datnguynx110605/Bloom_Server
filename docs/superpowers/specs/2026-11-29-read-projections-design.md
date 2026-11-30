# Read projections on API read endpoints — Design (short)

Status: approved by owner 2026-11-29. Size: bounded (internal only).

## Intent
Every API read fetches only the columns its response needs, instead of loading whole entities with `AsNoTracking().ToListAsync()` and mapping them in memory. Wide columns (`description_html`, `specs`, `search_vector`, `ship_to`, …) stop travelling on reads that don't use them.

## Goals
- Every gRPC read handler that answers from Postgres (Get / List / Search / Status style), in Catalog, Order, Fulfillment, Inventory, Identity, Launch, Payment and Notification, plus the view builders they call, ends its queries in `.Select(...)` into a narrow projection.
- Each response shape has one projection record and one mapper `ToProto(record)` / `XxxView(record)`.

## Non-goals
- Write paths that load tracked entities to change them; consumers; workers; internal-only flows that aren't API reads.
- Redis reads (Launch waiting-room status, caches) — no Postgres query to project.
- Any proto, API, message, schema, migration or `doc/` change.

## Anti-goals
- Any change in response content: field values, optional-field presence, ordering, paging, privacy masking (e.g. order history `actor_id` / `reason` for customers), error codes.

## Approaches
- **A. Projection record + mapper (picked by owner).** `.Select(x => new XxxRow(...))` into a `sealed record` holding only the needed fields; static `ToProto(XxxRow)` builds the proto. Writes that already hold the saved entity call `XxxRow.From(entity)` and reuse the mapper. One mapping place per response; matches "map projection to API response".
- B. `.Select` straight into proto. Smaller diff, but expression trees can't set proto optional fields or fill repeated fields, so about half the reads would fall back to A — two styles.
- C. Partial entities via a shared `Expression<Func<Entity, Entity>>`. Rejected: half-filled entities look complete and a later edit silently reads defaults.

## Decided
- Existence or visibility checks inside a read (e.g. `ListReviews` loading a whole `Product` for `Visibility.IsPublic`) load only the fields the check needs.
- Work happens in worktree `feat/read-projections` off `main`.
- Verification here is `dotnet build` only; the owner's other session runs the test suites. The existing integration tests are the proof that responses are unchanged.

## Left to the builder
Record names and placement (next to each service's existing mapper), the per-endpoint field lists, and whether a record is shared by several reads of the same shape.
