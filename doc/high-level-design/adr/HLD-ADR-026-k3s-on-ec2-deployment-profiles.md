# HLD-ADR-026: k3s on AWS EC2 with two deployment profiles (`single`, `ha`)

[Docs](../../README.md) › [High-level design](../high-level-design.md) › [Decision records](README.md)

| | |
|---|---|
| **Status** | Proposed |
| **Date** | 2026-12-05 |
| **Deciders** | Project owner |
| **Amends** | [HLD-ADR-014](HLD-ADR-014-deployment.md) (Platform: "cloud-ready" becomes a concrete cloud target; object storage) |
| **Related** | QA-01, HLD-ADR-011, [high-level-design.md §9.5](../high-level-design.md#95-deployment-topology) |

## Context
[HLD-ADR-014](HLD-ADR-014-deployment.md) chose Kubernetes as the target, "cloud-ready", and left the cloud itself open. Bloom now needs a place to run in the cloud. The owner is one person with one AWS account: a managed Kubernetes service (EKS) costs more than the project needs, and the full topology of HLD §9.5 (3-node RabbitMQ, Postgres primary and replica, Linkerd) is only worth its cost when its availability targets matter. A smaller, cheaper profile should run the same manifests.

## Decision drivers
- One person builds and operates it; plain Kubernetes manifests, no new tooling beyond Kustomize (built into `kubectl`).
- The topology approved in HLD §9.5 must stay available and never be trimmed to fit a machine.
- A cheap profile for demos and day-to-day use, with its limits written down.
- Keep the same service images and manifests on both profiles.

## Considered options
- **Cloud target:** k3s on EC2 · EKS · a single VM with Docker Compose
- **Profiles:** two Kustomize overlays on one base · one topology only · a Helm chart
- **Images and backups:** S3 · MinIO in the cluster
- **Registry:** GitHub Container Registry (GHCR) · Amazon ECR
- **Entry point:** Elastic IP on `single`, Network Load Balancer on `ha` · the same entry on both

## Decision
Chosen:
- **Cloud target: k3s on AWS EC2** (x86 `t3` instances, so images stay single-arch). ingress-nginx replaces k3s's bundled Traefik (`--disable traefik`) to match HLD §9.5; cert-manager, Sealed Secrets, CloudNativePG and KEDA are installed once as cluster add-ons.
- **Two Kustomize profiles on one base** (`deploy/k8s/overlays/`):
  - **`ha`** is HLD §9.5 unchanged: RabbitMQ 3-node quorum, CloudNativePG primary and replica, Redis replica with failover for gateway and launch, HPA on gateway and launch API, KEDA on workers, Linkerd mTLS with allow rules. 3× `t3.large`; if it does not fit, the instance size grows, the topology does not shrink. Traffic enters through an **AWS Network Load Balancer** (TCP 80/443, client IP preserved) to ingress-nginx on all three nodes.
  - **`single`** is one node, 1× `t3.xlarge`, one replica of everything, with the trims below. Traffic enters through the node's **Elastic IP**.
- **S3** replaces MinIO in the cloud: one bucket for product images (staff upload to presigned URLs, public read) and one for CloudNativePG WAL archiving and base backups (RPO ≤ 5 min, RTO ≤ 1 h, as HLD-ADR-014).
- **GHCR** is the image registry (`ghcr.io/<owner>/bloom-<service>:<git-sha>`). GitHub Actions builds, pushes and applies the overlay after `ci` succeeds on `main`, as HLD-ADR-014 (push-based, changed services only); it reaches the cluster with a namespace-scoped ServiceAccount token.

**What `single` gives up:**

| Area | On `single` |
|---|---|
| Node failure | None survived: one node, one EBS volume |
| PostgreSQL | One instance, no replica (backups to S3 still run) |
| RabbitMQ | One node; quorum queues still declared, one replica |
| Redis | No failover |
| Service trust | No Linkerd mTLS. HLD-ADR-011 relies on NetworkPolicies that admit only the gateway into service pods (part of base) |
| Scaling | No HPA, no KEDA; no headroom for the launch peak. QA targets (QA-01 …) apply to `ha` only |
| Observability | Shorter retention (Prometheus 3 d, Loki 72 h, Tempo 24 h) |

## Pros and cons of the options
### k3s on EC2
- ✅ Real Kubernetes at the price of the instances; the same manifests as the local target.
- ❌ The owner runs the control plane, upgrades and node patching; no managed service.

### EKS
- ✅ Managed control plane.
- ❌ A fixed monthly cost and more setup than a portfolio project needs.

### Two profiles on one base
- ✅ One set of manifests; `ha` is the approved design, `single` is a cheap subset of it.
- ❌ Two profiles to keep rendering and tested; `single` is not a production-grade setup.

### Elastic IP on `single`, NLB on `ha`
- ✅ `single` needs no load balancer. The NLB keeps the client IP (per-IP rate limits) and spreads over three nodes.
- ❌ DNS must move from the Elastic IP to the NLB when switching profile; both are created by hand (no IaC).

## Consequences
- ✅ After the one-time cluster setup, `kubectl apply -k` deploys either profile; moving from `single` to `ha` needs a few minutes of downtime and no data move.
- ✅ HLD §9.5 stays the single design; `ha` implements it in full.
- ❌ `single` offers none of the availability or launch-peak guarantees; use it only where that is acceptable.
- ❌ ingress-nginx runs one replica on both profiles, so on `ha` the ingress is down while its pod reschedules after a node loss. It can be scaled by hand.
- ⚠️ Not yet exercised on a real EC2 cluster (needs the owner's AWS account, domain and keys); the first deploy will confirm or correct this record, which is why it is `Proposed`.

## Links
- [HLD-ADR-014](HLD-ADR-014-deployment.md), amended by this record
- [HLD-ADR-011](HLD-ADR-011-service-trust.md)
- [high-level-design.md §9.5](../high-level-design.md#95-deployment-topology)
