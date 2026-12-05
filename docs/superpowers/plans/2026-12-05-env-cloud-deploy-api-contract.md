# Per-service env files, k3s-on-EC2 deployment, API contract — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Per-service env files, Kustomize manifests (`single` + `ha`) for k3s on EC2 with Sealed Secrets and a GitHub Actions deploy, and a frontend API contract (`api-contract.md` + generated `openapi.yaml`), with no service code changes.

**Architecture:** Config reaches .NET only through env vars (`Svc__Key`). Each service's `src/<Service>/.env` is sealed into one Secret `<svc>-env` that only that service's pods mount. One Kustomize base holds every workload; `overlays/single` trims it to one node, `overlays/ha` adds the HLD §9.5 HA pieces. Every check (env keys, manifests, workflows, OpenAPI, contract coverage) is a script that runs in CI and locally through pinned Docker images.

**Tech Stack:** Kustomize (kubectl built-in), k3s, CloudNativePG, RabbitMQ 4.1 StatefulSet, Redis 8.2 (+ Sentinel on `ha`), Sealed Secrets, KEDA, cert-manager, ingress-nginx, Linkerd (`ha`), GitHub Actions, protoc + `protoc-gen-openapi` (google/gnostic), Python 3 stdlib for scripts.

**Spec:** `docs/superpowers/specs/2026-12-05-env-cloud-deploy-api-contract-design.md` (approved 2026-12-05). Read it with this plan; § references below are to the spec unless prefixed `HLD`.

## Global Constraints

- No service code changes (`src/**/*.cs`, `*.csproj`, `appsettings*.json`, `.proto` untouched). (§2 non-goals)
- No real secret committed anywhere; `.env.example` secret values blank; `src/*/.env` and `deploy/k8s/data.env` gitignored. (anti-goals)
- Each Deployment mounts only its own service's Secret (`<svc>-env`); the JWT key lives only in `identity-env`. (HLD §9.1)
- `overlays/ha` = HLD §9.5 exactly: RabbitMQ 3-node quorum, CNPG primary + 1 replica, PgBouncer Pooler (transaction mode) with per-service budgets, Redis replica + automatic failover for gateway and launch, launch Redis AOF `appendfsync everysec`, HPA on gateway and launch API, KEDA on workers, Linkerd mTLS + allow rules. Never trim it to fit; raise the instance size instead. (§6.8)
- `single` fits 1× t3.xlarge (16 GB) with ~2 GB headroom; `ha` fits 3× t3.large with ~15% headroom. (§6.4, §6.8, §10)
- Kubernetes Service names equal the hostnames the configs use (`catalog`, `identity`, `gateway-redis`, `rabbitmq`, …). (§6.1)
- Probes: API `/readyz` (readiness) + `/healthz` (liveness); worker `/healthz` only. (HLD-ADR-020)
- Ports: 8080 HTTP/1.1, 8081 gRPC (HTTP/2), set through `Kestrel__Endpoints__*`.
- Deploy runs only after `ci` succeeds on `main`; never from feature branches. (§6.6)
- Pin every image, chart and tool version. x86 (amd64) only. (§6.4)
- Docker is used only for test stacks and pinned tool containers (`docker run --rm`); at the end of each task that used Docker, remove every container, network, volume and pulled image it created (CLAUDE.md). Never run `colima`. Never run the app.
- Nothing under `doc/` changes in Tasks 1–11. The approved doc edits (§8) happen in Final review step 0.
- Every design choice traces to a spec section or HLD/ADR ID; anything visible outside the deployment that the spec does not cover → record a `Ruling:` in the ledger (execution autonomy).

## Fixed names (every task uses these)

| Thing | Name |
|---|---|
| Namespace | `bloom` |
| Service keys (`<svc>`) | `gateway identity catalog inventory launch order payment fulfillment notification` |
| Deployments | `<svc>-api`, `<svc>-worker` (labels `app.kubernetes.io/name: <svc>`, `app.kubernetes.io/component: api\|worker`, `app.kubernetes.io/part-of: bloom`) |
| Service / ServiceAccount | `<svc>` (Service selects the api pods; ports `http` 8080, `grpc` 8081) |
| Per-service Secret | `<svc>-env` (SealedSecret of the same name, `base/services/<svc>/sealed-secret.yaml`) |
| Image names in base | `bloom-<svc>`, `bloom-migrate` (CI rewrites to `ghcr.io/<owner>/bloom-<svc>:<sha>`) |
| Redis (8; payment has none) | StatefulSet + Service `<svc>-redis`; `ha` adds `gateway-redis-sentinel`, `launch-redis-sentinel` (port 26379, Sentinel master name `<svc>-redis`) |
| Postgres | CNPG Cluster `bloom-pg` (Service `bloom-pg-rw`); Database `bloom_<svc>` owned by role `<svc>`; extra role `inventory_app`; role password Secrets `pg-role-<role>` (type `kubernetes.io/basic-auth`) |
| Poolers | one CNPG Pooler per service `pg-pooler-<svc>` (transaction mode) — the per-service server-connection budget is that Pooler's `default_pool_size` (HLD-ADR-004) |
| RabbitMQ | StatefulSet + Service `rabbitmq` (headless `rabbitmq-nodes`); Secrets `rabbitmq-definitions` (key `definitions.json`), `rabbitmq-erlang-cookie`, `keda-rabbitmq` (key `host`, management URL) |
| Migrations | kustomization `deploy/k8s/migrate/`, Job `migrate`, Secret `migrate-credentials` (`PG_HOST`, `PG_USER_<SVC>`, `PG_PASSWORD_<SVC>`) |
| Other Secrets | `cnpg-backup-s3`, `ghcr-pull` (dockerconfigjson), `grafana-admin` |
| Placeholder marker | annotation `bloom.dev/placeholder: "true"` on every committed SealedSecret not yet sealed |
| Deploy state | ConfigMap `deploy-state`, key `sha` |
| Site config | `deploy/k8s/overlays/<profile>/site.env` (`API_HOST=api.example.com`), fed by Kustomize `replacements` into the Ingress |
| Data-tier secrets input | `deploy/k8s/data.env` (gitignored) / `deploy/k8s/data.env.example` (committed) |

## Review Focus

1. **PEM with literal `\n`** — the owner's `.env` and `.env.test` hold the identity signing key on one line; identity must receive real newlines both through Compose `env_file` (double-quoted value) and through `seal-secrets.sh`. Pinned by Task 2 (e2e signs in, so identity issued tokens) and Task 7 `test_pem_newlines_expanded`.
2. **Incomplete `.env`** — a missing file, a missing key or a blank secret must stop `seal-secrets.sh` with the key named, never seal an empty value (pods would crash-loop with a validation error). Pinned by Task 7 `test_blank_secret_refused`, `test_missing_env_file_refused`.
3. **Placeholder secrets reaching the cluster** — a deploy while any SealedSecret still carries the placeholder marker must fail before `kubectl apply`. Pinned by Task 8 `test_placeholder_blocks_deploy`.
4. **Passwords with special characters** — `@ : / %` in an AMQP URI password (percent-encoded per the URI rules) and `;` handling in a Npgsql connection string must yield the right RabbitMQ user/password hash and CNPG role password. Pinned by Task 7 `test_amqp_password_percent_decoded`, `test_conn_string_quoted_password`.
5. **Multi-commit pushes / first deploy** — the set of services rebuilt must be computed from the sha running in the cluster (`deploy-state`), not from the last commit; no recorded sha means build everything. Pinned by Task 8 `test_changes_since_deployed_sha`, `test_no_deployed_sha_builds_all`.

