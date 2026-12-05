"""Assertions over a rendered overlay: python3 -I test_manifests.py <profile> <render.jsonl>.

Stdlib only. One function per assertion, each `(docs, profile)`; main() runs them all.
Later tasks append assertions and add them to ASSERTIONS. Not a unittest module (R1):
`unittest discover` imports this file, so all work sits under __main__.
"""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
SERVICES = ["gateway", "identity", "catalog", "inventory", "launch", "order", "payment", "fulfillment", "notification"]
NAME = "app.kubernetes.io/name"
COMPONENT = "app.kubernetes.io/component"
# HLD section 7.1 synchronous (gRPC) calls: (caller, callee).
GRPC_EDGES = {
    ("order", "catalog"), ("launch", "catalog"), ("inventory", "catalog"),
    ("order", "inventory"), ("fulfillment", "inventory"),
    ("order", "launch"), ("order", "payment"), ("order", "fulfillment"),
    ("identity", "order"),
}
POD_KINDS = ("Deployment", "StatefulSet", "Job")


def load(path) -> list[dict]:
    with open(path) as f:
        return [json.loads(line) for line in f if line.strip()]


def by_kind(docs, kind) -> list[dict]:
    return [d for d in docs if d.get("kind") == kind]


def meta_name(doc) -> str:
    return doc["metadata"]["name"]


def pod_spec(doc) -> dict:
    return doc["spec"]["template"]["spec"]


def containers(doc) -> list[dict]:
    spec = pod_spec(doc)
    return spec.get("initContainers", []) + spec.get("containers", [])


def deployments(docs) -> dict:
    return {meta_name(d): d for d in by_kind(docs, "Deployment")}


def assert_each_service_has_api_and_worker(docs, profile):
    have = set(deployments(docs))
    want = {f"{s}-{c}" for s in SERVICES for c in ("api", "worker")}
    assert want <= have, f"missing Deployments: {sorted(want - have)}"


def assert_env_from_own_secret_only(docs, profile):
    for d in by_kind(docs, "Deployment"):
        svc = d["metadata"].get("labels", {}).get(NAME)
        if svc not in SERVICES:
            continue
        others = {f"{s}-env" for s in SERVICES if s != svc}
        for vol in pod_spec(d).get("volumes", []):
            assert vol.get("secret", {}).get("secretName") not in others, f"{meta_name(d)} mounts another service's secret"
        for c in containers(d):
            ef = c.get("envFrom", [])
            assert len(ef) == 1 and ef[0].get("secretRef", {}).get("name") == f"{svc}-env", \
                f"{meta_name(d)}/{c['name']}: envFrom must be exactly secretRef {svc}-env, got {ef}"
            for e in c.get("env", []):
                ref = e.get("valueFrom", {}).get("secretKeyRef", {}).get("name")
                assert ref not in others, f"{meta_name(d)}/{c['name']}: env {e['name']} reads {ref}"


def assert_probes(docs, profile):
    for d in by_kind(docs, "Deployment"):
        comp = d["metadata"].get("labels", {}).get(COMPONENT)
        if comp not in ("api", "worker"):
            continue
        for c in pod_spec(d)["containers"]:
            where = f"{meta_name(d)}/{c['name']}"
            live = c.get("livenessProbe", {}).get("httpGet", {}).get("path")
            assert live == "/healthz", f"{where}: liveness {live}"
            ready = c.get("readinessProbe", {}).get("httpGet", {}).get("path")
            assert ready == ("/readyz" if comp == "api" else None), f"{where}: readiness {ready}"


def _sized(r) -> bool:
    return bool(r.get("requests", {}).get("cpu") and r.get("requests", {}).get("memory") and r.get("limits", {}).get("memory"))


