# Per-service env files, k3s-on-EC2 deployment, and frontend API contract — design

| | |
|---|---|
| **Status** | Draft — pending owner review |
| **Date** | 2026-12-05 |
| **Branch** | `feat/cloud-deploy` (base `main`) |
| **Class** | Architectural (the deployment part changes HLD §9.5 / HLD-ADR-014); the env files and the API contract are bounded parts of the same branch |

## 1. Intent and why

The owner wants Bloom running in the cloud and a frontend built against it:

1. **Per-service env files** holding every environment-specific setting each service reads. The owner fills in real keys; production points at the real providers, tests point at the existing fakes ("real ports on production, mock ports for tests").
2. **A cloud deployment** on **AWS EC2 + Kubernetes**, chosen for low cost: **k3s on EC2**, starting on **one node** with a ready switch to the **full HA design** on three nodes.
3. **An API contract** (`api-contract.md`) the frontend team builds on, plus a machine-readable **OpenAPI** file for typed client generation.

## 2. Goals, non-goals, anti-goals

**Goals**
- G-1 Every key any `*Options.Validate()` reads (and the gateway's config keys) appears in that service's `.env.example`, with nothing secret committed.
- G-2 One `kubectl apply -k deploy/k8s/overlays/single` (after one-time cluster bootstrap) brings the full system up on one EC2 node; `overlays/ha` brings up the approved HLD §9.5 topology on three nodes from the same base.
- G-3 GitHub Actions builds images for changed services, pushes them to GHCR, and applies their manifests to the cluster (HLD-ADR-014 CI/CD decision, now realised).
- G-4 The frontend can build every customer and staff screen from `api-contract.md` + `openapi.yaml` alone, without reading the protos or LLDs.

**Non-goals**
- Terraform / any IaC for AWS resources (owner chose a hand-run setup guide).
- Hosting the frontend.
- Changing any service behaviour, endpoint, message or config key. No service code changes.
- Managed AWS data services (RDS, ElastiCache, Amazon MQ). Data tier stays in-cluster per HLD §9.5.
- Argo CD / GitOps (rejected in HLD-ADR-014).

**Anti-goals** (failure even if it "works")
- A real secret committed in plaintext anywhere.
- One shared secret visible to every service (violates HLD §9.1 "each service sees only its own"; JWT private key visible only to identity).
- The `ha` overlay drifting from the approved HLD §9.5 topology.
- `api-contract.md` describing behaviour the protos/LLDs don't (AGENTS.md §1).

## 3. Constraints

- AGENTS.md: build only what `doc/` says; nothing under `doc/` changes without owner approval. **Approving this spec approves exactly the doc edits in §8** (written as `Draft` / ADR `Proposed`; the owner accepts the ADR separately).
- CLAUDE.md: no running the app or long-lived processes locally; Docker only for local test stacks with full cleanup; no Docker config edits without approval — **approving this spec approves the compose edits in §5.4**.
- No service code changes: config reaches .NET through standard env-var binding (`Identity__Database` → `Identity:Database`).
- Existing image build: one `deploy/docker/Dockerfile` with `PROJECT`/`ASSEMBLY` build args (target `app`) and a `migrate` target bundling all EF migrations.

## 4. Approaches considered

| Topic | Options | Picked | Why |
|---|---|---|---|
| Env files | one root `.env` · **one per service** | Per service | Matches HLD §9.1 (each service sees only its own) with no splitting step |
| Kubernetes flavour | EKS · **k3s on EC2** · kubeadm | k3s on EC2 | Cheapest; real Kubernetes, so KEDA, cert-manager, Sealed Secrets, CloudNativePG, Linkerd all still run; bundled Traefik ingress not used (see §6.3) |
| HA level | 1 node trimmed · 3 nodes full HA · **1 node now, 3-node ready** | Two overlays | Cheap start without forking the manifests |
| Automation | manual apply · **manifests + CI deploy** · + Terraform | Manifests + CI deploy | Matches HLD-ADR-014; avoids drift (R-09) |
| Secrets delivery | **Sealed Secrets** · GitHub Actions secrets | Sealed Secrets | Already HLD-ADR-014's decision; secrets versioned with manifests |
| Monitoring | **in-cluster both profiles** · ha only · Grafana Cloud | In-cluster both | Same setup everywhere; short retention on `single` |
| API contract | hand-written md · **md + generated OpenAPI** · generated md | md + OpenAPI | Readable guide plus typed client generation |
| Public address | **owner's domain** · sslip.io | Owner's domain | Placeholders until the owner fills them |

## 5. Part A — per-service env files

### 5.1 Files

For each of the 9 services (`Gateway`, `Identity`, `Catalog`, `Inventory`, `Launch`, `Order`, `Payment`, `Fulfillment`, `Notification`), in `src/<Service>/`:

| File | Committed | Content |
|---|---|---|
| `.env.example` | yes | Every variable, grouped and commented (what it is, format, how to generate). Secrets blank. Non-secret production values filled (provider base URLs like `https://api.stripe.com/`, in-cluster addresses). Hostnames as `<domain>` placeholders. |
| `.env` | **no** (`.gitignore`: `src/*/.env`) | Owner's real production values; input to `seal-secrets.sh` (§6.5). |
| `.env.test` | yes | Fake endpoints (`http://fakes:8080/...`, `mailpit`) and the throwaway keys already in `deploy/loadtest/loadtest.env`. Not secret. |

### 5.2 What goes in an env file

Everything that differs between environments: `<Svc>__Database` (connection string incl. `Maximum Pool Size`), `__Redis`, `__RabbitMq` (with credentials), peer gRPC URLs, provider URLs/keys/webhook secrets, signing/encryption keys, public URLs (`StorefrontBaseUrl`, `InviteBaseUrl`, `AllowedOrigins__0`, `Catalog__Storage__PublicBaseUrl`), and the shared runtime block (`Kestrel__Endpoints__*`, `OTEL_*`). Fixed product configuration stays in `appsettings.json` (rate-limit tables, routes, log levels, `TaxRateBasisPoints`). `<Svc>__Mode` is **not** in the env file: it is set per Deployment (api/worker).

Source of the variable list: each `*Options.Validate()`, the gateway's `Gateway:*` keys (`Mode`, `Redis`, `RabbitMq`, `JwksUrl`, `AllowedOrigins`, `TrustedProxies`), and the per-service blocks in `deploy/loadtest/docker-compose.yml`, which already enumerate every `Validate()` key. Inventory uses its own runtime role (`inventory_app`), not the owner role.

**Credentials are per service** (anti-goal: no shared secret):
- Postgres: one owner role per database (`bloom_<svc>` owner = `<svc>`), HLD §9.5 "8 databases with separate credentials"; inventory additionally `inventory_app` (runtime) as today.
- RabbitMQ: one user per service, permissions limited to that service's own exchanges and queues (00-reliability §9: "per-service credentials allowed only on that service's exchanges and queues"); regexes derived from the topology in 00-reliability §6. Users and permissions come from a RabbitMQ definitions file whose passwords are in a sealed secret in `data/`.
- Redis: no password (config is `host:port` today); access is limited by NetworkPolicy (only that service's pods reach its Redis).

### 5.3 Formats the owner must follow (documented in each `.env.example`)

- 32-byte keys (`CodePepper`, `CodeEncryptionKey`, `TotpKey`): `openssl rand -base64 32`. `Notification__CodeEncryptionKey` must equal `Identity__CodeEncryptionKey`.
- `Launch__PassKeys__0__Key`: base64, ≥ 32 bytes.
- `Identity__SigningKeys__0__PrivateKeyPem`: P-256 PKCS#8 PEM written on **one line with literal `\n`**; `seal-secrets.sh` turns `\n` into real newlines before sealing (kubectl's env-file reader is single-line).
- `Identity__DataProtection__Certificate`: base64 PKCS#12, private key, no password.
- Generation commands for each listed next to the variable.
- Email (notification): `Email__Provider=resend`, `Resend__BaseUrl=https://api.resend.com/`, `Email__From` placeholder on `<domain>`; the guide covers Resend's SPF/DKIM DNS records. `.env.test` uses `smtp` → mailpit.

### 5.4 Wiring `.env.test` into the test stacks

The load-test overlay's inline `x-<svc>-env` blocks are replaced by `env_file: ../../src/<Service>/.env.test` on each api/worker container, so fake values live in one place. Values that are interpolated from `loadtest.env` today become literal values in `.env.test` (they are throwaway and already committed). The e2e overlay's overrides stay as they are. Verification: e2e suite (`deploy/e2e/run.sh`) passes unchanged.

## 6. Part B — k3s on EC2

### 6.1 Layout

```
deploy/k8s/
  README.md                 one-time setup guide (EC2, k3s, controllers, DNS, sealing key backup, first deploy)
  base/
    kustomization.yaml
    namespace.yaml          bloom
    services/<svc>/         api Deployment + Service (8080 http, 8081 grpc), worker Deployment, sealed-secret.yaml
    gateway/                + Ingress (TLS via cert-manager)
    data/                   CloudNativePG Cluster + Pooler + 8 databases/roles, RabbitMQ, 8 Redis
    migrate-job.yaml        runs the `migrate` image target before app rollout (connects to the CNPG `-rw` Service directly, not the transaction-mode Pooler)
    observability/          otel-collector, Prometheus, Tempo, Loki, Grafana
    keda/                   ScaledObjects for workers (queue length)
  overlays/
    single/                 1 replica everywhere, RabbitMQ 1 node, CNPG 1 instance, Redis no failover, no Linkerd, short retention, small limits
    ha/                     HLD §9.5 as approved: RabbitMQ 3-node quorum, CNPG primary+replica, Redis replica+failover for gateway & launch, launch AOF, Linkerd + allow rules, HPA on gateway & launch API
  seal-secrets.sh           src/<Service>/.env → base/services/<svc>/sealed-secret.yaml (kubeseal)
```

Manifests are plain YAML + Kustomize (built into kubectl). Kubernetes Service names equal the hostnames `appsettings.json` already uses (`catalog`, `identity`, `gateway-redis`, `rabbitmq`, …) so existing defaults resolve.

### 6.2 Cluster add-ons (installed once by the guide, pinned versions)

Cluster-scoped things are **not** in `base/`: `deploy/k8s/bootstrap/` holds the namespace, CI ServiceAccount + Role/RoleBinding, and the add-on install steps, applied once by the owner per the guide. First-deploy order: k3s → add-ons (CRDs) → `bootstrap/` → seal secrets → `kubectl apply -k overlays/<profile>`.

cert-manager (Let's Encrypt HTTP-01), ingress-nginx (k3s installed with `--disable traefik` to match HLD §9.5), Sealed Secrets controller, CloudNativePG operator, KEDA, Linkerd (`ha` only). RabbitMQ and Redis as plain StatefulSets (no extra operators).

### 6.3 Networking and TLS

- One Ingress for `api.<domain>` → gateway Service; cert-manager certificate. The frontend at `<domain>` is the allowed origin (`Gateway__AllowedOrigins__0`, `Notification__AllowedOrigins__0`), and `StorefrontBaseUrl`.
- Client IP must survive to the gateway (per-IP limits, e.g. `auth` 10/min): ingress-nginx Service uses `externalTrafficPolicy: Local` on k3s ServiceLB (no SNAT), ingress-nginx sets `X-Forwarded-For`, and gateway `TrustedProxies` = the pod CIDR. On `single`, DNS `api.<domain>` → the node's Elastic IP. On `ha`: see §6.8.
- Webhooks: Stripe → `https://api.<domain>/webhooks/stripe`; Shippo → `https://api.<domain>/webhooks/shippo/<secret>`.
- EC2 security group: 80/443 public; 6443 public for CI (client-cert auth, namespace-scoped kubeconfig); 22 restricted to owner's IP. Grafana/RabbitMQ UI not exposed (port-forward).

### 6.4 Storage and AWS

- Product images: S3 bucket with a CORS rule allowing `PUT` from `https://<domain>` (staff upload straight to presigned URLs, 08-catalog §6) and `GET` from anywhere (catalog `Storage__ServiceUrl=https://s3.<region>.amazonaws.com`, `PublicBaseUrl` = bucket URL, public read on objects), replacing MinIO in the cloud as HLD §9.5 allows.
- Postgres backups: CNPG WAL archiving + daily base backup to a second S3 bucket (RPO ≤ 5 min, RTO ≤ 1 h per HLD-ADR-014).
- Credentials: one IAM user per use (catalog images, CNPG backups) with bucket-scoped policies, keys delivered through the sealed secrets. (Instance-profile auth would need code changes in catalog; out of scope.)
- Instance: `single` = 1× t3.xlarge (4 vCPU / 16 GB, x86 so images stay single-arch), gp3 EBS; `ha` = 3× t3.large. k3s local-path storage on `single`; same on `ha` (CNPG/RabbitMQ replicate at the app level).

- `migrate.sh` changes from one `PG_USER`/`PG_PASSWORD` to per-database credentials (`PG_USER_<SVC>`/`PG_PASSWORD_<SVC>`, falling back to `PG_USER`/`PG_PASSWORD` so the compose stacks keep working unchanged). This is the only Docker-related file edited besides §5.4, and approving this spec approves the edit. CNPG creates the owner roles and `inventory_app` as managed roles from sealed secrets; the inventory migration still grants `inventory_app` its rights.

### 6.5 Secrets flow

Owner edits `src/<Service>/.env` → runs `deploy/k8s/seal-secrets.sh` (needs `kubeseal` and the cluster's public cert) → commits `sealed-secret.yaml` files → CI applies. Each api and worker Deployment uses `envFrom` its own service's Secret only. Postgres role passwords: one Sealed Secret per CNPG role in `data/`. The guide covers backing up the Sealed Secrets controller key (losing it means re-sealing everything).

### 6.6 CI/CD (`.github/workflows/`)

- Existing `ci.yml` unchanged in purpose (build + test on every push/PR); adds the OpenAPI up-to-date check (§7.2).
- New `deploy.yml`, triggered by `workflow_run` of `ci` **succeeding on `main`** (untested code never deploys; no deploys from feature branches): path-filter changed services (`src/<Service>/**`, `src/Shared/**` → all), build `app` target with `PROJECT`/`ASSEMBLY` args, push `ghcr.io/<owner>/bloom-<svc>:<git-sha>`; if any `Migrations/` changed, build+push `migrate` and run the Job first; then `kustomize edit set image` + `kubectl apply -k deploy/k8s/overlays/$BLOOM_PROFILE` (repo variable, default `single`), `kubectl rollout status`.
- GitHub secrets: `KUBECONFIG_B64` holding a **ServiceAccount token** kubeconfig; the SA's Role covers only the `bloom` namespace (Deployments, Services, Jobs, Secrets, SealedSecrets, CNPG, KEDA, Ingress, NetworkPolicy…). 6443 is public; the token is the guard. GHCR via `GITHUB_TOKEN`; cluster pulls with an imagePullSecret (sealed) or public packages — guide documents both, default private + pull secret.

### 6.7 Single-node trims (what `single` gives up)

No node-failure survival, no Postgres replica, no RabbitMQ quorum across nodes (quorum queues still declared; 1 replica), no Redis failover, no mTLS (Linkerd off — HLD-ADR-011 service trust then relies on NetworkPolicies allowing only the gateway into service pods; included in base), no autoscaling headroom for the launch peak (QA targets apply to `ha` only). These go in HLD-ADR-026.

### 6.8 Sizing and the `ha` entry point

- Requests/limits are budgeted so each profile fits its nodes with ~15% headroom; the builder writes the per-pod budget table into `deploy/k8s/README.md`. If `ha` doesn't fit 3× t3.large, the guide raises the instance size; it never trims the HLD §9.5 topology.
- `ha` traffic entry (owner decision): an **AWS Network Load Balancer** (TCP passthrough on 80/443, client IP preserved) targets ingress-nginx on all 3 nodes; DNS `api.<domain>` → the NLB. Created by hand per the guide (no IaC). Named in HLD-ADR-026.

## 7. Part C — API contract

### 7.1 `api-contract.md` (repo root, hand-written)

1. Base URL, versioning note, JSON field casing (as produced by ASP.NET Core gRPC JSON transcoding: lowerCamelCase).
2. Auth: sign-up/sign-in, access token (ES256 JWT, 15 min) in `Authorization: Bearer`, refresh via HttpOnly cookie on `POST /auth/refresh` (Origin checked), Google sign-in, staff TOTP; customer vs staff sessions (HLD §9.1, 06-identity).
3. Errors: `google.rpc.Status` + `ErrorInfo` (domain `bloom`), the gateway table (07-api-gateway §5.3), per-service reasons (each LLD §5 Error reasons).
4. Paging: `page_size`, `page_token`, `next_page_token` (HLD §7.4).
5. Rate limits per route group and `Retry-After` (gateway appsettings / 07-api-gateway).
6. Idempotency keys where required (checkout, etc. — per LLD).
7. Real-time: notifications WebSocket hub with one-time ticket (09-notification §5.1).
8. Launch waiting-room flow (HLD §8.1) and checkout → Stripe hosted page → return (HLD §8.2).
9. Endpoint reference grouped by area (Catalog, Reviews, Auth, Me, Cart, Checkout, Orders, Launches, Returns/Warranty, Notifications, then Admin areas): method, path, auth/roles, request and response fields, error reasons. Taken from the `.proto` HTTP annotations; behaviour text only from the LLDs.

### 7.2 `openapi.yaml` (repo root, generated)

Generated from the public `.proto` files (those with `google.api.http` options; internal `*_internal.proto` and `*_cache.proto` excluded) with `protoc-gen-openapi` (google/gnostic, OpenAPI 3, `naming=json`), driven by a checked-in script `deploy/openapi/generate.sh` run in a pinned container image. CI regenerates and fails on diff. Gateway-level facts protos can't express (bearer auth scheme, gateway error responses) are added by the script as a small static overlay.

## 8. Design-doc changes (approved together with this spec)

- **New `doc/high-level-design/adr/HLD-ADR-026-k3s-on-ec2-deployment-profiles.md`** (`Proposed`): cloud target = k3s on AWS EC2; two Kustomize profiles (`single`, `ha`); `ha` = HLD §9.5 unchanged; `single` trims listed in §6.7; S3 for images/backups; GHCR registry; Elastic IP entry on `single`, NLB entry on `ha`. Amends HLD-ADR-014 (does not supersede it). Added to the ADR index.
- **HLD §9.5**: `Environments` row gains "AWS EC2 with k3s (single-node or HA profile, HLD-ADR-026)"; `Object storage` row names S3 in the cloud; HLD §10 decision list gains 026.
- No LLD changes (no service changes).

## 9. Verification (success criteria)

- `kubectl kustomize deploy/k8s/overlays/single` and `.../ha` render without error; `kubeconform` (strict, with CRD schemas for CNPG/KEDA/cert-manager/SealedSecret) passes on both — run in CI.
- A script check: every key in each `*Options.Validate()` / gateway key list appears in that service's `.env.example` and `.env.test`.
- e2e suite passes with the load-test overlay reading `.env.test` (Docker torn down afterwards).
- `openapi.yaml` regenerates byte-identical in CI; it passes an OpenAPI 3 validator.
- `api-contract.md`: every HTTP-annotated method in the public protos appears exactly once (script check against the proto annotations).
- Full `dotnet build` + `dotnet test` unchanged.
- Not verified here: a real EC2 deploy (needs the owner's AWS account, domain and keys). The guide is the owner's runbook for that.

## 10. Left to the builder

File layout inside `deploy/k8s/base`, exact resource requests/limits (fit `single` in 16 GB with ~2 GB headroom), pinned add-on versions, the observability manifests (port the compose configs in `deploy/compose/`), probe timings (`/readyz` api, `/healthz` worker per HLD-ADR-020), KEDA thresholds, the wording of `api-contract.md`.

## 11. Calls made by Claude (owner please check)

- Env files hold only environment-specific values; fixed config stays in `appsettings.json`.
- `.env.test` replaces the inline env blocks in the load-test overlay (§5.4).
- ingress-nginx instead of k3s's bundled Traefik, to match HLD §9.5.
- t3 (x86) instances, not Graviton, to avoid multi-arch builds.
- CI reaches the k3s API on public port 6443 with a namespace-scoped ServiceAccount token.
- Per-database Postgres owner roles and per-service RabbitMQ users (from HLD §9.5 and 00-reliability §9); `migrate.sh` gets per-database credentials with a fallback.
- Migrations connect to the CNPG primary directly, not through the Pooler.
- Deploy runs only after `ci` succeeds on `main`.
- If `ha` doesn't fit 3× t3.large, use bigger instances rather than trimming the topology.
- Deploy only from `main`.
- Files at repo root: `api-contract.md`, `openapi.yaml`.
- On `single`, NetworkPolicies stand in for Linkerd's allow rules.