---

### Task 1: Per-service env files and the key check

**Files:**
- Create: `deploy/env/check_env_keys.py`, `deploy/env/test_check_env_keys.py`
- Create: `src/<Service>/.env.example` and `src/<Service>/.env.test` for all 9 services
- Modify: `.gitignore` (add `src/*/.env` and `deploy/k8s/data.env`)

**Interfaces:**
- Produces: `python3 -I deploy/env/check_env_keys.py` (exit 0 = ok; otherwise prints one line per problem, exit 1). Functions: `validated_keys(options_cs: str) -> set[str]`, `env_names(text: str) -> set[str]`, `blank_secret_violations(text: str) -> list[str]`, `main(repo_root: str) -> int`.
- Produces for Task 2: each `.env.test` holds, as literal values, exactly the keys of today's `x-<svc>-env` block in `deploy/loadtest/docker-compose.yml`.
- Produces for Task 7: `.env.example` variable names and formats.

Key rules (from §5.2, plus Rulings):
- Source of keys: every `"<Svc>:..."` string literal in `src/<Service>/Bloom.<Service>/<Service>Options.cs` (`{i}` → `0`; drop `<Svc>:Mode`; drop a key that is a strict prefix of another, e.g. `Launch:PassKeys`), converted `:` → `__`. Gateway: the fixed list `Gateway__Redis Gateway__RabbitMq Gateway__JwksUrl Gateway__AllowedOrigins__0 Gateway__TrustedProxies__0 Gateway__RateLimits`.
- A key counts as present if a line `KEY=` or `# KEY=` exists, or a line names a key starting with `KEY__` (covers `Gateway__RateLimits`). Ruling: keys that are fixed product config (`Order__TaxRateBasisPoints`, `Launch__AdmissionCeiling`, `Inventory__CatalogDeadline`, `Gateway__RateLimits__*`) appear **commented** with "fixed in appsettings.json", so G-1 (every key listed) and §5.2 (fixed config stays in appsettings) both hold.
- `.env.test`: keys the load-test block does not set today appear commented with the value the stack actually uses (e.g. `# Fulfillment__Shippo__BaseUrl=  (load test: appsettings default, blackholed; e2e overlay sets http://fakes:8080/shippo/)`), so the load-test behaviour is unchanged.
- Secret-named keys (regex `(Password|Secret|ApiKey|Pepper|Key|Pem|Certificate|AccessKey)$`, applied to the last `__` segment, excluding `ActiveKeyId`, `Kid`, `StandardToken`, `ExpressToken`) must have an empty value in `.env.example`. Connection strings and AMQP URIs in `.env.example` use the literal placeholder `<password>`.
- `.env.example` content per §5.1–§5.3: groups (Runtime · Data · Peers · Providers · Keys · Public URLs) with a comment per variable (what, format, generation command). Runtime block in every file: `Kestrel__Endpoints__Http__Url=http://+:8080`, `…__Http__Protocols=Http1`, `…__Grpc__Url=http://+:8081`, `…__Grpc__Protocols=Http2`, `OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317`. In-cluster values: `Host=pg-pooler-<svc>;Database=bloom_<svc>;Username=<svc>;Password=<password>;Maximum Pool Size=<budget>` (inventory: `Username=inventory_app`), `amqp://<svc>:<password>@rabbitmq:5672`, `<svc>-redis:6379`, peers `http://<peer>:8081`, `Gateway__TrustedProxies__0=10.42.0.0/16` (k3s pod CIDR), public URLs on `https://<domain>` / `https://api.<domain>`, provider URLs `https://api.stripe.com/`, `https://api.goshippo.com/`, `https://api.resend.com/`, `https://www.googleapis.com/oauth2/v3/certs`, `Catalog__Storage__ServiceUrl=https://s3.<region>.amazonaws.com`. Gateway and launch files note that `overlays/ha` overrides `__Redis` with the Sentinel address (Task 6).
- The notes from §5.3 verbatim in spirit: 32-byte keys via `openssl rand -base64 32`; `Notification__CodeEncryptionKey` must equal `Identity__CodeEncryptionKey`; PEM on one line with literal `\n` in double quotes; PKCS#12 base64 without password; AMQP passwords percent-encoded; avoid `;` and `'` in Postgres passwords or wrap the value in single quotes per Npgsql rules.

- [ ] **Step 1: Write the failing tests** in `deploy/env/test_check_env_keys.py` (stdlib `unittest`):
  - `test_validated_keys_from_options`: on a fixture with `Require("Launch:PassKeys:{i}:Key", …)`, `"Launch:PassKeys"`, `"Launch:Mode"` → `{"Launch__PassKeys__0__Key"}`.
  - `test_commented_key_counts`: `env_names("# Order__TaxRateBasisPoints=825\nA=1")` == `{"Order__TaxRateBasisPoints", "A"}`.
  - `test_prefix_key_covered`: `Gateway__RateLimits` is present when only `# Gateway__RateLimits__auth__Limit=10` exists.
  - `test_secret_must_be_blank`: `blank_secret_violations("Payment__Stripe__ApiKey=sk_live_x\nIdentity__ActiveKeyId=k1")` == `["Payment__Stripe__ApiKey"]`.
  - `test_repo_passes`: `main(<repo root>) == 0`.
- [ ] **Step 2: Run** `python3 -I -m unittest discover -s deploy/env -v` — expect FAIL (module missing).
- [ ] **Step 3: Implement** `check_env_keys.py`; `main` checks, for every service, `.env.example` and `.env.test` contain every key, and `.env.example` has no filled secret.
- [ ] **Step 4: Write the 18 env files** and the `.gitignore` lines.
- [ ] **Step 5: Run** the unittest command — expect PASS. Run `git status --short src` — expect only `.env.example`/`.env.test` files, no `.env`.
- [ ] **Step 6: Commit** `feat(deploy): per-service .env.example and .env.test with key check`.

### Task 2: Test stacks read `.env.test`; per-database migrate credentials

**Files:**
- Modify: `deploy/loadtest/docker-compose.yml` (delete the nine `x-<svc>-env` anchors; each `<svc>-api`/`<svc>-worker` gets `env_file: ../../src/<Service>/.env.test` and `environment: {<<: *dotnet-env, <Svc>__Mode: api|worker}`)
- Modify: `deploy/docker/migrate.sh`
- Modify: `deploy/loadtest/README.md` (one line: per-service values now live in `src/<Service>/.env.test`)