def assert_resources_set(docs, profile):
    for kind in POD_KINDS:
        for d in by_kind(docs, kind):
            for c in containers(d):
                assert _sized(c.get("resources", {})),f"{kind}/{meta_name(d)}/{c['name']}: needs requests cpu+memory and limits memory"
    for d in by_kind(docs, "Cluster"):  # CNPG: the operator builds the pod from spec.resources
        assert _sized(d["spec"].get("resources", {})), f"Cluster/{meta_name(d)}: needs requests cpu+memory and limits memory"
    for d in by_kind(docs, "Pooler"):
        for c in d["spec"].get("template", {}).get("spec", {}).get("containers", []):
            assert _sized(c.get("resources", {})), f"Pooler/{meta_name(d)}/{c['name']}: needs requests cpu+memory and limits memory"


def _selector_name(selector) -> str:
    name = selector.get("matchLabels", {}).get(NAME)
    assert name, f"selector without {NAME}: {selector}"
    return name


def _grants(rule, number, named) -> bool:
    """True if the rule opens a port: no ports, a protocol-only entry, the number, its named port, or a range covering it."""
    for p in rule.get("ports") or [{}]:
        port = p.get("port")
        if port is None or port == named or str(port) == str(number):
            return True
        if isinstance(port, int) and port <= number <= p.get("endPort", port):
            return True
    return False


def _grants_8081(rule) -> bool:
    return _grants(rule, 8081, "grpc")


def assert_grpc_edges(docs, profile):
    policies = by_kind(docs, "NetworkPolicy")
    deny = [p for p in policies if meta_name(p) == "default-deny-ingress"]
    assert deny and deny[0]["spec"]["podSelector"] == {} and "ingress" not in deny[0]["spec"], "default-deny-ingress missing or not deny-all"
    edges = set()
    for p in policies:
        for rule in p["spec"].get("ingress", []):
            if not _grants_8081(rule):
                continue
            where = f"NetworkPolicy/{meta_name(p)}"
            to = _selector_name(p["spec"]["podSelector"])
            sources = rule.get("from") or []
            assert sources, f"{where}: rule opens 8081 to every source"
            for f in sources:
                assert set(f) == {"podSelector"}, f"{where}: 8081 source must be a bare podSelector, got {sorted(f)}"
                edges.add((_selector_name(f["podSelector"]), to))
    assert edges == GRPC_EDGES, f"gRPC edges differ: extra {sorted(edges - GRPC_EDGES)}, missing {sorted(GRPC_EDGES - edges)}"


DB_SERVICES = [s for s in SERVICES if s != "gateway"]
REDIS_SERVICES = [s for s in SERVICES if s != "payment"]
CLUSTER = "bloom-pg"
POOL_BUDGET = {"launch": 40, "order": 40}  # every other database service: 15 (HLD-ADR-004)


def _cluster(docs) -> dict:
    clusters = [c for c in by_kind(docs, "Cluster") if meta_name(c) == CLUSTER]
    assert len(clusters) == 1, f"want exactly one Cluster {CLUSTER}, got {len(clusters)}"
    return clusters[0]


def assert_databases_and_roles(docs, profile):
    dbs = {d["spec"]["name"]: d for d in by_kind(docs, "Database")}
    assert set(dbs) == {f"bloom_{s}" for s in DB_SERVICES}, f"Databases differ: {sorted(dbs)}"
    for s in DB_SERVICES:
        spec = dbs[f"bloom_{s}"]["spec"]
        assert spec["owner"] == s, f"Database bloom_{s}: owner {spec['owner']!r}, want {s}"
        assert spec["cluster"]["name"] == CLUSTER, f"Database bloom_{s}: wrong cluster"
    roles = {r["name"]: r for r in _cluster(docs)["spec"]["managed"]["roles"]}
    assert set(roles) == set(DB_SERVICES) | {"inventory_app"}, f"managed roles differ: {sorted(roles)}"
    for name, r in roles.items():
        want = "pg-role-" + name.replace("_", "-")  # Secret names cannot hold underscores
        assert r.get("passwordSecret", {}).get("name") == want, f"role {name}: passwordSecret {r.get('passwordSecret')}, want {want}"


