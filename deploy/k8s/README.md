# Bloom on k3s (EC2): setup guide

One-time setup for the Kubernetes deployment, then how it is operated. Run every command from the repository root unless it says otherwise. `<angle-brackets>` are values you choose or look up: `<domain>` (your storefront domain, the frontend lives at `https://<domain>`), `<region>` (AWS region), `<owner>` (GitHub user or organisation, lower case), `<elastic-ip>`, `<bucket>`.

Two profiles, picked by the `BLOOM_PROFILE` repository variable and the overlay you apply:

| Profile | Nodes | What it is |
|---|---|---|
| `single` | 1x t3.xlarge (4 vCPU, 16 GB) | Everything once. No node-failure survival (see [HLD-ADR-026](../../doc/high-level-design/adr/HLD-ADR-026-k3s-on-ec2-deployment-profiles.md)). |
| `ha` | 3x t3.large (2 vCPU, 8 GB each) + AWS Network Load Balancer | HLD 9.5 as approved: RabbitMQ 3-node quorum, Postgres primary + replica, Redis replica + Sentinel failover for gateway and launch, HPA, KEDA, Linkerd mTLS. |

Order of work (each step is a section below):

1. Prerequisites. 2. Edit the committed config. 3. AWS: S3 and IAM. 4. AWS: EC2, network. 5. k3s. 6. Linkerd (`ha` only). 7. Bootstrap the cluster (two passes). 8. Sealed Secrets key backup. 9. DNS. 10. Fill the env files and seal. 11. GitHub. 12. Provider webhooks. 13. First deploy. After that: section 14 (operations), 15 (restore rehearsal), 16 (switch to `ha`), 17 (reference: budgets, trims, limits).

## 1. Prerequisites

- An AWS account, a domain you control (DNS at any provider), a GitHub repository with Actions enabled, accounts at Stripe, Shippo, Resend and Google Cloud (OAuth client).
- On your machine: `kubectl` 1.33, `kubeseal` v0.41.2 (matches the controller the guide installs), `openssl`, Docker (only for `deploy/k8s/check.sh`), `git`, optionally `gh` (GitHub CLI), `ssh`.

## 2. Edit the committed config (once, then commit)

Three files carry values that are yours. Edit them before the cluster exists.

