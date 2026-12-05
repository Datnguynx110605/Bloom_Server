"""Assertions over a rendered overlay: python3 -I test_manifests.py <profile> <render.jsonl>.

Stdlib only. One function per assertion, each `(docs, profile)`; main() runs them all.
New assertions go into ASSERTIONS. Not a unittest module:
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
# Most pods that can open client connections to one Pooler at full ha scale-out: launch 6 API (HPA max) + 4 workers (KEDA max), the others 1 API + 4 workers.
MAX_CLIENT_PODS = {"launch": 10}  # every other database service: 5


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
        clients = want * MAX_CLIENT_PODS.get(s, 5)  # each pod's Npgsql pool is at most the budget
        assert int(params.get("max_client_conn", 0)) >= clients, f"pg-pooler-{s}: max_client_conn {params.get('max_client_conn')!r} below {clients} (pool {want} x {MAX_CLIENT_PODS.get(s, 5)} pods; pgbouncer defaults to 100)"
        total += want * spec.get("instances", 1)  # every Pooler instance opens its own default_pool_size server connections
    limit = int(_cluster(docs)["spec"]["postgresql"]["parameters"]["max_connections"])
    assert total <= limit - 20, f"pool budgets (pool size x instances) sum {total} > max_connections {limit} - 20"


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
        allowed = {svc, name, f"{name}-sentinel"}  # its own service's pods, its replicas and sentinels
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


SOLVER_LABEL = {"acme.cert-manager.io/http01-solver": "true"}  # cert-manager v1.21 solver pods; they listen on 8089


def assert_acme_solver_reachable(docs, profile):
    """Let's Encrypt HTTP-01 needs ingress-nginx to reach the solver pod in this namespace through default-deny."""
    ingress_nginx = {"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "ingress-nginx"}}}
    ok = [p for p in by_kind(docs, "NetworkPolicy") for r in p["spec"].get("ingress", [])
          if p["spec"]["podSelector"] == {"matchLabels": SOLVER_LABEL} and r.get("from") == [ingress_nginx]
          and [(x.get("protocol", "TCP"), x.get("port")) for x in r.get("ports", [])] == [("TCP", 8089)]]
    assert ok, f"no NetworkPolicy admits ingress-nginx to the HTTP-01 solver pods {SOLVER_LABEL} on TCP 8089"


OBSERVABILITY = ["otel-collector", "prometheus", "tempo", "loki", "grafana"]


def assert_observability_present(docs, profile):
    workloads = {meta_name(d): d for d in by_kind(docs, "Deployment") + by_kind(docs, "StatefulSet")}
    missing = [n for n in OBSERVABILITY if n not in workloads]
    assert not missing, f"observability workloads missing: {missing}"
    maps = {meta_name(c): c.get("data", {}) for c in by_kind(docs, "ConfigMap")}
    mounted = [maps.get(v["configMap"]["name"], {}) for v in pod_spec(workloads["otel-collector"]).get("volumes", []) if "configMap" in v]
    assert any("add_metric_suffixes: false" in t for m in mounted for t in m.values()), "collector config lacks add_metric_suffixes: false (Prometheus names equal 00-reliability section 12)"
    # Spec 6.3: Grafana is reached by port-forward only.
    for s in by_kind(docs, "Service"):
        if s["spec"].get("selector", {}).get(NAME) == "grafana":
            assert s["spec"].get("type", "ClusterIP") == "ClusterIP", f"Service/{meta_name(s)}: Grafana must not leave the cluster"
    for ing in by_kind(docs, "Ingress"):
        assert "grafana" not in json.dumps(ing["spec"]), f"Ingress/{meta_name(ing)} routes to Grafana"


def assert_scaledobjects(docs, profile):
    """ha scales workers with KEDA; single renders none (spec 6.7)."""
    workers = {meta_name(d): d for d in by_kind(docs, "Deployment") if d["metadata"].get("labels", {}).get(COMPONENT) == "worker"}
    scaled = by_kind(docs, "ScaledObject")
    assert scaled or profile == "single", "no ScaledObjects"
    for so in scaled:
        where = f"ScaledObject/{meta_name(so)}"
        target = so["spec"]["scaleTargetRef"]["name"]
        assert target in workers and re.fullmatch(r"[a-z]+-worker", target), f"{where}: target {target!r} is not a <svc>-worker Deployment"
        assert so["spec"].get("minReplicaCount", 0) >= 1, f"{where}: minReplicaCount < 1 or omitted (KEDA defaults to 0; workers run the outbox relay)"
        assert "replicas" not in workers[target]["spec"], f"{where}: Deployment/{target} sets spec.replicas (KEDA owns it; a deploy would reset the scale-out)"
        triggers = so["spec"].get("triggers", [])
        assert triggers, f"{where}: no triggers"
        for t in triggers:
            if t["type"] == "rabbitmq":
                assert t.get("authenticationRef", {}).get("name") == "keda-rabbitmq", f"{where}: trigger {t['metadata'].get('queueName')} lacks authenticationRef keda-rabbitmq"


def _annotations(doc) -> dict:
    return doc["metadata"].get("annotations", {})


def _pod_annotations(doc) -> dict:
    return doc["spec"]["template"].get("metadata", {}).get("annotations", {})


def assert_single_trims(docs, profile):
    """Spec 6.7: one replica everywhere, no autoscalers, no Linkerd."""
    if profile != "single":
        return
    for kind in ("HorizontalPodAutoscaler", "ScaledObject"):
        assert not by_kind(docs, kind), f"single renders {kind}: {[meta_name(d) for d in by_kind(docs, kind)]}"
    assert "linkerd.io" not in json.dumps(docs), "single carries a Linkerd annotation or policy resource"
    for kind in ("Deployment", "StatefulSet"):
        for d in by_kind(docs, kind):
            assert d["spec"].get("replicas", 1) == 1, f"{kind}/{meta_name(d)}: replicas {d['spec']['replicas']}, want 1"
    assert _cluster(docs)["spec"]["instances"] == 1, "single: CNPG instances must be 1"
    for p in by_kind(docs, "Pooler"):
        assert p["spec"].get("instances", 1) == 1, f"Pooler/{meta_name(p)}: instances must be 1"


RETENTION = {"single": ("3d", "72h", "24h"), "ha": ("15d", "7d", "72h")}  # Prometheus, Loki, Tempo


def assert_retention(docs, profile):
    """Prometheus takes retention from an arg; Loki and Tempo expand an env var in their config (-config.expand-env), set per overlay."""
    sets = {meta_name(d): containers(d)[0] for d in by_kind(docs, "StatefulSet")}
    maps = {meta_name(c): c.get("data", {}) for c in by_kind(docs, "ConfigMap")}

    def env(name, var, cm, key, setting):
        assert "-config.expand-env=true" in sets[name].get("args", []), f"{name}: needs -config.expand-env=true"
        assert re.findall(rf"^\s*{setting}: (\S+)$", maps[cm][key], re.M) == ["${" + var + "}"], f"{cm}: {setting} must be ${{{var}}}"
        return [e["value"] for e in sets[name].get("env", []) if e["name"] == var]

    got = (
        [a.split("=", 1)[1] for a in sets["prometheus"].get("args", []) if a.startswith("--storage.tsdb.retention.time=")],
        env("loki", "LOKI_RETENTION_PERIOD", "loki-config", "loki.yaml", "retention_period"),
        env("tempo", "TEMPO_BLOCK_RETENTION", "tempo-config", "tempo.yaml", "block_retention"),
    )
    assert got == tuple([v] for v in RETENTION[profile]), f"{profile}: retention (prometheus, loki, tempo) is {got}, want {RETENTION[profile]}"


def _mib(q) -> float:
    m = re.fullmatch(r"(\d+(?:\.\d+)?)(Ki|Mi|Gi)?", str(q))
    assert m, f"unsupported quantity {q!r}"
    return float(m[1]) * {"Ki": 1 / 1024, None: 1 / 1048576, "Mi": 1, "Gi": 1024}[m[2]]


PROXY_CPU, PROXY_MEMORY = "config.linkerd.io/proxy-cpu-request", "config.linkerd.io/proxy-memory-request"
# (requests, limits) caps in GiB, spec 6.7 / 6.8. Linkerd proxies count at their memory request (they have no limit); cluster add-ons are not in the render.
MEMORY_GIB = {"single": (12, 14), "ha": (17, None)}


def _pod_memory(docs) -> tuple[float, float]:
    """Sum of memory (requests, limits) in MiB over every pod the render creates. An HPA-managed Deployment counts at its minReplicas."""
    hpa_min = {h["spec"]["scaleTargetRef"]["name"]: h["spec"].get("minReplicas", 1) for h in by_kind(docs, "HorizontalPodAutoscaler")}
    req = lim = 0.0

    def add(count, cs, proxy="0"):
        nonlocal req, lim
        req += count * (sum(_mib(c["resources"]["requests"]["memory"]) for c in cs) + _mib(proxy))
        lim += count * sum(_mib(c["resources"]["limits"]["memory"]) for c in cs)

    for kind in ("Deployment", "StatefulSet"):
        for d in by_kind(docs, kind):
            add(d["spec"].get("replicas", hpa_min.get(meta_name(d), 1)), pod_spec(d)["containers"], _pod_annotations(d).get(PROXY_MEMORY, "0"))
    for d in by_kind(docs, "Cluster"):
        add(d["spec"]["instances"], [{"resources": d["spec"]["resources"]}])
    for d in by_kind(docs, "Pooler"):
        add(d["spec"].get("instances", 1), d["spec"]["template"]["spec"]["containers"])
    return req, lim


def assert_memory_budget(docs, profile):
    req, lim = _pod_memory(docs)
    max_req, max_lim = MEMORY_GIB[profile]
    assert req <= max_req * 1024, f"{profile}: memory requests {req / 1024:.2f} GiB > {max_req} GiB"
    assert max_lim is None or lim <= max_lim * 1024, f"{profile}: memory limits {lim / 1024:.2f} GiB > {max_lim} GiB"


SENTINEL_ENV = {"gateway": "Gateway__Redis", "launch": "Launch__Redis"}


def assert_sentinel_env(docs, profile):
    """ha: the four gateway/launch Deployments reach Redis through Sentinel; no other workload overrides a __Redis setting. single: none."""
    for d in by_kind(docs, "Deployment"):
        svc = d["metadata"].get("labels", {}).get(NAME)
        for c in containers(d):
            redis = {e["name"]: e.get("value") for e in c.get("env", []) if e["name"].endswith("__Redis")}
            want = {SENTINEL_ENV[svc]: f"{svc}-redis-sentinel:26379,serviceName={svc}-redis"} if profile == "ha" and svc in SENTINEL_ENV else {}
            assert redis == want, f"Deployment/{meta_name(d)}: __Redis env {redis}, want {want}"


def _sentinel_policy_ok(docs, svc) -> bool:
    labels = {NAME: f"{svc}-redis-sentinel"}
    for p in by_kind(docs, "NetworkPolicy"):
        for rule in p["spec"].get("ingress", []):
            if _selects(p["spec"]["podSelector"], labels) and [x.get("port") for x in rule.get("ports", [])] == [26379]:
                srcs = [f["podSelector"]["matchLabels"][NAME] for f in rule.get("from", []) if set(f) == {"podSelector"}]
                # the service's pods, its Sentinels, and its Redis pods (redis-start.sh asks Sentinel for the primary)
                if sorted(srcs) == sorted([svc, f"{svc}-redis-sentinel", f"{svc}-redis"]) and len(srcs) == len(rule["from"]):
                    return True
    return False


def assert_ha_topology(docs, profile):
    """HLD 9.5 as approved (spec 6.8). Profile ha only."""
    if profile != "ha":
        return
    sets = {meta_name(d): d for d in by_kind(docs, "StatefulSet")}
    assert _cluster(docs)["spec"]["instances"] == 2, "ha: CNPG instances must be 2 (primary + 1 replica)"
    assert sets["rabbitmq"]["spec"]["replicas"] == 3, "ha: rabbitmq replicas must be 3"
    required = pod_spec(sets["rabbitmq"]).get("affinity", {}).get("podAntiAffinity", {}).get("requiredDuringSchedulingIgnoredDuringExecution", [])
    assert any(t.get("topologyKey") == "kubernetes.io/hostname" for t in required), "ha: rabbitmq needs required pod anti-affinity on kubernetes.io/hostname"
    scripts = [c["data"] for c in by_kind(docs, "ConfigMap") if meta_name(c) == "redis-ha-scripts"]
    assert scripts, "ha: ConfigMap redis-ha-scripts missing"
    sentinel_sh, redis_sh = scripts[0].get("sentinel-start.sh", ""), scripts[0].get("redis-start.sh", "")
    assert re.search(r"sentinel monitor \S+ \S+ 6379 2$", sentinel_sh, re.M), "ha: sentinel script must monitor with quorum 2"
    # IPs change at every restart: Sentinel must announce its stable DNS name and Redis replicas theirs.
    assert re.search(r"^sentinel resolve-hostnames yes$", sentinel_sh, re.M) and re.search(r"^sentinel announce-hostnames yes$", sentinel_sh, re.M), "ha: sentinel script must set resolve-hostnames and announce-hostnames yes"
    assert re.search(r"^sentinel announce-ip \$self$", sentinel_sh, re.M) and "-sentinel-nodes." in sentinel_sh, "ha: sentinel script must announce its per-pod DNS name"
    assert "--replica-announce-ip" in redis_sh, "ha: redis-start.sh must announce the replica's DNS name (--replica-announce-ip)"
    svcs = {meta_name(s) for s in by_kind(docs, "Service")}
    for svc in ("gateway", "launch"):
        assert sets[f"{svc}-redis"]["spec"]["replicas"] == 2, f"ha: {svc}-redis replicas must be 2 (primary + replica)"
        assert sets[f"{svc}-redis"]["spec"]["serviceName"] in svcs, f"ha: {svc}-redis serviceName names no Service (per-pod DNS needs a headless one)"
        assert sets[f"{svc}-redis-sentinel"]["spec"]["replicas"] == 3, f"ha: {svc}-redis-sentinel replicas must be 3"
        assert f"{svc}-redis-sentinel" in svcs, f"ha: Service {svc}-redis-sentinel missing"
        assert sets[f"{svc}-redis-sentinel"]["spec"]["serviceName"] in svcs, f"ha: {svc}-redis-sentinel serviceName names no Service (per-pod DNS needs a headless one)"
        assert _sentinel_policy_ok(docs, svc), f"ha: no NetworkPolicy admits only {svc} pods and its sentinels to {svc}-redis-sentinel:26379"
    hpas = {meta_name(h): h for h in by_kind(docs, "HorizontalPodAutoscaler")}
    assert set(hpas) == {"gateway-api", "launch-api"}, f"ha: HPAs {sorted(hpas)}, want gateway-api and launch-api"
    for name, h in hpas.items():
        s = h["spec"]
        cpu = [m["resource"]["target"] for m in s.get("metrics", []) if m.get("type") == "Resource" and m["resource"]["name"] == "cpu"]
        assert s["scaleTargetRef"] == {"apiVersion": "apps/v1", "kind": "Deployment", "name": name}, f"HPA {name}: wrong scaleTargetRef"
        assert (s["minReplicas"], s["maxReplicas"]) == (2, 6), f"HPA {name}: min/max {s['minReplicas']}/{s['maxReplicas']}, want 2/6"
        assert cpu == [{"type": "Utilization", "averageUtilization": 70}], f"HPA {name}: want CPU 70% utilization, got {cpu}"
        dep = deployments(docs)[name]
        assert "replicas" not in dep["spec"], f"Deployment/{name}: spec.replicas must be omitted (the HPA owns it; a deploy would reset it)"
        anti = pod_spec(dep).get("affinity", {}).get("podAntiAffinity", {}).get("preferredDuringSchedulingIgnoredDuringExecution", [])
        assert any(t["podAffinityTerm"].get("topologyKey") == "kubernetes.io/hostname" for t in anti), f"Deployment/{name}: needs pod anti-affinity on kubernetes.io/hostname"
    (ns,) = by_kind(docs, "Namespace")
    assert _annotations(ns).get("linkerd.io/inject") == "enabled", "ha: namespace bloom must carry linkerd.io/inject: enabled"


MESH_DOMAIN = "bloom.serviceaccount.identity.linkerd.cluster.local"
MESH_PORT = 4143  # Linkerd's inbound proxy port: a meshed caller reaches a meshed pod here, not on 8080/8081


def _service_policies(docs) -> list[dict]:
    """NetworkPolicies that target service API pods: the ones Linkerd's allow rules must mirror."""
    return [p for p in by_kind(docs, "NetworkPolicy") if p["spec"]["podSelector"].get("matchLabels", {}).get(COMPONENT) == "api"]


def assert_linkerd_policies(docs, profile):
    """ha: one Server per service-pod NetworkPolicy, an AuthorizationPolicy on it, and identities equal to the policy's pod sources."""
    if profile != "ha":
        return
    servers = {meta_name(s): s for s in by_kind(docs, "Server")}
    authz = {a["spec"]["targetRef"]["name"]: a for a in by_kind(docs, "AuthorizationPolicy") if a["spec"]["targetRef"].get("kind") == "Server"}
    tls = {meta_name(m): m for m in by_kind(docs, "MeshTLSAuthentication")}
    net = {meta_name(n) for n in by_kind(docs, "NetworkAuthentication")}
    policies = _service_policies(docs)
    assert policies, "ha: no NetworkPolicy targets service API pods"
    assert len(servers) == len(policies), f"ha: {len(servers)} Servers for {len(policies)} NetworkPolicy targets"
    for p in policies:
        name = meta_name(p)
        (rule,) = p["spec"]["ingress"]
        app_ports = [x["port"] for x in rule.get("ports", []) if x["port"] != MESH_PORT]
        assert len(app_ports) == 1, f"NetworkPolicy {name}: want one application port, got {app_ports}"
        port = app_ports[0]
        assert name in servers, f"ha: no Server {name} for NetworkPolicy {name}"
        server = servers[name]["spec"]
        assert server["podSelector"] == p["spec"]["podSelector"] and server["port"] == port, f"Server {name}: selector/port differ from NetworkPolicy {name}"
        assert name in authz, f"ha: no AuthorizationPolicy targets Server {name}"
        refs = authz[name]["spec"]["requiredAuthenticationRefs"]
        pods = [f["podSelector"]["matchLabels"][NAME] for f in rule["from"] if "podSelector" in f]
        if pods:
            assert [r["kind"] for r in refs] == ["MeshTLSAuthentication"] and refs[0]["name"] in tls, f"AuthorizationPolicy {name}: want one existing MeshTLSAuthentication, got {refs}"
            ids = set(tls[refs[0]["name"]]["spec"]["identities"])
            assert ids == {f"{s}.{MESH_DOMAIN}" for s in pods}, f"MeshTLSAuthentication {refs[0]['name']}: identities {sorted(ids)} differ from NetworkPolicy {name} sources {sorted(pods)}"
        else:  # a source outside the mesh (ingress-nginx): only an address match is possible; the NetworkPolicy still pins the namespace
            assert [r["kind"] for r in refs] == ["NetworkAuthentication"] and refs[0]["name"] in net, f"AuthorizationPolicy {name}: want an existing NetworkAuthentication, got {refs}"


def assert_linkerd_inbound_port(docs, profile):
    """ha: a NetworkPolicy rule that admits meshed pods to a meshed target must also open TCP 4143, with explicit ports."""
    if profile != "ha":
        return
    for p in _service_policies(docs):
        for rule in p["spec"]["ingress"]:
            if any("podSelector" in f for f in rule.get("from", [])):  # the unmeshed ingress controller arrives on 8080 directly
                ports = [(x.get("protocol", "TCP"), x.get("port")) for x in rule.get("ports", [])]
                assert ("TCP", MESH_PORT) in ports, f"NetworkPolicy/{meta_name(p)}: rule from meshed pods does not open TCP {MESH_PORT} (ports {ports})"


def assert_linkerd_scope(docs, profile):
    """ha: the mesh covers the service pods only (HLD-ADR-011); data tier and observability opt out of namespace-wide injection."""
    if profile != "ha":
        return
    for kind in ("Deployment", "StatefulSet"):
        for d in by_kind(docs, kind):
            service = d["spec"]["template"]["metadata"]["labels"].get(COMPONENT) in ("api", "worker")
            got, want = _pod_annotations(d).get("linkerd.io/inject"), (None if service else "disabled")
            assert got == want, f"{kind}/{meta_name(d)}: linkerd.io/inject {got!r}, want {want!r}"
            if service:  # without a CPU request on the proxy, the HPA's CPU utilisation is undefined ("missing request for cpu")
                missing = {PROXY_CPU, PROXY_MEMORY} - set(_pod_annotations(d))
                assert not missing, f"{kind}/{meta_name(d)}: meshed pod lacks {sorted(missing)}"
    for d in by_kind(docs, "Cluster"):
        got = d["spec"].get("inheritedMetadata", {}).get("annotations", {}).get("linkerd.io/inject")
        assert got == "disabled", f"Cluster/{meta_name(d)}: inheritedMetadata linkerd.io/inject {got!r}, want 'disabled'"
    for d in by_kind(docs, "Pooler"):
        got = d["spec"]["template"]["metadata"].get("annotations", {}).get("linkerd.io/inject")
        assert got == "disabled", f"Pooler/{meta_name(d)}: template linkerd.io/inject {got!r}, want 'disabled'"


def assert_migrate_unmeshed(docs, profile):
    """The Job runs in the injected namespace on ha: a Linkerd sidecar would keep it from completing."""
    (job,) = [j for j in by_kind(docs, "Job") if meta_name(j) == "migrate"]
    assert _pod_annotations(job).get("linkerd.io/inject") == "disabled", "Job migrate: pod template needs linkerd.io/inject: disabled"


def assert_issuer_solver_unmeshed(docs, rendered):
    """Bootstrap: on ha the namespace injects every pod; the ClusterIssuer's solver pods opt out (a sidecar there only adds a failure mode)."""
    (issuer,) = [d for d in by_kind(docs, "ClusterIssuer") if meta_name(d) == "letsencrypt"]
    for s in issuer["spec"]["acme"]["solvers"]:
        got = s["http01"]["ingress"].get("podTemplate", {}).get("metadata", {}).get("annotations", {}).get("linkerd.io/inject")
        assert got == "disabled", f"ClusterIssuer solver podTemplate linkerd.io/inject {got!r}, want 'disabled'"


def plural(kind: str) -> str:
    low = kind.lower()
    return low[:-1] + "ies" if low.endswith("y") else low + ("es" if low.endswith("s") else "s")


# kubectl needs these beyond the rendered kinds: deploy-state, migrate failure logs.
CI_EXTRA_NEEDS = [("", "configmaps", {"get", "create", "patch"}), ("", "pods", {"get", "list"}), ("", "pods/log", {"get"}), ("batch", "jobs", {"get", "list", "watch", "delete"})]
CI_APPLY_VERBS = {"get", "list", "watch", "create", "update", "patch", "delete"}


def assert_ci_role_covers(docs, rendered):
    """docs = rendered bootstrap/, rendered = overlays and migrate/ together. Role ci-deployer must hold every verb needed
    on every namespaced kind they contain, plus what any rendered Role grants (Kubernetes' escalation check)."""
    role = next(d for d in by_kind(docs, "Role") if meta_name(d) == "ci-deployer")
    held = {}
    for rule in role["rules"]:
        for g in rule["apiGroups"]:
            for r in rule["resources"]:
                held.setdefault((g, r), set()).update(rule["verbs"])
    need = {(g, r): set(v) for g, r, v in CI_EXTRA_NEEDS}
    for d in rendered:
        if d["kind"] in CLUSTER_SCOPED:
            continue
        need.setdefault((d["apiVersion"].rpartition("/")[0], plural(d["kind"])), set()).update(CI_APPLY_VERBS)
        for rule in d.get("rules", []) if d["kind"] == "Role" else []:
            for g in rule["apiGroups"]:
                for r in rule["resources"]:
                    need.setdefault((g, r), set()).update(rule["verbs"])
    gaps = [f"{g or 'core'}/{r}: {sorted(v - held.get((g, r), set()))}" for (g, r), v in sorted(need.items()) if v - held.get((g, r), set())]
    assert not gaps, f"Role ci-deployer lacks: {'; '.join(gaps)}"


ASSERTIONS = [
    assert_each_service_has_api_and_worker,
    assert_env_from_own_secret_only,
    assert_probes,
    assert_resources_set,
    assert_grpc_edges,
    assert_namespace_bloom,
    assert_ingress_host,
    assert_acme_solver_reachable,
    assert_databases_and_roles,
    assert_pooler_budgets,
    assert_app_pool_matches_pooler,
    assert_redis_set,
    assert_redis_isolated,
    assert_rabbitmq_peer_discovery_enabled,
    assert_pooler_policies_use_operator_labels,
    assert_observability_present,
    assert_scaledobjects,
    assert_single_trims,
    assert_retention,
    assert_memory_budget,
    assert_sentinel_env,
    assert_ha_topology,
    assert_linkerd_policies,
    assert_linkerd_inbound_port,
    assert_linkerd_scope,
]
# The migrate/ render is its own kustomization (a Job's pod template is immutable), run as profile "migrate".
MIGRATE_ASSERTIONS = [assert_migrate_direct, assert_migrate_unmeshed, assert_resources_set, assert_namespace_bloom]


def main(profile, path, *rendered) -> int:
    docs = load(path)
    failed = 0
    # profile "bootstrap": `rendered` are the other render files (overlays, migrate) the CI Role has to cover.
    checks = {"migrate": MIGRATE_ASSERTIONS, "bootstrap": [assert_ci_role_covers, assert_issuer_solver_unmeshed]}.get(profile, ASSERTIONS)
    for check in checks:
        try:
            check(docs, [d for r in rendered for d in load(r)]) if profile == "bootstrap" else check(docs, profile)
            print(f"ok   {profile}: {check.__name__}")
        except AssertionError as e:
            failed += 1
            print(f"FAIL {profile}: {check.__name__}: {e}")
    return 1 if failed else 0


if __name__ == "__main__":
    if len(sys.argv) < 3:
        sys.exit("usage: test_manifests.py <profile> <render.jsonl> [other render.jsonl ...]")
    sys.exit(main(*sys.argv[1:]))