def assert_pooler_budgets(docs, profile):
    poolers = {meta_name(p): p for p in by_kind(docs, "Pooler")}
    assert set(poolers) == {f"pg-pooler-{s}" for s in DB_SERVICES}, f"Poolers differ: {sorted(poolers)}"
    total = 0
    for s in DB_SERVICES:
        spec = poolers[f"pg-pooler-{s}"]["spec"]
        assert spec["type"] == "rw" and spec["cluster"]["name"] == CLUSTER, f"pg-pooler-{s}: not rw on {CLUSTER}"
        assert spec["pgbouncer"]["poolMode"] == "transaction", f"pg-pooler-{s}: poolMode {spec['pgbouncer']['poolMode']}"
        params = spec["pgbouncer"].get("parameters", {})
        want = POOL_BUDGET.get(s, 15)
        assert params.get("default_pool_size") == str(want), f"pg-pooler-{s}: default_pool_size {params.get('default_pool_size')!r}, want {str(want)!r}"
        assert params.get("max_prepared_statements") == "100", f"pg-pooler-{s}: max_prepared_statements {params.get('max_prepared_statements')!r}"
        total += want
    limit = int(_cluster(docs)["spec"]["postgresql"]["parameters"]["max_connections"])
    assert total <= limit - 20, f"pool budgets sum {total} > max_connections {limit} - 20"


def assert_app_pool_matches_pooler(docs, profile):
    """The app's Maximum Pool Size (src/<Service>/.env.example) equals its Pooler's default_pool_size (HLD-ADR-004)."""
    for p in by_kind(docs, "Pooler"):
        svc = meta_name(p).removeprefix("pg-pooler-")
        path = HERE.parent.parent / "src" / svc.capitalize() / ".env.example"
        found = re.findall(rf"^{svc.capitalize()}__Database=.*?Maximum Pool Size=(\w+)", path.read_text(), re.M)
        want = p["spec"]["pgbouncer"]["parameters"]["default_pool_size"]
        assert found == [want], f"{path.relative_to(HERE.parent.parent)}: Maximum Pool Size {found}, want {want} (pg-pooler-{svc} default_pool_size)"


def assert_redis_set(docs, profile):
    sets = {meta_name(d): d for d in by_kind(docs, "StatefulSet") if meta_name(d).endswith("-redis")}
    assert set(sets) == {f"{s}-redis" for s in REDIS_SERVICES}, f"Redis StatefulSets differ: {sorted(sets)}"
    args = " ".join(containers(sets["launch-redis"])[0].get("args", []))
    for flag in ("--appendonly yes", "--appendfsync everysec"):
        assert flag in args, f"launch-redis args lack {flag!r}: {args!r}"


def _selects(selector, labels) -> bool:
    ok = all(labels.get(k) == v for k, v in selector.get("matchLabels", {}).items())
    for e in selector.get("matchExpressions", []):
        have, vals = labels.get(e["key"]), e.get("values", [])
        ok = ok and {"In": have in vals, "NotIn": have not in vals, "Exists": e["key"] in labels, "DoesNotExist": e["key"] not in labels}[e["operator"]]
    return ok


def assert_redis_isolated(docs, profile):
    policies = by_kind(docs, "NetworkPolicy")
    sets = {meta_name(d): d for d in by_kind(docs, "StatefulSet")}
    for svc in REDIS_SERVICES:
        name = f"{svc}-redis"
        assert name in sets, f"StatefulSet {name} missing"
        rs = sets[name]
        allowed = {svc, name, f"{name}-sentinel"}  # R3: its own service's pods, its replicas and sentinels
        labels = rs["spec"]["template"]["metadata"]["labels"]
        reached = False
        for p in policies:
            if not _selects(p["spec"]["podSelector"], labels):
                continue
            for rule in p["spec"].get("ingress", []):
                if not _grants(rule, 6379, "redis"):
                    continue
                where = f"NetworkPolicy/{meta_name(p)} -> {name}"
                sources = rule.get("from") or []
                assert sources, f"{where}: rule opens 6379 to every source"
                for f in sources:
                    sel = f.get("podSelector", {})
                    assert set(f) == {"podSelector"} and not sel.get("matchExpressions") and sel.get("matchLabels", {}).get(NAME) in allowed, \
                        f"{where}: source {f} is not a podSelector on one of {sorted(allowed)}"
                    reached = reached or sel["matchLabels"][NAME] == svc
        assert reached, f"{name}: no NetworkPolicy lets service {svc} reach 6379"


