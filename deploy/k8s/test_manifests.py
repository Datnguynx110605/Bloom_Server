"""Assertions over a rendered overlay: python3 -I test_manifests.py <profile> <render.jsonl>.

Stdlib only. One function per assertion, each `(docs, profile)`; main() runs them all.
Later tasks append assertions and add them to ASSERTIONS. Not a unittest module (R1):
`unittest discover` imports this file, so all work sits under __main__.
"""
from __future__ import annotations

import json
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


def assert_resources_set(docs, profile):
    for kind in POD_KINDS:
        for d in by_kind(docs, kind):
            for c in containers(d):
                r = c.get("resources", {})
                ok = r.get("requests", {}).get("cpu") and r.get("requests", {}).get("memory") and r.get("limits", {}).get("memory")
                assert ok, f"{kind}/{meta_name(d)}/{c['name']}: needs requests cpu+memory and limits memory"


def _selector_name(selector) -> str:
    name = selector.get("matchLabels", {}).get(NAME)
    assert name, f"selector without {NAME}: {selector}"
    return name


def _grants_8081(rule) -> bool:
    """True if the rule opens 8081: no ports, a protocol-only entry, 8081, the named port grpc, or a range covering it."""
    for p in rule.get("ports") or [{}]:
        port = p.get("port")
        if port is None or port == "grpc" or str(port) == "8081":
            return True
        if isinstance(port, int) and port <= 8081 <= p.get("endPort", port):
            return True
    return False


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


ASSERTIONS = [
    assert_each_service_has_api_and_worker,
    assert_env_from_own_secret_only,
    assert_probes,
    assert_resources_set,
    assert_grpc_edges,
    assert_namespace_bloom,
    assert_ingress_host,
]


def main(profile, path) -> int:
    docs = load(path)
    failed = 0
    for check in ASSERTIONS:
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