| File | Change |
|---|---|
| `deploy/k8s/bootstrap/cluster-issuer.yaml` | `email:` to your ops address (Let's Encrypt sends expiry notices there). |
| `deploy/k8s/overlays/single/site.env` and `deploy/k8s/overlays/ha/site.env` | `API_HOST=api.<domain>` (Kustomize `replacements` copy it into the Ingress host and TLS host). |
| `deploy/k8s/base/data/postgres/object-store.yaml` | `destinationPath: s3://<backups-bucket>/` and `AWS_REGION` value (both are placeholders in the file). |

```bash
git add deploy/k8s && git commit -m "chore(deploy): site values"
```

Do not push to `main` yet: every push that passes `ci` starts a deploy. The first push happens in section 13, after the cluster is ready.

## 3. AWS: S3 and IAM

Two buckets, two IAM users. Do this in the console; names are yours (bucket names are global).

**Images bucket** (`<images-bucket>`, in `<region>`): product images, written by the browser through presigned URLs and read by anyone.

1. Create the bucket. Under "Block public access" untick only the two options about public bucket policies and keep the ACL options on (a bucket policy, not ACLs, grants the read).
2. Bucket policy (public read of objects):

   ```json
   {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::<images-bucket>/*"}]}
   ```

3. CORS (Permissions > Cross-origin resource sharing): staff upload with `PUT` from the storefront, everyone reads with `GET`.

   ```json
   [
     {"AllowedOrigins":["https://<domain>"],"AllowedMethods":["PUT"],"AllowedHeaders":["*"],"MaxAgeSeconds":3000},
     {"AllowedOrigins":["*"],"AllowedMethods":["GET"],"AllowedHeaders":["*"],"MaxAgeSeconds":3000}
   ]
   ```

4. IAM user `bloom-catalog-images` with this inline policy; create an access key (it goes into `src/Catalog/.env`):

   ```json
   {"Version":"2012-10-17","Statement":[
     {"Effect":"Allow","Action":["s3:PutObject","s3:GetObject","s3:DeleteObject"],"Resource":"arn:aws:s3:::<images-bucket>/*"},
     {"Effect":"Allow","Action":["s3:ListBucket","s3:GetBucketLocation"],"Resource":"arn:aws:s3:::<images-bucket>"}]}
   ```

**Backups bucket** (`<backups-bucket>`, same region, all public access blocked, default encryption on): Postgres WAL archive and daily base backups (RPO at most 5 minutes, HLD-ADR-014).

- IAM user `bloom-pg-backups` with the same policy shape on `<backups-bucket>` (object `Put/Get/Delete`, bucket `ListBucket/GetBucketLocation`); its access key goes into `data.env` (section 10).
- The `ObjectStore` keeps backups and WAL for 30 days (`retentionPolicy: 30d` in `deploy/k8s/base/data/postgres/object-store.yaml`; change it there). Configure no S3 lifecycle rule on this bucket: the plugin deletes expired objects itself.

## 4. AWS: EC2 and network

Use Ubuntu Server 24.04 LTS, **x86_64** (the images are amd64 only). Root volume gp3: 100 GiB for `single`, 60 GiB per node for `ha` (Postgres, RabbitMQ, Redis and observability use k3s local-path volumes on the node disk: about 48 GiB of claims on `single`).

### `single`

- 1x t3.xlarge, an Elastic IP (`<elastic-ip>`), a key pair.
- Security group:

  | Port | Source | Why |
  |---|---|---|
  | 80, 443 | 0.0.0.0/0 | HTTP-01 challenge and API traffic |
  | 6443 | 0.0.0.0/0 | Kubernetes API for GitHub Actions (guarded by the CI token and the namespace-scoped Role, section 11) |
  | 22 | your IP only | SSH |

### `ha`

- 3x t3.large, same AMI and volumes, one security group for all three, one Elastic IP on node 1 (the Kubernetes API endpoint for CI and `kubectl`; `<elastic-ip>` below).
- The security group is the table above plus a rule allowing **all traffic from the group itself** (etcd 2379-2380, kubelet 10250, Flannel VXLAN 8472/udp, pod traffic).
- **Network Load Balancer** (internet-facing, same VPC and subnets): listeners TCP 80 and TCP 443, each to a target group of type *instance*, protocol TCP, same port, health check TCP on the traffic port, all 3 nodes registered, **client IP preservation on** (the default for instance targets; the per-IP rate limits need the real client address, spec 6.3). Because the client IP is preserved, the node security group sees client addresses, which is why 80/443 are open to 0.0.0.0/0 above.
- ingress-nginx runs as a DaemonSet (`deploy/k8s/bootstrap/addons/ingress-nginx.yaml`), one pod per node, with `externalTrafficPolicy: Local`, so all three targets pass the health check; check the target group's health status after section 13.
- NLB and security groups are created by hand; there is no IaC.

## 5. k3s

Pinned to the Kubernetes 1.33 line (`check.sh` validates manifests against 1.33.0; `deploy.yml` uses kubectl 1.33.13). Traefik is disabled because ingress-nginx is the ingress (HLD 9.5). `--tls-san` puts the public address into the API certificate, which CI needs.

### `single`

```bash
ssh ubuntu@<elastic-ip>
curl -sfL https://get.k3s.io | INSTALL_K3S_VERSION='v1.33.13+k3s2' sh -s - server \
  --disable traefik --tls-san <elastic-ip>
sudo k3s kubectl get nodes   # Ready
```

### `ha` (3 servers, embedded etcd)

```bash
# node 1
curl -sfL https://get.k3s.io | INSTALL_K3S_VERSION='v1.33.13+k3s2' sh -s - server \
  --cluster-init --disable traefik --tls-san <elastic-ip>
sudo cat /var/lib/rancher/k3s/server/node-token        # <token>

# nodes 2 and 3 (<node1-private-ip> = node 1's VPC address)
curl -sfL https://get.k3s.io | INSTALL_K3S_VERSION='v1.33.13+k3s2' K3S_TOKEN='<token>' sh -s - server \
  --server https://<node1-private-ip>:6443 --disable traefik --tls-san <elastic-ip>
```

All 3 nodes must show `Ready` in `kubectl get nodes`.

### kubectl on your machine

This uses the k3s admin credential: keep the file private and never commit it.

```bash
ssh ubuntu@<elastic-ip> sudo cat /etc/rancher/k3s/k3s.yaml \
  | sed 's#https://127.0.0.1:6443#https://<elastic-ip>:6443#' > ~/.kube/bloom.yaml
chmod 600 ~/.kube/bloom.yaml
export KUBECONFIG=~/.kube/bloom.yaml
kubectl get nodes
```

## 6. Linkerd (`ha` only)

Linkerd is not in `deploy/k8s/bootstrap/`; it is installed with its CLI, pinned to an edge release (open-source Linkerd ships edge releases only). The `ha` overlay needs its `policy.linkerd.io` CRDs, so install it before the first `ha` apply. Skip this section on `single` (the overlay has no mesh; NetworkPolicies are the trust boundary).

```bash
curl -sL https://run.linkerd.io/install-edge | LINKERD2_VERSION=edge-26.11.3 sh
export PATH="$HOME/.linkerd2/bin:$PATH"
linkerd version --client                          # edge-26.11.3
linkerd check --pre
linkerd install --crds | kubectl apply -f -
linkerd install | kubectl apply -f -
linkerd check
```

`edge-26.11.3` was the current edge release when this guide was written; CI does not check it against the overlay. The overlay's `Server` objects use `policy.linkerd.io/v1beta3`: if `kubectl apply` rejects that apiVersion on the version you installed, tell the maintainer (do not edit around it). The generated identity issuer certificate expires after one year: put the date in your calendar and rotate it before then (Linkerd docs, "Manually rotating control plane TLS credentials"); `linkerd check` warns before expiry.

## 7. Bootstrap the cluster

`deploy/k8s/bootstrap/` holds what CI must never apply: the `bloom` namespace, the CI ServiceAccount and Role, the `letsencrypt` ClusterIssuer, and the add-ons as k3s `HelmChart` objects (k3s installs them itself):

| Add-on | Chart / version | Namespace |
|---|---|---|
| ingress-nginx (DaemonSet, `externalTrafficPolicy: Local`) | 4.15.1 | `ingress-nginx` |
| cert-manager | v1.21.3 | `cert-manager` |
| sealed-secrets (controller `sealed-secrets-controller`) | 2.22.0, from `bitnami.github.io/sealed-secrets` | `kube-system` |
| cloudnative-pg | 0.29.2 (operator 1.30.2) | `cnpg-system` |
| plugin-barman-cloud | 0.9.0 (plugin v0.16.0, needs CNPG 1.30 or newer) | `cnpg-system` |
| keda | 2.21.1 | `keda` |

A fresh cluster needs **two apply passes**: the ClusterIssuer needs cert-manager's CRDs, which exist only after the cert-manager chart has installed. The first pass reports an error for `ClusterIssuer`; that is expected.

```bash
kubectl apply -k deploy/k8s/bootstrap        # pass 1: error on ClusterIssuer is expected
kubectl get pods -A                          # wait until cert-manager, cnpg-system, keda,
                                             # ingress-nginx and sealed-secrets pods are Running
kubectl apply -k deploy/k8s/bootstrap        # pass 2: clean
```

(`plugin-barman-cloud` retries by itself until cert-manager and CloudNativePG are up; give it a few minutes.) Check the CRDs the overlays need:

```bash
kubectl get crd clusterissuers.cert-manager.io clusters.postgresql.cnpg.io \
  poolers.postgresql.cnpg.io objectstores.barmancloud.cnpg.io scaledobjects.keda.sh \
  sealedsecrets.bitnami.com
```

**Do not re-apply `bootstrap/` as a whole after an `ha` deploy.** Its `namespace.yaml` has no `linkerd.io/inject` annotation, which the `ha` overlay adds to the namespace; re-applying bootstrap strips it. If you change one bootstrap file later, apply that file alone, for example `kubectl apply -f deploy/k8s/bootstrap/cluster-issuer.yaml`; if you did re-apply it, restore the annotation with `kubectl annotate namespace bloom linkerd.io/inject=enabled --overwrite`. (Re-applying the whole overlay also restores it, but `kubectl apply -k` resets every service image to its untagged placeholder name: the new pods then wait in `ImagePullBackOff`, the old ones keep serving, and the next `ci` run on `main` rebuilds those services and fixes the images.)

## 8. Sealed Secrets: certificate and key backup

```bash
kubeseal --fetch-cert > /dev/null && echo "controller reachable"
(umask 077 && kubectl -n kube-system get secret -l sealedsecrets.bitnami.com/sealed-secrets-key -o yaml > ~/sealed-secrets-key-backup.yaml)
```

`~/sealed-secrets-key-backup.yaml` is the private key that decrypts every SealedSecret in git. It is written to your home directory, outside the repository: move it to secure storage (encrypted disk, password manager, offline copy) and delete the local file. If the key is lost, every secret must be re-entered and re-sealed. The controller creates a new key every 30 days (old ones stay valid), so repeat the backup after each renewal or at least before any cluster rebuild.

Restoring on a rebuilt cluster: `kubectl apply -f ~/sealed-secrets-key-backup.yaml` (from wherever you stored it), then `kubectl -n kube-system rollout restart deployment/sealed-secrets-controller`.

`seal-secrets.sh` fetches the certificate from the cluster by itself (kubeseal's defaults match the controller name and namespace). To seal offline, save `kubeseal --fetch-cert > cert.pem` and pass `--cert cert.pem`.

## 9. DNS

| Record | Value |
|---|---|
| `api.<domain>` | `single`: A record to `<elastic-ip>`. `ha`: CNAME (or Route 53 alias) to the NLB DNS name. |
| Resend records | The DKIM, SPF and bounce (MX) records Resend shows after you add `<domain>` under Domains in its dashboard; wait until the domain shows as verified. The sender `Notification__Email__From` must be on that domain. |

The frontend (`https://<domain>`) is hosted elsewhere; the API only needs to know it as the allowed origin. cert-manager issues the `api.<domain>` certificate (HTTP-01) once DNS resolves and the Ingress exists (section 13).

## 10. Fill the env files and seal

Each service reads one file, `src/<Service>/.env` (gitignored), written from the committed `src/<Service>/.env.example`; the data tier reads `data.env` in `deploy/k8s/` (gitignored), written from `deploy/k8s/data.env.example`. Never commit either; only the sealed output is committed.

```bash
for s in Gateway Identity Catalog Inventory Launch Order Payment Fulfillment Notification; do
  cp -n src/$s/.env.example src/$s/.env
done
(cd deploy/k8s && cp -n data.env.example data.env)
```

Rules (the generation command sits next to each variable in the `.env.example`):

- Fill **every** blank and replace every `<placeholder>` (`<domain>`, `<region>`, `<bucket>`, `<password>`). Blank is refused by `seal-secrets.sh`, including `Identity__Google__ClientId`.
- 32-byte keys (`CodePepper`, `CodeEncryptionKey`, `TotpKey`): `openssl rand -base64 32`. `Notification__CodeEncryptionKey` must equal `Identity__CodeEncryptionKey`. `Launch__PassKeys__0__Key`: base64, at least 32 bytes.
- `Identity__SigningKeys__0__PrivateKeyPem`: P-256 PKCS#8 PEM on **one line with literal `\n`**, inside double quotes; `seal-secrets.sh` turns the `\n` into real newlines.
- `Identity__DataProtection__Certificate`: base64 PKCS#12 with a private key and no password.
- **Passwords you invent here are the real ones.** Generate each with `openssl rand -hex 24`. A service's `Database` password becomes its Postgres role password, and its `RabbitMq` password becomes its RabbitMQ user password (percent-encode special characters in the URI; hex needs none). The `Database` username must be the service name, except Inventory, which must use `inventory_app`.
- `Maximum Pool Size` is already set to the Pooler's budget (launch 40, order 40, the other six 15; sum 170 of Postgres `max_connections` 200). Do not change it without changing the matching `default_pool_size` in `deploy/k8s/base/data/postgres/poolers.yaml`.
- Catalog: the images bucket, its region and the `bloom-catalog-images` key. Payment: Stripe key and the webhook signing secret. The `whsec_` secret does not exist until the Stripe endpoint does (sections 12 and 13), so for now set `Payment__Stripe__WebhookSecret=whsec_placeholder` (any non-blank value passes `seal-secrets.sh`); webhook calls fail signature checks until you replace it in section 12. Fulfillment: Shippo token and a webhook path secret (`openssl rand -hex 24`). Notification: Resend key and `Email__From` on your verified domain. Identity: Google OAuth client id. Gateway: `Gateway__AllowedOrigins__0=https://<domain>`; `TrustedProxies` stays the k3s pod network `10.42.0.0/16`.
- `data.env` holds the values no service owns: the Inventory owner role password, the RabbitMQ `admin` and `keda` passwords, the Erlang cookie, the backups IAM key, the GHCR pull user and token, the Grafana admin password. Create the GHCR token as a classic personal access token with `read:packages` (fine-grained tokens do not support packages).

Seal:

```bash
deploy/k8s/seal-secrets.sh
git status --short deploy/k8s/base      # the sealed-secret.yaml files and the data/secrets files changed
git add deploy/k8s/base && git commit -m "chore(deploy): sealed secrets"     # push in section 13
```

`seal-secrets.sh` seals everything before writing anything. It refuses, naming the file and key: a blank value, any value still containing a `<placeholder>` token such as `<domain>` or `<bucket>` (a real value like `Bloom <no-reply@shop.example.org>` passes), a `<password>`-shaped password, a `Database` Username other than the expected role, a RabbitMQ user missing from `deploy/k8s/base/data/rabbitmq/permissions.json`. It writes `Secret` objects: `<svc>-env` (nine), `pg-role-<svc>` (and `pg-role-inventory-app`), `rabbitmq-definitions`, `rabbitmq-erlang-cookie`, `keda-rabbitmq`, `migrate-credentials`, `cnpg-backup-s3`, `ghcr-pull`, `grafana-admin`. Every committed SealedSecret starts with the annotation `bloom.dev/placeholder: "true"`; sealing replaces the file and drops it. **Deploys are blocked while any file still carries the marker**, so all of them, including `ghcr-pull`, must be sealed. (If you make the GHCR packages public, still seal `ghcr-pull` with any valid user and token.)

### RabbitMQ permissions (what `permissions.json` encodes)

Each service has its own RabbitMQ user (`<svc>`; gateway user `gateway`) on vhost `/`, plus `admin` (administrator) and `keda` (monitoring tag, no queue rights). The regexes in `deploy/k8s/base/data/rabbitmq/permissions.json` come from the naming in 00-reliability 5.1 and the declarations the shared topology initializer makes:

- `own` = `<svc>\..*`: the service's exchanges and all its queues, retry and DLQ included. Gateway is the exception: its only queue is `api-gateway.tokens-revoked`, so its `own` is that exact name.
- `configure` = own, plus `<producer>\.events` for each producer it consumes, plus `<target>\.commands` for each command target (the code declares those foreign exchanges actively, so a stricter rule would stop the worker at start).
- `write` = own, plus `amq\.default` (retry and DLQ publishes go through the default exchange), plus the command targets' `.commands`. Gateway has no `amq.default`.
- `read` = own, plus the `<producer>\.events` it binds.
- Command targets: order to inventory, launch, payment; fulfillment to inventory, payment. `keda` is `^$` everywhere.

## 11. GitHub

**Cluster credential for CI.** `bootstrap/ci-rbac.yaml` created the ServiceAccount `ci-deployer` with a Role over exactly the kinds the overlays render, in the namespace `bloom` (and a ClusterRole `ci-deployer-namespace` that can only get/update/patch the Namespace named `bloom`). Build a kubeconfig from its token Secret `ci-deployer-token`:

```bash
TOKEN=$(kubectl -n bloom get secret ci-deployer-token -o jsonpath='{.data.token}' | base64 -d)
CA=$(kubectl -n bloom get secret ci-deployer-token -o jsonpath='{.data.ca\.crt}')
cat > ~/ci-kubeconfig.yaml <<EOF
apiVersion: v1
kind: Config
clusters:
  - name: bloom
    cluster: {server: "https://<elastic-ip>:6443", certificate-authority-data: "$CA"}
users:
  - name: ci-deployer
    user: {token: "$TOKEN"}
contexts:
  - name: bloom
    context: {cluster: bloom, user: ci-deployer, namespace: bloom}
current-context: bloom
EOF
chmod 600 ~/ci-kubeconfig.yaml
KUBECONFIG=~/ci-kubeconfig.yaml kubectl auth can-i create deployments   # yes
KUBECONFIG=~/ci-kubeconfig.yaml kubectl auth can-i create namespaces    # no
base64 < ~/ci-kubeconfig.yaml | tr -d '\n' | gh secret set KUBECONFIG_B64
rm ~/ci-kubeconfig.yaml
```

(Or paste the base64 text into Settings > Secrets and variables > Actions > New repository secret `KUBECONFIG_B64`.) Port 6443 is public; the token is the guard, so treat the secret like a password.

**Variable.** Settings > Secrets and variables > Actions > Variables: `BLOOM_PROFILE` = `single` or `ha` (unset means `single`; any other value fails the deploy).

```bash
gh variable set BLOOM_PROFILE --body single
```

**Images (GHCR).** The workflow pushes `ghcr.io/<owner>/bloom-<svc>:<git-sha>` (nine services) and `bloom-migrate` with the built-in `GITHUB_TOKEN`; no secret is needed for pushing. Default: packages stay private and the cluster pulls with the sealed `ghcr-pull` (`GHCR_USERNAME`/`GHCR_PULL_TOKEN` from `data.env`, section 10). Alternative: after the first push set each of the ten packages to Public (Package settings > Danger zone > Change visibility); pulls then need no credential, but `ghcr-pull` must still be sealed (the placeholder check blocks the deploy otherwise).

## 12. Provider webhooks

| Provider | Endpoint | Secret |
|---|---|---|
| Stripe | `https://api.<domain>/webhooks/stripe` | Create the endpoint in the Stripe dashboard (events as listed in 04-payment LLD); copy its signing secret (`whsec_...`) and follow the steps below. |
| Shippo | `https://api.<domain>/webhooks/shippo/<secret>` | `<secret>` is `Fulfillment__Shippo__WebhookSecret`: generate it first (`openssl rand -hex 24`), put it in the env file, use the same string in the URL. |

Create the Stripe endpoint after DNS and the certificate work (section 13), because Stripe needs a reachable HTTPS URL; replace the temporary value afterwards:

1. Put the real `whsec_...` in `src/Payment/.env` as `Payment__Stripe__WebhookSecret`.
2. Run `deploy/k8s/seal-secrets.sh`, then commit `deploy/k8s/base` (sealing rewrites every sealed secret; the payment one carries the change) and push to `main`; the deploy applies the new `payment-env`.
3. Restart the payment pods. A push that changes only a sealed secret builds nothing, and pods read secrets only at start (section 14), so CI does not restart them: `kubectl -n bloom rollout restart deployment/payment-api deployment/payment-worker` (both read `payment-env`).

## 13. First deploy

Prerequisites done: sections 2 to 11, all secrets sealed and committed (`python3 -I deploy/k8s/changed_services.py --check-placeholders` prints nothing and exits 0).

1. **Apply the overlay once by hand.** CI cannot start the first deploy on its own: the migration Job needs the Postgres cluster `bloom-pg`, `migrate-credentials` and `ghcr-pull` to exist, and only this apply creates them.

   ```bash
   kubectl apply -k deploy/k8s/overlays/single     # or overlays/ha (Linkerd from section 6 is installed)
   ```

   The service pods will sit in `ErrImagePull` / `ImagePullBackOff`: no image exists yet (their image names are placeholders that CI rewrites). That is expected. Wait for the data tier:

   ```bash
   kubectl -n bloom get cluster.postgresql.cnpg.io bloom-pg     # "Cluster in healthy state"
   kubectl -n bloom get pods                                    # rabbitmq-*, *-redis-*, pg-pooler-* Running
   kubectl -n bloom get certificate                             # api-tls Ready once DNS resolves (section 9)
   ```

   On `ha`, gateway-api and launch-api have no `spec.replicas` (the HPA owns it) and neither do the nine workers (KEDA owns it): the first apply starts one pod each until the HPA raises the two APIs to 2.

2. **Let CI do the rest.** Push your local commits to `main` (the site values and the sealed secrets). When `ci` succeeds, `deploy` runs: with no `deploy-state` ConfigMap it builds all nine services, builds and runs `bloom-migrate` (the Job `migrate`, applied from `deploy/k8s/migrate/`, waited 10 minutes), applies the overlay with the new image tags, waits for every rollout, then records the deployed commit in the ConfigMap `deploy-state`. A service whose running image has no tag (after a manual `kubectl apply -k`) is rebuilt even if its sources did not change, and a run for a commit older than the deployed one stops without touching the cluster (`ci` runs can finish out of order). Because of the placeholder check it stops before building if any SealedSecret is unsealed. A failed migration makes the run wait the full 10 minutes before it fails; nothing is deployed in that case (`kubectl -n bloom logs job/migrate`).

3. **Verify** (these are the "verify on first deploy" items from section 17):

   ```bash
   kubectl -n bloom get pods                                    # all Running and Ready
   curl -i https://api.<domain>/healthz                         # 200 once the certificate is issued
   kubectl -n bloom exec rabbitmq-0 -- rabbitmqctl list_users   # nine service users, admin, keda
   kubectl -n bloom get backup,scheduledbackup                  # first base backup completes (immediate: true)
   ```

   - Pods Running but not Ready, with probe timeouts in `kubectl describe pod`: kubelet probes are being blocked by the default-deny NetworkPolicies (k3s's policy controller).
   - `ha` only: `linkerd -n bloom check --proxy`; `kubectl -n bloom get scaledobject` (READY True); then exercise **one Redis failover**:

     ```bash
     kubectl -n bloom exec gateway-redis-sentinel-0 -- redis-cli -p 26379 sentinel get-master-addr-by-name gateway-redis
     kubectl -n bloom delete pod gateway-redis-0       # or gateway-redis-1, whichever is the master above
     # repeat the first command: a new master address within seconds; gateway /readyz and logins keep working
     ```

From now on every push to `main` that passes `ci` deploys by itself (changed services only; `src/Shared/` or `deploy/docker/` rebuilds all).

## 14. Operations

- **Grafana and RabbitMQ UI are not exposed.** Port-forward:

  ```bash
  kubectl -n bloom port-forward svc/grafana 3000:3000       # http://localhost:3000, user admin
  kubectl -n bloom get secret grafana-admin -o jsonpath='{.data.admin-password}' | base64 -d
  kubectl -n bloom port-forward svc/rabbitmq 15672:15672    # http://localhost:15672, user admin (RABBITMQ_ADMIN_PASSWORD)
  ```

- **Rotating a secret:** edit the `.env` or `data.env`, run `deploy/k8s/seal-secrets.sh`, commit and push. Pods read secrets at start, so restart them: `kubectl -n bloom rollout restart deployment` (and the matching StatefulSet for data-tier changes). Rotating a Postgres role password also needs the new password in the service `.env` in the same run.
- **Config changes that need a restart:** the Loki, Tempo and RabbitMQ ConfigMaps have no hash suffix, so changing them does not roll the pod: `kubectl -n bloom rollout restart statefulset/loki` (or `tempo`, `rabbitmq`).
- **Observability pods** carry the label `app.kubernetes.io/part-of=bloom-observability` (for example `kubectl -n bloom get pods -l app.kubernetes.io/part-of=bloom-observability`).
- **Validate manifests locally** (Docker; renders both overlays, schema-checks, runs the assertions): `deploy/k8s/check.sh`. CI runs the same in the `deploy-checks` job.
- **The deployed commit** is recorded in the ConfigMap `deploy-state` (`kubectl -n bloom get configmap deploy-state -o jsonpath='{.data.sha}'`).

## 15. Restore rehearsal (CloudNativePG, HLD 9.5 Backup)

Rehearse once before launch and write the date and the time it took into your runbook (target: RTO at most 1 hour, RPO at most 5 minutes). It restores the latest backup into a throwaway cluster in a separate namespace, so production is untouched (the `bloom` NetworkPolicies would also block an extra cluster there).

```bash
kubectl -n bloom get backup                                   # at least one phase=completed
kubectl create namespace bloom-restore
(cd deploy/k8s && set -a && . ./data.env &&               # the backups IAM key from data.env
  kubectl -n bloom-restore create secret generic cnpg-backup-s3 \
    --from-literal=ACCESS_KEY_ID="$CNPG_BACKUP_ACCESS_KEY_ID" \
    --from-literal=ACCESS_SECRET_KEY="$CNPG_BACKUP_SECRET_ACCESS_KEY")
kubectl -n bloom-restore apply -f deploy/k8s/base/data/postgres/object-store.yaml
kubectl -n bloom-restore apply -f - <<'EOF'
apiVersion: postgresql.cnpg.io/v1
kind: Cluster
metadata:
  name: bloom-pg-restore
spec:
  instances: 1
  imageName: ghcr.io/cloudnative-pg/postgresql:17.6
  storage: {size: 20Gi, storageClass: local-path}
  bootstrap:
    recovery:
      source: origin
      # recoveryTarget: {targetTime: "2026-12-05 10:00:00+00"}   # optional point in time
  externalClusters:
    - name: origin
      plugin:
        name: barman-cloud.cloudnative-pg.io
        parameters:
          barmanObjectName: bloom-pg-backups
          serverName: bloom-pg
EOF
kubectl -n bloom-restore get cluster -w                       # until "Cluster in healthy state"; note the elapsed time
kubectl -n bloom-restore exec bloom-pg-restore-1 -- psql -d bloom_order -c '\dt'     # the tables are there; compare a row count with production
kubectl delete namespace bloom-restore                        # clean up (also frees the 20Gi volume)
```

On `single` the restore cluster adds about 1 GiB of memory requests on the same node: do it while traffic is low. A real recovery uses the same `bootstrap.recovery` and `externalClusters` stanzas in `deploy/k8s/base/data/postgres/cluster.yaml` for a new cluster named `bloom-pg`, so the Service `bloom-pg-rw` and every connection string stay unchanged; plan it from this rehearsal's timings.

## 16. Switching `single` to `ha`

Downtime of a few minutes, no data move: node 1 keeps its volumes and stays in the cluster (it may stay a t3.xlarge; larger nodes only add headroom).

1. Confirm a recent backup: `kubectl -n bloom get backup`.
2. Create the two t3.large nodes, the NLB and the security-group rule from section 4 (`ha`).
3. Convert node 1's k3s from SQLite to embedded etcd by re-running the installer with `--cluster-init` and the **same version and flags** (this restarts k3s; it keeps your workloads):

   ```bash
   curl -sfL https://get.k3s.io | INSTALL_K3S_VERSION='v1.33.13+k3s2' sh -s - server \
     --cluster-init --disable traefik --tls-san <elastic-ip>
   ```

4. Join nodes 2 and 3 as servers (section 5, `ha`), then install Linkerd (section 6).
5. Prepare the Redis StatefulSets. `spec.serviceName` is immutable and differs between the profiles (`gateway-redis` vs `gateway-redis-nodes`), so delete the two StatefulSets and keep their pods and volumes; the `ha` apply recreates them and adopts the pods:

   ```bash
   kubectl -n bloom delete statefulset gateway-redis launch-redis --cascade=orphan
   ```

6. Apply the overlay:

   ```bash
   kubectl apply -k deploy/k8s/overlays/ha
   kubectl -n bloom get pods -w            # CNPG replica, rabbitmq-1/-2, Redis replicas and Sentinels come up
   ```

   This resets every service Deployment to its untagged placeholder image, so their new pods wait in `ImagePullBackOff` while the old pods keep serving. Do **not** run `rollout restart` now: it would replace working pods with ones that cannot pull. RabbitMQ grows the quorum queues onto the new nodes by itself (continuous membership reconciliation).

7. Set the variable so CI applies the same overlay, then let CI rebuild: `gh variable set BLOOM_PROFILE --body ha`, then re-run the latest `ci` run on `main` (Actions > ci > Re-run all jobs) or push a commit. The deploy sees the untagged images, rebuilds the nine services, and applies `ha` with real tags; the new pods are created with the Linkerd proxies (injection happens only at pod creation).
8. Move DNS: `api.<domain>` from the Elastic IP to the NLB name (lower the TTL a day before).
9. Run the `ha` checks of section 13 step 3, including one Redis failover.

Switching back is not covered: `ha` to `single` would drop quorum members and the replica.

## 17. Reference

### Per-pod memory and CPU budget

Memory per pod, request / limit, as rendered by `kubectl kustomize deploy/k8s/overlays/<profile>`; totals are the sums `deploy/k8s/test_manifests.py` computes (Deployments, StatefulSets with their Linkerd proxy request on `ha`, CNPG instances and Poolers; the transient `migrate` Job, 128 / 384 MiB, is excluded).

| Pod | `single` replicas | `ha` replicas | Request | Limit |
|---|---|---|---|---|
| `<svc>-api` (9 services) | 1 each | 1 each; gateway and launch 2 (HPA 2..6) | 192 MiB | 320 MiB |
| `<svc>-worker` (9 services) | 1 each | 1 each (KEDA 1..4) | 128 MiB | 192 MiB |
| `bloom-pg` (CNPG, per instance) | 1 | 2 | 1024 MiB | 1536 MiB |
| `pg-pooler-<svc>` (8 Poolers, 1 instance each) | 1 each | 1 each | 48 MiB | 96 MiB |
| `rabbitmq` | 1 | 3 | 768 MiB | 1024 MiB |
| `gateway-redis` | 1 | 2 | 32 MiB | 128 MiB |
| `launch-redis` | 1 | 2 | 64 MiB | 256 MiB |
| the other 6 `<svc>-redis` (identity, catalog, inventory, order, fulfillment, notification) | 1 each | 1 each | 32 MiB | 128 MiB |
| `gateway-redis-sentinel`, `launch-redis-sentinel` | none | 3 each | 16 MiB | 64 MiB |
| `linkerd-proxy` sidecar (every `<svc>-api` and `<svc>-worker` pod, annotated requests only) | none | 1 per pod (20 at baseline) | 20 MiB | none |
| `prometheus`, `loki`, `tempo` | 1 each | 1 each | 256 MiB | 512 MiB |
| `grafana`, `otel-collector` | 1 each | 1 each | 128 MiB | 256 MiB |
| **Total** | | | **single 6368 MiB = 6.22 GiB** / **ha 9904 MiB = 9.67 GiB** | **single 11136 MiB = 10.88 GiB** / **ha 16128 MiB = 15.75 GiB** |

- `single`: 6.22 GiB requests and 10.88 GiB limits on 16 GB (the test caps are 12 and 14 GiB). CPU requests total 2.65 vCPU of 4. k3s, the cluster add-ons and the CNPG sidecars are not in these numbers.
- `ha`: 9.67 GiB requests on 3x 8 GB (the test cap is 17 GiB of requests), CPU requests 3.91 vCPU of 6 (both include a 20 MiB / 10m request on every proxy; the proxies have no limit, so the limits total is unchanged). At full scale-out (every API HPA at 6 and every worker KEDA at 4) the rendered requests become 15.2 GiB. Not in the render: what the proxies use above their request (about 20-40 MiB each) and the Linkerd control plane (about 250-400 MiB); with the add-ons that is an estimate of 11-12 GiB at baseline. If real use shows the nodes too tight (`kubectl top nodes`), raise the instance size (t3.xlarge); the `ha` topology is never trimmed.
- Postgres: `max_connections` 200; Pooler budgets (default_pool_size, transaction mode, one instance each) launch 40, order 40, the other six 15 (170 in total, at most 180 allowed); the app's `Maximum Pool Size` equals the Pooler's. A second Pooler instance would double that service's server connections, so instances stay 1.

### What `single` gives up

See [HLD-ADR-026](../../doc/high-level-design/adr/HLD-ADR-026-k3s-on-ec2-deployment-profiles.md) (the profile table and Consequences).

### Known limits (verify on first deploy)

- **Linkerd control plane is a single replica on `ha`** (`linkerd install` without its HA values): while it is down, meshed pods keep serving but new pods cannot be injected or authorised.
- **Gateway client IP behind the Linkerd inbound proxy on `ha` is unverified.** If the proxy reaches the app from 127.0.0.1, the Gateway's `TrustedProxies` (`10.42.0.0/16`) will not match and the per-IP rate limits collapse into one bucket. Verify on the first `ha` deploy: send requests from two different addresses and check the gateway logs for the client IP.
- **Containers run as root.** The current `deploy/docker/Dockerfile` has no `USER`; nothing in the manifests changes that.
- **Kubelet probes vs default-deny NetworkPolicies** on k3s's policy controller: unverified on a real cluster (section 13 step 3 says what a failure looks like).
- **KEDA reads queue lengths over HTTP with the default vhost**: the host in Secret `keda-rabbitmq` ends in `/`; confirm the ScaledObjects report READY on `ha`.
- **Redis Sentinel failover on `ha`:** clients use `<svc>-redis-sentinel:26379,serviceName=<svc>-redis` and the Sentinels announce hostnames; exercise one failover (section 13).
- **Linkerd on `ha`:** the inbound proxy port 4143 is opened in the NetworkPolicies and kubelet probe authorization on Server-selected pods is assumed; confirm with `linkerd check --proxy` and the pod probes. ingress-nginx is **not meshed**: the gateway's allow rule is a `NetworkAuthentication` for 0.0.0.0/0 (the NetworkPolicy still pins the source to the `ingress-nginx` namespace). The identity issuer certificate expires after one year (section 6).
- **Never exercised on a real cluster:** `kubeseal` output, RabbitMQ booting from the generated `definitions.json`, the Redis/Sentinel start scripts, the Linkerd policies.
- **Backups:** CNPG creates an unused empty `app` database (there is no `bootstrap.initdb`).
- **RabbitMQ permissions are broader than "own only":** each service user has `configure` on the foreign exchanges it declares and `write` on `amq.default` (the code's declares and the retry/DLQ publishes need both).
- **`ha` control plane:** the CI kubeconfig points at node 1's address; if node 1 is down the pods keep running but CI cannot deploy until you point `KUBECONFIG_B64` at another server.