def assert_rabbitmq_peer_discovery_enabled(docs, profile):
    """The image ships rabbitmq_peer_discovery_k8s disabled: a config that selects it needs it in the mounted enabled_plugins."""
    (sts,) = [d for d in by_kind(docs, "StatefulSet") if meta_name(d) == "rabbitmq"]
    maps = {meta_name(c): c.get("data", {}) for c in by_kind(docs, "ConfigMap")}
    vols = {v["name"]: v["configMap"]["name"] for v in pod_spec(sts).get("volumes", []) if "configMap" in v}
    files = {m["mountPath"]: maps.get(vols[m["name"]], {}).get(m["subPath"], "")
             for c in containers(sts) for m in c.get("volumeMounts", []) if m["name"] in vols and m.get("subPath")}
    conf = " ".join(t for path, t in files.items() if path.startswith("/etc/rabbitmq/conf.d/"))
    if re.search(r"peer_discovery_backend\s*=\s*rabbit_peer_discovery_k8s", conf):
        plugins = files.get("/etc/rabbitmq/enabled_plugins", "")
        assert "rabbitmq_peer_discovery_k8s" in plugins, f"k8s peer discovery is configured but enabled_plugins is {plugins!r}"


def assert_pooler_policies_use_operator_labels(docs, profile):
    """CNPG guarantees cnpg.io/poolerName and cnpg.io/podRole on Pooler pods; the template labels are for humans only."""
    policies = by_kind(docs, "NetworkPolicy")
    for p in by_kind(docs, "Pooler"):
        want = {"cnpg.io/poolerName": meta_name(p)}
        assert any(n["spec"]["podSelector"].get("matchLabels") == want for n in policies), f"no NetworkPolicy selects Pooler {meta_name(p)} by {want}"
    (pg,) = [n for n in policies if meta_name(n) == CLUSTER]
    sources = [f["podSelector"].get("matchLabels") for r in pg["spec"]["ingress"] for f in r.get("from", []) if "podSelector" in f]
    assert {"cnpg.io/podRole": "pooler"} in sources, f"{CLUSTER} policy does not admit poolers by cnpg.io/podRole=pooler: {sources}"


def assert_migrate_direct(docs, profile):
    jobs = [j for j in by_kind(docs, "Job") if meta_name(j) == "migrate"]
    assert len(jobs) == 1, f"want exactly one Job migrate, got {len(jobs)}"
    (c,) = containers(jobs[0])
    assert c.get("envFrom") == [{"secretRef": {"name": "migrate-credentials"}}], f"envFrom must be only migrate-credentials, got {c.get('envFrom')}"
    host = {e["name"]: e.get("value") for e in c.get("env", [])}.get("PG_HOST")
    assert host == f"{CLUSTER}-rw", f"PG_HOST {host!r}, want {CLUSTER}-rw (direct, not a Pooler)"
    assert "pg-pooler-" not in json.dumps(jobs[0]), "migrate Job references a pg-pooler"


CLUSTER_SCOPED = {"Namespace", "ClusterRole", "ClusterRoleBinding", "CustomResourceDefinition", "IngressClass", "StorageClass", "PersistentVolume", "PriorityClass"}


def assert_namespace_bloom(docs, profile):
    for d in docs:
        if d["kind"] not in CLUSTER_SCOPED:
            ns = d["metadata"].get("namespace")
            assert ns == "bloom", f"{d['kind']}/{meta_name(d)}: namespace {ns!r}, want 'bloom'"


def assert_ingress_host(docs, profile):
    site = dict(line.split("=", 1) for line in (HERE / "overlays" / profile / "site.env").read_text().splitlines() if "=" in line)
    host = site["API_HOST"]
    ingresses = by_kind(docs, "Ingress")
    assert ingresses, "no Ingress"
    for ing in ingresses:
        hosts = [r.get("host") for r in ing["spec"]["rules"]] + [h for t in ing["spec"].get("tls", []) for h in t["hosts"]]
        assert hosts and set(hosts) == {host}, f"{meta_name(ing)}: hosts {hosts}, want {host}"