**Interfaces:**
- Consumes: Task 1 `.env.test` files.
- Produces for Task 4: `migrate.sh` reads `PG_HOST`, and per database `PG_USER_<SVC>` / `PG_PASSWORD_<SVC>` (SVC uppercase, e.g. `PG_USER_INVENTORY`), falling back to `PG_USER` / `PG_PASSWORD`.

Notes: Compose `environment` overrides `env_file`, so the e2e overlay's `Fulfillment__Shippo__BaseUrl` still wins. Relative `env_file` paths resolve against `deploy/compose/` (the first `-f` file), hence `../../src/...`. `LT_*` values still used elsewhere (`LT_SUBNET` network, fakes, k6) stay in `loadtest.env`. The PEM stays double-quoted in `.env.test` so Compose expands `\n` (Review Focus 1).

- [ ] **Step 1: Prove the overlay renders the same env** — before editing, save `docker compose -p bloom-e2e --env-file deploy/loadtest/loadtest.env -f deploy/compose/docker-compose.yml -f deploy/loadtest/docker-compose.yml -f deploy/e2e/docker-compose.yml config --format json` to the scratchpad; after Steps 2–3, run it again and compare each app container's `environment` map with a short `python3 -I` diff. Expected: identical maps (key order aside). This is the failing-then-passing check for the compose edit.
- [ ] **Step 2: Edit** `deploy/loadtest/docker-compose.yml` as above.
- [ ] **Step 3: Edit** `migrate.sh`: inside the loop, `upper=$(echo "$svc" | tr a-z A-Z)`, then user/password from `PG_USER_$upper` / `PG_PASSWORD_$upper` via `eval` with `${…:-$PG_USER}` fallback; keep `set -eu` and the echo.
- [ ] **Step 4: Run** the Step 1 comparison — expect no differences.
- [ ] **Step 5: Run** `deploy/e2e/run.sh` (Docker must be up; if not, stop and ask the owner to start Colima) — expect the e2e suite to pass with the same count as on `main`. The script tears the stack down; afterwards remove the images it built (`docker image ls 'bloom-lt-*'`) and verify `docker ps -a --filter name=bloom-e2e` and `docker volume ls --filter name=bloom-e2e` are empty.
- [ ] **Step 6: Commit** `build(loadtest): read per-service .env.test; per-database migrate credentials`.

### Task 3: Manifest check harness, base services, gateway ingress, `single` skeleton

**Files:**
- Create: `deploy/k8s/check.sh`, `deploy/k8s/test_manifests.py`
- Create: `deploy/k8s/base/kustomization.yaml`, `base/namespace.yaml`, `base/services/<svc>/{kustomization.yaml,api.yaml,worker.yaml,service.yaml,serviceaccount.yaml,sealed-secret.yaml}` (9 services), `base/gateway/ingress.yaml`, `base/network-policies/*.yaml`
- Create: `deploy/k8s/overlays/single/{kustomization.yaml,site.env}`, `deploy/k8s/overlays/ha/{kustomization.yaml,site.env}` (ha = base only for now)

**Interfaces:**
- Produces: `deploy/k8s/check.sh` — renders `overlays/single`, `overlays/ha` and `migrate/` (once Task 4 adds it) with pinned `registry.k8s.io/kustomize/kustomize:v5.7.1`, validates with pinned `ghcr.io/yannh/kubeconform:v0.7.0` (`-strict -summary`, schema locations `default` + `https://raw.githubusercontent.com/datreeio/CRDs-catalog/main/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json`, no `-ignore-missing-schemas`), converts the render to JSON lines with pinned `mikefarah/yq:4.47.1`, and runs `python3 -I deploy/k8s/test_manifests.py <profile> <file.jsonl>` per profile. Exit non-zero on any failure. Uses `docker run --rm` only. Builder confirms each tag exists before pinning; if not, pins the nearest release and notes it.
- Produces: `test_manifests.py` — stdlib; helpers `load(path) -> list[dict]`, `by_kind(docs, kind) -> list[dict]`; one function per assertion below, all run by `main(profile, path)`; later tasks append assertions.

Workload spec (base): api Deployment runs image `bloom-<svc>` with `env: <Svc>__Mode=api`, `envFrom: secretRef <svc>-env`, ports 8080/8081, readiness `/readyz`, liveness `/healthz`, `serviceAccountName: <svc>`, `imagePullSecrets: ghcr-pull`, `securityContext: runAsNonRoot` only if the image supports it (the current Dockerfile runs as root — Ruling: leave as root, note in README), requests and limits on every container. Worker: same image, `<Svc>__Mode=worker`, liveness `/healthz` only, no Service. Gateway's Service also fronts 8080 only. Ingress: class `nginx`, host from `site.env` via `replacements`, TLS secret `api-tls`, annotation `cert-manager.io/cluster-issuer: letsencrypt`, `nginx.ingress.kubernetes.io/proxy-read-timeout: "3600"` and `proxy-send-timeout: "3600"` (notification WebSocket, §7.1 item 7). Placeholder SealedSecrets: `spec.encryptedData: {}`, `spec.template.metadata.name: <svc>-env`, placeholder annotation.

NetworkPolicies (ingress only; egress open): `default-deny-ingress` (all pods); gateway ← namespace `ingress-nginx` on 8080; every `<svc>` api 8080 ← gateway pods; gRPC 8081 edges exactly from HLD §7.1: catalog ← order, launch, inventory; inventory ← order, fulfillment; launch ← order; payment ← order; fulfillment ← order; order ← identity. (Redis, RabbitMQ, Postgres and observability policies come with Tasks 4–5.) README (Task 9) notes these stand in for Linkerd allow rules on `single` (§6.7).

- [ ] **Step 1: Write the failing assertions** in `test_manifests.py`:
  - `assert_each_service_has_api_and_worker`: for all 9 `<svc>`, Deployments `<svc>-api` and `<svc>-worker` exist.
  - `assert_env_from_own_secret_only`: every container of a Deployment labelled `name=<svc>` has exactly one `envFrom` entry, `secretRef.name == "<svc>-env"`, and no `env[].valueFrom.secretKeyRef` naming another service's secret.
  - `assert_probes`: api containers have readiness `/readyz` and liveness `/healthz`; worker containers liveness `/healthz` and no readiness.
  - `assert_resources_set`: every container (incl. init) has `resources.requests.{cpu,memory}` and `resources.limits.memory`.
  - `assert_grpc_edges`: the set of (from, to) pairs allowed on port 8081 by NetworkPolicies equals the HLD §7.1 set above, and a `default-deny-ingress` policy exists.
  - `assert_ingress_host`: the Ingress host equals `API_HOST` from that profile's `site.env`.
