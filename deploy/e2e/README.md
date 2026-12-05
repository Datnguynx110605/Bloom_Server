# Bloom e2e stack

Black-box tests of the whole backend through the gateway (`src/E2E/Bloom.E2E.Tests`). The stack is the load-test stack
(`deploy/loadtest`, gateway and the 8 services, each as an `-api` and a `-worker`) with a few changes in `docker-compose.yml` here:

- no CPU caps (memory limits unchanged), Grafana, Loki, Tempo, Prometheus and the OpenTelemetry collector off (profile `e2e-off`, to save VM memory);
- Shippo and Stripe are the fakes: `Fulfillment__Shippo__BaseUrl` points at `http://fakes:8080/shippo/`, Stripe is paid by the tests
  (`Fakes__Stripe__PayFraction=0`), and the fakes post the Shippo tracking webhook to the gateway;
- ports for the tests: gateway `127.0.0.1:8088`, fakes `127.0.0.1:8090`, MinIO `127.0.0.1:9000` and Postgres `127.0.0.1:55432` are bound to loopback.
  Mailpit `8025` (and RabbitMQ `15672`) come from `deploy/loadtest/docker-compose.yml` and are published on all interfaces; the tests reach them on
  `127.0.0.1` only because Colima forwards the port there;

Mail goes to Mailpit, so sign-up codes and staff invitations are read from it. The admin is the one seeded by `deploy/loadtest/seed-staff.sql`.
**DEV-ONLY KEYS:** everything comes from `deploy/loadtest/loadtest.env`; see the warning in `deploy/loadtest/README.md`.

## Run

Needs Docker (Colima) running, `python3` (stdlib only) and the .NET SDK. Stop the dev stack and the load-test stack first: they publish
the same ports (8025, 15672).

```bash
deploy/e2e/run.sh                                          # everything
deploy/e2e/run.sh --filter "FullyQualifiedName~SmokeTests" # arguments go to `dotnet test`
```

The script builds the 11 images one at a time (`build <service>`; `up --build` builds them in parallel and 11 .NET builds at once compete for the machine's
memory and CPU), starts the stack (`up -d --wait`, once more if that fails), waits up to 90 s until the gateway answers an admin call
(RabbitMQ needs about 70 s after a create), runs `dotnet test src/E2E/Bloom.E2E.Tests` with `BLOOM_E2E_URL=http://127.0.0.1:8088`, and exits
with the test exit code. The first start builds the images (several minutes).

## Full run vs per-group runs

On the 2-CPU / 3.8 GiB Colima VM, `run.sh` without a filter does not finish: the VM's OOM killer takes out `identity-api` or `order-api` about 21-27 minutes
in, and every later test then fails with 503. The cause is memory, not a test: about 20 .NET services each grow to roughly 150 MiB as the run goes on.
The accepted evidence on that VM is the per-group `--filter` runs below (one per task of the plan, `docs/superpowers/plans/2026-11-29-e2e-api-tests.md`);
each ends with the stack removed.

| Group | Filter |
|---|---|
| Smoke | `FullyQualifiedName~SmokeTests` |
| Identity, gateway | `FullyQualifiedName~Api.IdentityApiTests\|FullyQualifiedName~Api.GatewayApiTests` |
| Catalog | `FullyQualifiedName~Api.CatalogApiTests` |
| Order, payment | `FullyQualifiedName~Api.OrderApiTests\|FullyQualifiedName~Api.PaymentApiTests` |
| Launch, inventory | `FullyQualifiedName~Api.LaunchApiTests\|FullyQualifiedName~Api.InventoryApiTests` |
| Fulfillment, notification, DLQ | `FullyQualifiedName~Api.FulfillmentApiTests\|FullyQualifiedName~Api.NotificationApiTests\|FullyQualifiedName~Api.DlqApiTests` |
| Launch, pre-order flows | `FullyQualifiedName~Flows.LaunchFlowTests\|FullyQualifiedName~Flows.PreorderFlowTests` |
| Purchase, payment, cancellation flows | `FullyQualifiedName~Flows.PurchaseFlowTests\|FullyQualifiedName~Flows.PaymentFlowTests\|FullyQualifiedName~Flows.CancellationFlowTests` |
| Return, delivery-failure flows | `FullyQualifiedName~Flows.ReturnFlowTests\|FullyQualifiedName~Flows.DeliveryFailureFlowTests` |

- **One test at a time.** `xunit.runner.json` sets `maxParallelThreads` to 1: with two tests at once the 320 MiB identity container was still OOM-killed
  (after about 14 minutes). A full run therefore takes 31 minutes or more, including the expired-pass test (LCH-R09), which waits about 11 minutes.
- **A bigger VM.** With about 6 GiB of VM memory a full run should fit, and `maxParallelThreads` can be raised again (not tried).
- **Password hashing goes through a gate of 1.** `Client` lets one request at a time run the POST routes that hash with Argon2id (sign-in, sign-up
  complete, staff invitation accept, password-reset confirm, change password). Each hash takes 64 MiB (LLD 06 §6.1) and the load-test overlay caps
  identity at 320 MiB, so a few at once got it OOM-killed. A new password route must be added to `Client.Argon2Routes`.

## Cleanup

`run.sh` always removes the containers, networks and volumes when it ends, even on failure or Ctrl-C (`down -v --remove-orphans` in an `EXIT` trap): no containers,
networks or volumes of the project `bloom-e2e` remain. To check:

```bash
docker ps -a --filter name=bloom-e2e
docker volume ls --filter name=bloom-e2e
```

The images stay on purpose, so the next run skips the build. If Docker is not reachable the script exits 2 with "start Colima".

### Remove images (when you are done for good)

`run.sh` does not remove images. The stack builds these 11 images; they are named `bloom-lt-*` because the load-test stack uses the same
names, so removing them also removes the load-test stack's images (it rebuilds them on its next start). Run after `run.sh` has finished:

```bash
docker image rm bloom-lt-migrate bloom-lt-fakes bloom-lt-gateway bloom-lt-identity bloom-lt-catalog bloom-lt-inventory \
  bloom-lt-launch bloom-lt-order bloom-lt-payment bloom-lt-fulfillment bloom-lt-notification
docker image ls 'bloom-lt-*'   # lists nothing
```

It may also leave base images it pulled: `mcr.microsoft.com/dotnet/sdk:10.0`, `mcr.microsoft.com/dotnet/aspnet:10.0`, `postgres:17.6`,
`rabbitmq:4.1.4-management`, `redis:8.2.3`, `axllent/mailpit:v1.27.10`, `alpine/minio:RELEASE.2025-10-15T17-29-55Z` and
`amazon/aws-cli:2.40.1`. These are shared with the dev stack (`deploy/compose`) and the
load-test stack, so remove them only if you do not use those either (`docker image rm <name>`).

## Tests without a stack

`dotnet test src/E2E/Bloom.E2E.Tests` without `BLOOM_E2E_URL` runs only `InfrastructureTests`; every test that needs the stack is skipped
with the reason "BLOOM_E2E_URL is not set".

## When a test shows the code disagrees with the docs

`doc/` is the approved design (AGENTS.md section 1) and is never edited by a test change. If a test fails because the service does not do what
the doc says, keep the assertion as the doc states it and mark the test

```csharp
[Fact(Skip = "DOC-MISMATCH ORD-R13: one line on what differs")]
```

with the rule, requirement or route ID. Record the doc line and the observed response in the ledger and report it to the owner, who
decides which side is right (AGENTS.md section 8). Never change service code and never weaken the assertion to make a test pass.