OBSERVABILITY = ["otel-collector", "prometheus", "tempo", "loki", "grafana"]


def assert_observability_present(docs, profile):
    workloads = {meta_name(d): d for d in by_kind(docs, "Deployment") + by_kind(docs, "StatefulSet")}
    missing = [n for n in OBSERVABILITY if n not in workloads]
    assert not missing, f"observability workloads missing: {missing}"
    maps = {meta_name(c): c.get("data", {}) for c in by_kind(docs, "ConfigMap")}
    mounted = [maps.get(v["configMap"]["name"], {}) for v in pod_spec(workloads["otel-collector"]).get("volumes", []) if "configMap" in v]
    assert any("add_metric_suffixes: false" in t for m in mounted for t in m.values()), "collector config lacks add_metric_suffixes: false (R10)"
    # Spec 6.3: Grafana is reached by port-forward only.
    for s in by_kind(docs, "Service"):
        if s["spec"].get("selector", {}).get(NAME) == "grafana":
            assert s["spec"].get("type", "ClusterIP") == "ClusterIP", f"Service/{meta_name(s)}: Grafana must not leave the cluster"
    for ing in by_kind(docs, "Ingress"):
        assert "grafana" not in json.dumps(ing["spec"]), f"Ingress/{meta_name(ing)} routes to Grafana"


def assert_scaledobjects(docs, profile):
    """Profile ha only: single drops the ScaledObjects (Task 6)."""
    if profile != "ha":
        return
    workers = {meta_name(d) for d in by_kind(docs, "Deployment") if d["metadata"].get("labels", {}).get(COMPONENT) == "worker"}
    scaled = by_kind(docs, "ScaledObject")
    assert scaled, "no ScaledObjects"
    for so in scaled:
        where = f"ScaledObject/{meta_name(so)}"
        target = so["spec"]["scaleTargetRef"]["name"]
        assert target in workers and re.fullmatch(r"[a-z]+-worker", target), f"{where}: target {target!r} is not a <svc>-worker Deployment"
        assert so["spec"].get("minReplicaCount", 0) >= 1, f"{where}: minReplicaCount < 1 or omitted (KEDA defaults to 0; workers run the outbox relay)"
        triggers = so["spec"].get("triggers", [])
        assert triggers, f"{where}: no triggers"
        for t in triggers:
            if t["type"] == "rabbitmq":
                assert t.get("authenticationRef", {}).get("name") == "keda-rabbitmq", f"{where}: trigger {t['metadata'].get('queueName')} lacks authenticationRef keda-rabbitmq"


ASSERTIONS = [
    assert_each_service_has_api_and_worker,
    assert_env_from_own_secret_only,
    assert_probes,
    assert_resources_set,
    assert_grpc_edges,
    assert_namespace_bloom,
    assert_ingress_host,
    assert_databases_and_roles,
    assert_pooler_budgets,
    assert_app_pool_matches_pooler,
    assert_redis_set,
    assert_redis_isolated,
    assert_rabbitmq_peer_discovery_enabled,
    assert_pooler_policies_use_operator_labels,
    assert_observability_present,
    assert_scaledobjects,
]
# The migrate/ render is its own kustomization (a Job's pod template is immutable), run as profile "migrate".
MIGRATE_ASSERTIONS = [assert_migrate_direct, assert_resources_set, assert_namespace_bloom]


def main(profile, path) -> int:
    docs = load(path)
    failed = 0
    for check in MIGRATE_ASSERTIONS if profile == "migrate" else ASSERTIONS:
        try:
            check(docs, profile)
            print(f"ok   {profile}: {check.__name__}")
        except AssertionError as e:
            failed += 1
            print(f"FAIL {profile}: {check.__name__}: {e}")
    return 1 if failed else 0


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: test_manifests.py <profile> <render.jsonl>")
    sys.exit(main(sys.argv[1], sys.argv[2]))