- [ ] **Step 2: Run** `deploy/k8s/check.sh` — expect FAIL (no manifests).
- [ ] **Step 3: Write** the base, the two overlay skeletons and `check.sh`.
- [ ] **Step 4: Run** `deploy/k8s/check.sh` — expect kubeconform `Invalid: 0, Errors: 0` for both profiles and all assertions passing. Remove the three pulled tool images at the end of the task.
- [ ] **Step 5: Commit** `feat(k8s): base service workloads, gateway ingress, network policies, check harness`.

### Task 4: Data tier and the migrate job

**Files:**
- Create: `deploy/k8s/base/data/kustomization.yaml`, `data/postgres/{cluster.yaml,databases.yaml,poolers.yaml,scheduled-backup.yaml}`, `data/rabbitmq/{statefulset.yaml,services.yaml,configmap.yaml,rbac.yaml,permissions.json}`, `data/redis/<svc>-redis.yaml` (8), `data/secrets/*.yaml` (placeholder SealedSecrets: `pg-role-<role>` ×9, `rabbitmq-definitions`, `rabbitmq-erlang-cookie`, `keda-rabbitmq`, `migrate-credentials`, `cnpg-backup-s3`, `ghcr-pull`, `grafana-admin`), `data/network-policies.yaml`
- Create: `deploy/k8s/migrate/{kustomization.yaml,job.yaml}`
- Modify: `deploy/k8s/base/kustomization.yaml`, `deploy/k8s/check.sh` (render `migrate/` too), `deploy/k8s/test_manifests.py`

**Interfaces:**
- Consumes: Task 2 `migrate.sh` env contract; Task 3 harness.
- Produces for Task 7: the Secret names, types and keys above. `permissions.json` format: `{"<rabbit user>": {"configure": "<regex>", "write": "<regex>", "read": "<regex>"}}` for the 9 service users (user name = `<svc>`), plus `"keda": {"tags": "monitoring", "configure": "^$", "write": "^$", "read": "^$"}`.
- Produces for Task 6: base values the `ha` overlay patches (CNPG `instances`, RabbitMQ `replicas`, Redis StatefulSets).

