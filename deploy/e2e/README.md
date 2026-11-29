# Bloom e2e stack

Black-box tests of the whole backend through the gateway (`src/E2E/Bloom.E2E.Tests`). The stack is the load-test stack
(`deploy/loadtest`, gateway and the 8 services, each as an `-api` and a `-worker`) with a few changes in `docker-compose.yml` here:

- no CPU caps (memory limits unchanged), Grafana, Loki, Tempo and Prometheus off (profile `e2e-off`); the OpenTelemetry collector stays;
- Shippo and Stripe are the fakes: `Fulfillment__Shippo__BaseUrl` points at `http://fakes:8080/shippo/`, Stripe is paid by the tests
  (`Fakes__Stripe__PayFraction=0`), and the fakes post the Shippo tracking webhook to the gateway;
- loopback ports for the tests: gateway `127.0.0.1:8088`, Mailpit `8025`, fakes `8090`, MinIO `9000`, Postgres `55432`.

Mail goes to Mailpit, so sign-up codes and staff invitations are read from it. The admin is the one seeded by `deploy/loadtest/seed-staff.sql`.
**DEV-ONLY KEYS:** everything comes from `deploy/loadtest/loadtest.env`; see the warning in `deploy/loadtest/README.md`.

## Run

Needs Docker (Colima) running, `python3` (stdlib only) and the .NET SDK. Stop the dev stack and the load-test stack first: they publish
the same ports (8025, 15672).

```bash
deploy/e2e/run.sh                                          # everything
deploy/e2e/run.sh --filter "FullyQualifiedName~SmokeTests" # arguments go to `dotnet test`
```

The script starts the stack (`up -d --build --wait`, once more if that fails), waits up to 90 s until the gateway answers an admin call
(RabbitMQ needs about 70 s after a create), runs `dotnet test src/E2E/Bloom.E2E.Tests` with `BLOOM_E2E_URL=http://127.0.0.1:8088`, and exits
with the test exit code. The first start builds the images (several minutes).

## Cleanup

`run.sh` always removes the stack when it ends, even on failure or Ctrl-C (`down -v --remove-orphans` in an `EXIT` trap): no containers,
networks or volumes of the project `bloom-e2e` remain. To check:

```bash
docker ps -a --filter name=bloom-e2e
docker volume ls --filter name=bloom-e2e
```

The `bloom-lt-*` images it builds stay (they are shared with the load-test stack). If Docker is not reachable the script exits 2 with
"start Colima".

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