Rules:
- CNPG (pin the operator version in Task 8; ≥ 1.26 for the `Database` CRD): `bloom-pg`, `instances: 1` in base, `managed.roles` for the 8 owners + `inventory_app` with `passwordSecret: pg-role-<role>`, one `Database` per service owned by `<svc>`, WAL archiving + `ScheduledBackup` daily to the S3 bucket via `cnpg-backup-s3` (use the backup method the pinned version supports without deprecation; RPO ≤ 5 min via `archive_timeout: 5min`, HLD-ADR-014). Bucket name and region: placeholders `bloom-pg-backups` / `us-east-1` with a README note.
- Poolers: `pg-pooler-<svc>`, `type: rw`, `pgbouncer.poolMode: transaction`, `default_pool_size` budget: launch 40, order 40, every other service 15 (sum 170); `max_prepared_statements: "100"`; Postgres `max_connections: "200"`. App `Maximum Pool Size` in `.env.example` equals the budget (Task 1). Ruling: one Pooler per service because CNPG's Pooler parameters are global, so per-service budgets need separate Poolers (HLD-ADR-004).
- RabbitMQ `rabbitmq:4.1.4-management` (same as compose), `replicas: 1` in base, peer discovery `rabbit_peer_discovery_k8s` with its ServiceAccount/Role (endpoints get), `load_definitions = /etc/rabbitmq/definitions/definitions.json` from `rabbitmq-definitions`, cookie from `rabbitmq-erlang-cookie`, PVC on `local-path`. Permission regexes derived from 00-reliability §5–§6 (each user configures/writes its own exchanges and queues; reads what it binds and consumes) — the builder records the derivation in a comment at the top of `permissions.json`'s sibling README section (Task 9).
- Redis: `redis:8.2.3`, one StatefulSet + Service per name, no password; `launch-redis` with `--appendonly yes --appendfsync everysec` (HLD §9.5).
- Data NetworkPolicies: `<svc>-redis` 6379 ← pods `name=<svc>`; `rabbitmq` 5672 ← pods `part-of=bloom`, 15672 ← namespace `keda`, 4369/25672 ← rabbitmq pods; `pg-pooler-<svc>` 5432 ← pods `name=<svc>`; `bloom-pg` 5432 ← all poolers, the migrate job (`app.kubernetes.io/name: migrate`), other `bloom-pg` instances; 8000 ← namespace `cnpg-system`.
- Migrate Job (separate kustomization because a Job's pod template is immutable, so it cannot sit in the base that every deploy re-applies — Ruling, layout left to builder by §10): image `bloom-migrate`, `envFrom: migrate-credentials` with `PG_HOST=bloom-pg-rw` (direct, not the Pooler, §11), `backoffLimit: 0`, `ttlSecondsAfterFinished: 86400`.

- [ ] **Step 1: Write the failing assertions**:
  - `assert_databases_and_roles`: 8 CNPG `Database` objects `bloom_<svc>`, one per domain service, each with `owner == <svc>`; Cluster `managed.roles` names == the 8 owners + `inventory_app`, each `passwordSecret.name == "pg-role-<role>"`.
  - `assert_pooler_budgets`: 8 Poolers, all `poolMode: transaction`, budgets launch=40, order=40, others=15, sum ≤ the Cluster's `max_connections` − 20.
  - `assert_redis_set`: StatefulSets `<svc>-redis` for exactly the 8 Redis-owning services; `launch-redis` args contain `--appendonly yes` and `--appendfsync everysec`.
  - `assert_redis_isolated`: each `<svc>-redis` has a NetworkPolicy whose only pod selector source is `name=<svc>`.
  - `assert_migrate_direct`: `migrate/` render has Job `migrate` whose only `envFrom` is `migrate-credentials` and which references no `pg-pooler-*` name.
- [ ] **Step 2: Run** `deploy/k8s/check.sh` — expect the new assertions to FAIL.
- [ ] **Step 3: Write** the data manifests, migrate kustomization and network policies.
- [ ] **Step 4: Run** `deploy/k8s/check.sh` — expect PASS, kubeconform clean (CNPG CRD schemas resolve from the catalog).
- [ ] **Step 5: Commit** `feat(k8s): CloudNativePG, poolers, RabbitMQ, per-service Redis, migrate job`.

### Task 5: Observability and worker autoscaling

**Files:**
- Create: `deploy/k8s/base/observability/{kustomization.yaml,otel-collector.yaml,prometheus.yaml,tempo.yaml,loki.yaml,grafana.yaml,network-policies.yaml}` (configs ported from `deploy/compose/{otel-collector.yaml,prometheus.yml,tempo.yaml,loki.yaml,grafana/datasources.yaml}` as ConfigMaps)
- Create: `deploy/k8s/base/keda/{kustomization.yaml,trigger-auth.yaml,<svc>-worker.yaml}` (one ScaledObject per worker that consumes queues)
- Modify: `deploy/k8s/base/kustomization.yaml`, `deploy/k8s/test_manifests.py`

**Interfaces:**
- Produces for Task 6: Prometheus/Loki/Tempo retention set from base values the overlays patch (`--storage.tsdb.retention.time`, Loki `limits_config.retention_period`, Tempo `compactor.compaction.block_retention`). Base = `ha` values: 15d / 7d / 72h; `single` patches to 3d / 72h / 24h.
- Produces: `TriggerAuthentication keda-rabbitmq` reading key `host` from Secret `keda-rabbitmq`.

Rules: same images and versions as `deploy/compose/docker-compose.yml`; the collector keeps `add_metric_suffixes: false` (R10 comment). Grafana admin from `grafana-admin`; no Service exposed outside the cluster (port-forward, §6.3). ScaledObjects: `minReplicaCount: 1` (workers run the outbox relay, so never 0), `maxReplicaCount: 4` (`ha` value), trigger `rabbitmq` `protocol: http`, `mode: QueueLength`, `value: "100"`, one trigger per consumer queue of that worker (`<svc>.<handler>`, from 00-reliability §5 naming and each LLD §5 consumer list). Observability NetworkPolicies: collector 4317/4318 ← pods `part-of=bloom`; Prometheus/Loki/Tempo ← collector and Grafana.

- [ ] **Step 1: Write the failing assertions**:
  - `assert_observability_present`: Deployments/StatefulSets for otel-collector, prometheus, tempo, loki, grafana; collector config contains `add_metric_suffixes: false`.
  - `assert_scaledobjects`: every ScaledObject targets a `<svc>-worker` Deployment, `minReplicaCount >= 1`, every trigger `type: rabbitmq` uses `authenticationRef.name == "keda-rabbitmq"` (profile `ha`; profile `single` asserted in Task 6).
- [ ] **Step 2: Run** `deploy/k8s/check.sh` — expect FAIL.
- [ ] **Step 3: Write** the manifests.
- [ ] **Step 4: Run** `deploy/k8s/check.sh` — expect PASS.
- [ ] **Step 5: Commit** `feat(k8s): in-cluster observability stack and KEDA worker scaling`.

### Task 6: The `single` and `ha` overlays

**Files:**
- Modify: `deploy/k8s/overlays/single/kustomization.yaml` (+ patch files in that folder)
- Modify: `deploy/k8s/overlays/ha/kustomization.yaml` (+ `redis-sentinel.yaml`, `hpa.yaml`, `linkerd/*.yaml`, patch files)
- Modify: `deploy/k8s/test_manifests.py`

**Interfaces:**
- Consumes: names from Tasks 3–5.
- Produces for Task 9: the per-pod resource budget numbers (the builder records them while setting requests/limits).

`single` (§6.7): every replica 1; ScaledObjects removed (`$patch: delete`); no HPA; no Linkerd; CNPG `instances: 1`; RabbitMQ 1; short retention (Task 5 values); small requests/limits. Sum of memory requests ≤ 12 GiB and sum of memory limits ≤ 14 GiB (16 GB node, ~2 GB headroom incl. k3s).

`ha` (HLD §9.5): CNPG `instances: 2`; RabbitMQ `replicas: 3` with pod anti-affinity on hostname; `gateway-redis` and `launch-redis` each 2 Redis pods (primary + replica) plus a 3-pod Sentinel StatefulSet `<svc>-redis-sentinel` (quorum 2, master name `<svc>-redis`), and the `gateway-api`/`gateway-worker`/`launch-api`/`launch-worker` Deployments get an explicit `env` entry `Gateway__Redis` / `Launch__Redis` = `<svc>-redis-sentinel:26379,serviceName=<svc>-redis` (explicit `env` wins over `envFrom`; StackExchange.Redis resolves the primary through Sentinel when `serviceName` is set — no code change; README notes this). HPA `gateway-api` and `launch-api` (CPU 70%, min 2, max 6); namespace annotation `linkerd.io/inject: enabled`; Linkerd `Server` + `AuthorizationPolicy` + `MeshTLSAuthentication` mirroring every NetworkPolicy allow rule (ServiceAccount identities `<svc>.bloom.serviceaccount.identity.linkerd.cluster.local`); pod anti-affinity on gateway/launch API replicas. Sum of memory requests ≤ 3 × (8 GiB × 0.85 − 1 GiB) ≈ 17 GiB; if it doesn't fit, raise instance size in README (Task 9), never cut topology.

- [ ] **Step 1: Write the failing assertions** (profile-dependent):
  - `assert_single_trims` (single): no HPA, no ScaledObject, no `linkerd.io/inject` annotation, all Deployments/StatefulSets `replicas` 1, CNPG `instances == 1`.
  - `assert_ha_topology` (ha): CNPG `instances == 2`; `rabbitmq` replicas 3; `gateway-redis` and `launch-redis` replicas 2 and Sentinel StatefulSets with 3 replicas; HPAs exist for exactly `gateway-api` and `launch-api`; namespace annotated for Linkerd; one Linkerd `Server` per NetworkPolicy target.
  - `assert_sentinel_env` (ha): those four Deployments carry the Sentinel `env` value; nothing else overrides `__Redis`.
  - `assert_memory_budget`: sum of container memory requests ≤ 12 GiB (single) / 17 GiB (ha); limits ≤ 14 GiB (single).
- [ ] **Step 2: Run** `deploy/k8s/check.sh` — expect FAIL.
- [ ] **Step 3: Write** both overlays.
- [ ] **Step 4: Run** `deploy/k8s/check.sh` — expect PASS on both profiles, kubeconform clean (Linkerd policy CRDs from the catalog).
- [ ] **Step 5: Commit** `feat(k8s): single-node and HA overlays`.

### Task 7: Sealing secrets

**Files:**
- Create: `deploy/k8s/seal-secrets.sh` (thin wrapper: checks `python3`, runs `python3 -I deploy/k8s/seal_secrets.py "$@"`), `deploy/k8s/seal_secrets.py`, `deploy/k8s/test_seal_secrets.py`
- Create: `deploy/k8s/data.env.example`

**Interfaces:**
- Consumes: Task 1 `.env` format; Task 4 Secret names/keys and `base/data/rabbitmq/permissions.json`.
- Produces: `seal-secrets.sh [--cert PATH] [--plain-out DIR]`. Default: reads `src/<Service>/.env` ×9 and `deploy/k8s/data.env`, builds Secret manifests, pipes each as JSON to `kubeseal --format yaml --cert PATH --scope strict --namespace bloom`, and overwrites the placeholder files (`base/services/<svc>/sealed-secret.yaml`, `base/data/secrets/<name>.yaml`). `--plain-out DIR` writes the unsealed Secret JSON there instead and does not call `kubeseal` (used by tests; README warns DIR holds plaintext).
- Functions: `parse_env(text: str) -> dict[str, str]`, `conn_credentials(conn: str) -> tuple[str, str]`, `amqp_credentials(uri: str) -> tuple[str, str]`, `rabbit_password_hash(password: str, salt: bytes) -> str`, `build_secrets(repo_root: Path) -> list[dict]`, `main(argv: list[str]) -> int`.

`data.env.example` keys (all blank): `INVENTORY_OWNER_PASSWORD`, `RABBITMQ_ADMIN_PASSWORD`, `RABBITMQ_ERLANG_COOKIE`, `KEDA_RABBITMQ_PASSWORD`, `CNPG_BACKUP_ACCESS_KEY_ID`, `CNPG_BACKUP_SECRET_ACCESS_KEY`, `GHCR_USERNAME`, `GHCR_PULL_TOKEN`, `GRAFANA_ADMIN_PASSWORD` — each with a comment and generation command.

Derivations (one source of truth, so app and data tier can't disagree): `pg-role-<svc>` from `Username`/`Password` in `<Svc>__Database` (inventory: `pg-role-inventory_app` from it, `pg-role-inventory` from `INVENTORY_OWNER_PASSWORD`); `migrate-credentials` = `PG_HOST=bloom-pg-rw` + `PG_USER_<SVC>`/`PG_PASSWORD_<SVC>` per owner role; `rabbitmq-definitions` = users from each `<Svc>__RabbitMq` URI (password stored as `password_hash`, `hashing_algorithm: rabbit_password_hashing_sha256`), the `admin` user (tag `administrator`), the `keda` user, vhost `/`, permissions from `permissions.json`; `keda-rabbitmq.host` = `http://keda:<pw>@rabbitmq:15672/`; `ghcr-pull` dockerconfigjson for `ghcr.io`.

Parsing rules: skip blanks and `#` lines; strip one pair of matching `'` or `"`; in values of keys ending `PrivateKeyPem`, replace literal `\n` with a newline; `amqp_credentials` percent-decodes user and password; `conn_credentials` follows Npgsql's `key=value;` rules including a single-quoted value containing `;`. Refuse (exit 1, naming file and key) when a `.env` file is missing, a key that `.env.example` lists without the comment marker is absent, or a secret-named key (Task 1 regex) is blank.

- [ ] **Step 1: Write the failing tests** in `test_seal_secrets.py` (stdlib `unittest`, temp dirs; never real keys):
  - `test_pem_newlines_expanded`: `parse_env('K__PrivateKeyPem="-----BEGIN PRIVATE KEY-----\\nAAA\\n-----END PRIVATE KEY-----"')["K__PrivateKeyPem"]` contains two `"\n"` characters and no backslash.
  - `test_amqp_password_percent_decoded`: `amqp_credentials("amqp://order:p%40ss%3Aw%2Fd@rabbitmq:5672") == ("order", "p@ss:w/d")`.
  - `test_conn_string_quoted_password`: `conn_credentials("Host=h;Username=u;Password='a;b';Database=d") == ("u", "a;b")`.
  - `test_rabbit_hash_verifies`: decoding `rabbit_password_hash("pw", b"\x01\x02\x03\x04")` from base64 gives `b"\x01\x02\x03\x04" + sha256(b"\x01\x02\x03\x04" + b"pw").digest()`.
  - `test_blank_secret_refused`: a fixture repo whose `src/Payment/.env` has `Payment__Stripe__ApiKey=` → `main(["--plain-out", d])` returns 1 and stderr names `Payment__Stripe__ApiKey`.
  - `test_missing_env_file_refused`: fixture without `src/Order/.env` → returns 1 naming the file.
  - `test_each_service_secret_isolated`: on a complete fixture, `--plain-out` produces `<svc>-env` whose keys are exactly that service's `.env` keys, and only `identity-env` contains a `PrivateKeyPem` key.
  - `test_role_passwords_match_connection_strings`: `pg-role-order` password == the `Password` in `Order__Database`; `migrate-credentials` has `PG_USER_ORDER`/`PG_PASSWORD_ORDER` equal to them and `PG_USER_INVENTORY == "inventory"`.
- [ ] **Step 2: Run** `python3 -I -m unittest discover -s deploy/k8s -p 'test_seal*.py' -v` — expect FAIL.
- [ ] **Step 3: Implement** `seal_secrets.py`, the wrapper and `data.env.example`.
- [ ] **Step 4: Run** the unittest command — expect PASS. Then `deploy/k8s/check.sh` — still PASS (placeholders untouched).
- [ ] **Step 5: Commit** `feat(k8s): seal-secrets script deriving per-service and data-tier secrets`.

### Task 8: Cluster bootstrap and CI/CD

**Files:**
- Create: `deploy/k8s/bootstrap/{kustomization.yaml,namespace.yaml,ci-rbac.yaml,cluster-issuer.yaml}`, `deploy/k8s/bootstrap/addons/*.yaml` (k3s `helm.cattle.io/v1 HelmChart` objects in `kube-system`, pinned chart versions: ingress-nginx with `controller.service.externalTrafficPolicy: Local`, cert-manager with CRDs, sealed-secrets, cloudnative-pg, keda)
- Create: `deploy/k8s/changed_services.py`, `deploy/k8s/test_changed_services.py`
- Create: `.github/workflows/deploy.yml`
- Modify: `.github/workflows/ci.yml` (new job `deploy-checks`)
- Modify: `deploy/k8s/check.sh` (also render `bootstrap/`, kubeconform with `-ignore-missing-schemas` for `bootstrap/` only, since `HelmChart` has no catalog schema; run `rhysd/actionlint:1.7.7` on `.github/workflows/`)

**Interfaces:**
- Consumes: names from Tasks 3–7; `deploy/docker/Dockerfile` targets `app` (args `PROJECT`, `ASSEMBLY`) and `migrate`.
- Produces: `changed_services.py` — `services_to_build(changed: list[str], deployed_sha: str | None) -> tuple[set[str], bool]` (services, migrations_changed) and CLI `changed_services.py <deployed_sha|""> <head_sha>` printing `services=<space list>` and `migrate=true|false` lines for `$GITHUB_OUTPUT`; `placeholder_files(root: Path) -> list[Path]`; CLI flag `--check-placeholders` exits 1 listing files still marked.

Path rules: `src/<Service>/**` → that service; `src/Shared/**`, `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `deploy/docker/**` → all 9; any path containing `/Migrations/` → migrate; empty `deployed_sha` → all 9 and migrate. Everything else (docs, deploy/k8s) → no image build, but manifests are still applied.

`deploy.yml`: `on: workflow_run: {workflows: [ci], types: [completed]}`; job `if: github.event.workflow_run.conclusion == 'success' && github.event.workflow_run.head_branch == 'main' && github.event.workflow_run.event == 'push'`; `concurrency: deploy` (no cancel); permissions `contents: read, packages: write`. Steps: checkout `head_sha` with full history; write `KUBECONFIG` from secret `KUBECONFIG_B64`; read `deployed_sha` from ConfigMap `deploy-state` (empty if absent); run `changed_services.py --check-placeholders` then the change detection; log in to GHCR with `GITHUB_TOKEN`; build+push `ghcr.io/${owner,,}/bloom-<svc>:<head_sha>` per changed service (one at a time, Docker Buildx, target `app`); if migrate: build+push `bloom-migrate`, `kubectl -n bloom delete job migrate --ignore-not-found`, set its image in `deploy/k8s/migrate`, apply, `kubectl wait --for=condition=complete job/migrate --timeout=10m` (on failure print job logs and stop); install pinned kustomize v5.7.1; for every service, tag = head_sha if built else the tag currently running (read from the Deployment), `kustomize edit set image bloom-<svc>=ghcr.io/<owner>/bloom-<svc>:<tag>` in `overlays/${BLOOM_PROFILE:-single}` (repo variable `BLOOM_PROFILE`); `kubectl apply -k`; `kubectl rollout status` for every Deployment (timeout 10m); finally `kubectl create configmap deploy-state --from-literal=sha=<head_sha> --dry-run=client -o yaml | kubectl apply -f -`.

`ci-rbac.yaml`: ServiceAccount `ci-deployer` in `bloom`, Role with all verbs on the namespaced kinds the overlays and `migrate/` render (core, apps, batch, networking.k8s.io, autoscaling, bitnami.com, postgresql.cnpg.io, keda.sh, policy.linkerd.io, policy, rbac for the RabbitMQ Role) plus `pods/log` get, RoleBinding, and a `kubernetes.io/service-account-token` Secret for the kubeconfig (§6.6). `cluster-issuer.yaml`: `ClusterIssuer letsencrypt`, ACME HTTP-01 via ingress class `nginx`, email placeholder `ops@example.com`.

`ci.yml` job `deploy-checks` (ubuntu-latest, needs nothing from `build`): `python3 -I deploy/env/check_env_keys.py`; `python3 -I -m unittest discover -s deploy -p 'test_*.py'` (covers env, seal, changed-services, manifests helpers); `deploy/k8s/check.sh`. Tasks 10–11 append their checks to this job.

- [ ] **Step 1: Write the failing tests** in `test_changed_services.py`:
  - `test_changes_since_deployed_sha`: changed `["src/Order/Bloom.Order/X.cs", "src/Catalog/Bloom.Catalog/Y.cs"]`, deployed `"abc"` → `({"order", "catalog"}, False)`.
  - `test_shared_rebuilds_all`: `["src/Shared/Bloom.Shared/Z.cs"]` → all 9, False.
  - `test_migration_flag`: `["src/Order/Bloom.Order/Migrations/2026_X.cs"]` → `({"order"}, True)`.
  - `test_no_deployed_sha_builds_all`: deployed `None` → all 9, True.
  - `test_docs_only_builds_nothing`: `["doc/README.md", "deploy/k8s/base/namespace.yaml"]` → `(set(), False)`.
  - `test_placeholder_blocks_deploy`: a temp tree with one file carrying `bloom.dev/placeholder: "true"` → `placeholder_files` returns it and `--check-placeholders` exits 1.
- [ ] **Step 2: Run** `python3 -I -m unittest discover -s deploy/k8s -p 'test_changed*.py' -v` — expect FAIL.
- [ ] **Step 3: Implement** `changed_services.py`, bootstrap manifests, `deploy.yml`, the `ci.yml` job and the `check.sh` additions.
- [ ] **Step 4: Run** the unittest command and `deploy/k8s/check.sh` — expect PASS, actionlint reports no errors. Remove pulled tool images.
- [ ] **Step 5: Commit** `ci: deploy to k3s after ci succeeds on main; deploy checks job; cluster bootstrap`.

### Task 9: Setup guide

**Files:**
- Create: `deploy/k8s/README.md`

**Interfaces:**
- Consumes: everything above (names, versions, budgets, scripts).

Content (the owner's runbook, §6.1–§6.8; not executed here): prerequisites (AWS account, domain, `kubectl`, `kubeseal`, `openssl`, Docker); EC2 for `single` (1× t3.xlarge, gp3, Elastic IP, security group 80/443 public, 6443 public, 22 owner IP) and `ha` (3× t3.large + NLB TCP 80/443 with client IP preservation targeting the nodes, §6.8); k3s install pinned with `--disable traefik`; applying `bootstrap/` and the add-ons in order (§6.2) and installing Linkerd (pinned CLI, `ha` only, `linkerd install --crds | kubectl apply -f -` then `linkerd install | …`); fetching the Sealed Secrets cert and backing up the controller key (§6.5); S3: images bucket with CORS (`PUT` from `https://<domain>`, `GET` from `*`), public-read objects, backups bucket, one IAM user each with bucket-scoped policies (§6.4); DNS (`api.<domain>` → Elastic IP or NLB; Resend SPF/DKIM records, §5.3); filling `src/<Service>/.env` from `.env.example` and `deploy/k8s/data.env`; `seal-secrets.sh`; editing `overlays/<profile>/site.env`, `cluster-issuer.yaml` email; GitHub setup (`KUBECONFIG_B64` from the `ci-deployer` token, `BLOOM_PROFILE` variable, GHCR private + `ghcr-pull`, public packages as the alternative); provider webhooks (Stripe `https://api.<domain>/webhooks/stripe`, Shippo `https://api.<domain>/webhooks/shippo/<secret>`); first deploy; switching `single` → `ha`; port-forward for Grafana/RabbitMQ UI; restore rehearsal steps for CNPG (HLD §9.5 Backup). Plus: the per-pod resource budget table for both profiles; the `single` trims list (§6.7); known limits — containers run as root (current Dockerfile), kubelet probes and k3s's NetworkPolicy controller (verify on first deploy), Sentinel address via `serviceName` (verify failover once on `ha`).

- [ ] **Step 1: Write** `deploy/k8s/README.md`.
- [ ] **Step 2: Check** every script, file and Secret name in the README exists: `grep -oE 'deploy/[A-Za-z0-9_./-]+' deploy/k8s/README.md | sort -u | xargs -n1 test -e` — expect no failures; and the budget table's totals equal the sums `test_manifests.py` computes (print them from `check.sh` and compare by eye).
- [ ] **Step 3: Commit** `docs(deploy): k3s on EC2 setup guide`.

### Task 10: Generated `openapi.yaml`

**Files:**
- Create: `deploy/openapi/generate.sh`, `deploy/openapi/overlay.yaml`, `openapi.yaml` (generated)
- Modify: `.github/workflows/ci.yml` (`deploy-checks`: run `deploy/openapi/generate.sh` then `git diff --exit-code openapi.yaml`, then validate)

**Interfaces:**
- Produces: `deploy/openapi/generate.sh` (no args; writes `openapi.yaml` at repo root; deterministic) and `deploy/openapi/generate.sh --validate` (validates the existing file).

Generation (§7.2): inputs = the public protos (have `google.api.http`, not `*_internal.proto`, not `*_cache.proto`): `src/Catalog/Bloom.Catalog/Protos/{public,customer,admin,common}.proto`, `src/Identity/Bloom.Identity/Protos/{auth,account,staff,admin}.proto`, `src/Inventory/Bloom.Inventory/Protos/warehouse.proto`, `src/Launch/Bloom.Launch/Protos/launch.proto`, `src/Order/Bloom.Order/Protos/order.proto`, `src/Payment/Bloom.Payment/Protos/payment.proto`, `src/Fulfillment/Bloom.Fulfillment/Protos/fulfillment.proto`, `src/Notification/Bloom.Notification/Protos/notification.proto`, `src/Shared/Bloom.Shared/DeadLetters/Protos/dead_letter_admin.proto`. One pinned container (`golang:1.24-bookworm` by digest or tag) that installs pinned `protoc` (v29.x release zip), `github.com/google/gnostic/cmd/protoc-gen-openapi@v0.7.0`, `github.com/mikefarah/yq/v4@v4.47.1`, and fetches `google/api/{annotations,http,field_behavior}.proto` from googleapis at a pinned commit; runs one `protoc` call with `--openapi_out=naming=json,fq_schema_naming=true:...` over all inputs (one combined document), then merges `overlay.yaml` with yq. Overlay adds only gateway facts (§7.2): `servers: [{url: https://api.example.com}]`, `components.securitySchemes.bearer` (HTTP bearer, JWT), the gateway error response (`google.rpc.Status`) referenced as `default` responses, and `POST /auth/refresh` (cookie-based, served by identity outside the protos, HLD §9.1). Validation: pinned `python:3.12-slim` with `openapi-spec-validator==0.7.1`. Builder resolves duplicate schema names across packages through `fq_schema_naming`; if a proto import path doesn't resolve, add `-I` roots, never edit protos.

- [ ] **Step 1: Run** `deploy/openapi/generate.sh --validate` — expect FAIL (no `openapi.yaml`).
- [ ] **Step 2: Write** `generate.sh` and `overlay.yaml`; run `deploy/openapi/generate.sh`.
- [ ] **Step 3: Run** `deploy/openapi/generate.sh --validate` — expect "OK"; run `generate.sh` again and `git diff --exit-code openapi.yaml` — expect no diff (deterministic). Check the path count: `grep -c '^    /' openapi.yaml` ≥ the number of distinct HTTP paths in the inputs.
- [ ] **Step 4: Add** the CI steps. Remove pulled images.
- [ ] **Step 5: Commit** `feat(api): generated OpenAPI 3 description of the public HTTP API`.

### Task 11: `api-contract.md` and its coverage check

**Files:**
- Create: `api-contract.md`, `deploy/openapi/check_contract.py`, `deploy/openapi/test_check_contract.py`
- Modify: `.github/workflows/ci.yml` (`deploy-checks`: `python3 -I deploy/openapi/check_contract.py`)

**Interfaces:**
- Consumes: the Task 10 input proto list (same list, defined once as a constant `PUBLIC_PROTOS` in `check_contract.py`; `generate.sh` keeps its own copy — Ruling: two short lists, checked equal by `test_lists_match`).
- Produces: `check_contract.py` — `proto_endpoints(text: str) -> list[tuple[str, str]]` (HTTP verb uppercased, path) from `option (google.api.http) = { <verb>: "<path>" … }` including `additional_bindings`; `contract_endpoints(md: str) -> list[tuple[str, str]]` from endpoint headings written exactly as ``#### `VERB /path` ``; `main(repo_root) -> int`.

Rules: every proto endpoint appears exactly once as a heading; every heading is a proto endpoint or one of the non-proto client endpoints `POST /auth/refresh` and `GET /api/notifications/hub` (WebSocket) — nothing else (anti-goal: no behaviour the protos/LLDs don't have). Document structure and sources per §7.1 items 1–9: base URL and casing; auth (06-identity, HLD §9.1); errors (00-reliability §8, 07-api-gateway §5.3, each LLD §5 error reasons); paging (HLD §7.4, HLD-ADR-024); rate limits from `src/Gateway/Bloom.Gateway/appsettings.json` `Gateway:RateLimits` and 07-api-gateway; idempotency keys per LLD; notifications hub ticket (09-notification §5.1); launch waiting room (HLD §8.1) and checkout → Stripe → return (HLD §8.2); endpoint reference grouped Catalog, Reviews, Auth, Me, Cart, Checkout, Orders, Launches, Returns/Warranty, Notifications, then Admin areas (incl. DLQ), each with method, path, auth/roles (gateway route policy), request and response fields (lowerCamelCase), error reasons. Field lists come from the protos; behaviour text only from the LLDs. Webhooks are listed in an "Out of scope for the frontend" note, not as endpoint headings.

- [ ] **Step 1: Write the failing tests** in `test_check_contract.py`:
  - `test_proto_endpoints_parsed`: on `rpc A(R) returns (S) { option (google.api.http) = { post: "/api/x" body: "*" additional_bindings { get: "/api/y/{id}" } }; }` → `[("POST", "/api/x"), ("GET", "/api/y/{id}")]`.
  - `test_duplicate_heading_fails`, `test_missing_endpoint_fails`, `test_unknown_heading_fails` on small fixtures.
  - `test_lists_match`: `PUBLIC_PROTOS` equals the list parsed from `deploy/openapi/generate.sh`.
  - `test_repo_contract_complete`: `main(<repo root>) == 0`.
- [ ] **Step 2: Run** `python3 -I -m unittest discover -s deploy/openapi -v` — expect FAIL.
- [ ] **Step 3: Implement** `check_contract.py`; write `api-contract.md`.
- [ ] **Step 4: Run** the unittest command — expect PASS; `python3 -I deploy/openapi/check_contract.py` prints the endpoint count (expect 123 proto endpoints — 122 `google.api.http` options plus 1 `additional_bindings` in `public.proto` — + 2 extra) and exits 0.
- [ ] **Step 5: Add** the CI step and commit `docs(api): frontend API contract with coverage check`.

---

## After the last task

- **Final review step 0** (architectural task): one `sp-implementer` applies exactly the doc edits approved in spec §8 — new `doc/high-level-design/adr/HLD-ADR-026-k3s-on-ec2-deployment-profiles.md` (`Proposed`, amends HLD-ADR-014, records §6.7 trims, S3, GHCR, Elastic IP / NLB entry), the ADR index row, HLD §9.5 `Environments` and `Object storage` rows, HLD §10 row 026 — following the hld-writer/adr-writer skills, `check_docs.py` 0 errors, commit `docs(architecture): …`. No LLD changes.
- **Verification (Finish):** `dotnet build -c Release` + `dotnet test -c Release` unchanged; `python3 -I -m unittest discover -s deploy -p 'test_*.py'`; `python3 -I deploy/env/check_env_keys.py`; `deploy/k8s/check.sh`; `deploy/openapi/generate.sh && git diff --exit-code openapi.yaml && deploy/openapi/generate.sh --validate`; `python3 -I deploy/openapi/check_contract.py`; `deploy/e2e/run.sh` once more. Then remove every Docker image/container/volume/network created during the work.
- **Not verified here (state in the PR):** a real EC2/k3s deploy and the `deploy.yml` run against a cluster (needs the owner's AWS account, domain and keys).
