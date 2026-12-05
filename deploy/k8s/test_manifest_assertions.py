"""Negative tests for the assertions in test_manifests.py: each bypass must fail with AssertionError."""
import copy
import json
import re
import unittest
from collections import defaultdict

import test_manifests as tm

NAME = tm.NAME


def pod(svc):
    return {"podSelector": {"matchLabels": {NAME: svc}}}


def policy(name, to, rules):
    return {"kind": "NetworkPolicy", "metadata": {"name": name},
            "spec": {"podSelector": {"matchLabels": {NAME: to}}, "ingress": rules}}


def valid_docs():
    by_callee = defaultdict(list)
    for frm, to in tm.GRPC_EDGES:
        by_callee[to].append(frm)
    docs = [{"kind": "NetworkPolicy", "metadata": {"name": "default-deny-ingress"}, "spec": {"podSelector": {}, "policyTypes": ["Ingress"]}}]
    docs += [policy(f"grpc-to-{to}", to, [{"from": [pod(f) for f in frms], "ports": [{"protocol": "TCP", "port": 8081}]}])
             for to, frms in by_callee.items()]
    return docs


class GrpcEdges(unittest.TestCase):
    def check(self, rule, to="identity"):
        tm.assert_grpc_edges(valid_docs() + [policy("extra", to, [rule])], "single")

    def test_valid_set_passes(self):
        tm.assert_grpc_edges(valid_docs(), "single")

    def test_other_port_with_namespace_selector_is_fine(self):
        self.check({"from": [{"namespaceSelector": {}}], "ports": [{"port": 8080}]})
        self.check({"from": [{"namespaceSelector": {}}], "ports": [{"port": "metrics"}]})

    def test_missing_deny_all_fails(self):
        with self.assertRaises(AssertionError):
            tm.assert_grpc_edges(valid_docs()[1:], "single")

    def test_bypasses_fail(self):
        allow_all = [pod("gateway")]
        for label, rule in {
            "no ports": {"from": allow_all},
            "empty ports": {"from": allow_all, "ports": []},
            "named grpc port": {"from": allow_all, "ports": [{"port": "grpc"}]},
            "string 8081": {"from": allow_all, "ports": [{"port": "8081"}]},
            "range covering 8081": {"from": allow_all, "ports": [{"port": 8000, "endPort": 9000}]},
            "extra pod edge": {"from": allow_all, "ports": [{"port": 8081}]},
            "namespace selector only": {"from": [{"namespaceSelector": {}}], "ports": [{"port": 8081}]},
            "ipBlock": {"from": [{"ipBlock": {"cidr": "10.0.0.0/8"}}], "ports": [{"port": 8081}]},
            "pod + namespace selector": {"from": [{**pod("order"), "namespaceSelector": {}}], "ports": [{"port": 8081}]},
            "empty from": {"from": [], "ports": [{"port": 8081}]},
            "no from": {"ports": [{"port": 8081}]},
            "no ports and no from": {},
        }.items():
            with self.subTest(label), self.assertRaises(AssertionError):
                self.check(rule)

    def test_range_not_covering_8081_is_fine(self):
        self.check({"from": [pod("gateway")], "ports": [{"port": 8082, "endPort": 9000}]})


class AcmeSolver(unittest.TestCase):
    """default-deny would stop ingress-nginx reaching cert-manager's HTTP-01 solver pods, so no certificate would ever issue."""
    LABEL = {"acme.cert-manager.io/http01-solver": "true"}
    INGRESS = {"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "ingress-nginx"}}}

    def docs(self, **over):
        rule = {"from": [self.INGRESS], "ports": [{"protocol": "TCP", "port": 8089}], **over}
        return [{"kind": "NetworkPolicy", "metadata": {"name": "acme-http01-solver"},
                 "spec": {"podSelector": {"matchLabels": self.LABEL}, "ingress": [rule]}}]

    def test_valid_passes(self):
        tm.assert_acme_solver_reachable(self.docs(), "single")

    def test_breaks_fail(self):
        other_ns = {"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "other"}}}
        for label, docs in {
            "no policy": [],
            "wrong port": self.docs(ports=[{"protocol": "TCP", "port": 8080}]),
            "wrong namespace": self.docs(**{"from": [other_ns]}),
            "any source": self.docs(**{"from": []}),
            "wrong pods": [{**self.docs()[0], "spec": {**self.docs()[0]["spec"], "podSelector": {}}}],
        }.items():
            with self.subTest(label), self.assertRaises(AssertionError):
                tm.assert_acme_solver_reachable(docs, "single")


class IssuerSolverUnmeshed(unittest.TestCase):
    """ha injects the whole namespace; a Linkerd sidecar on the short-lived solver pod is useless, so the issuer opts it out."""

    def issuer(self, annotations):
        pod_template = {"metadata": {"annotations": annotations}}
        return [{"kind": "ClusterIssuer", "metadata": {"name": "letsencrypt"},
                 "spec": {"acme": {"solvers": [{"http01": {"ingress": {"podTemplate": pod_template}}}]}}}]

    def test_valid_passes(self):
        tm.assert_issuer_solver_unmeshed(self.issuer(OFF), [])

    def test_missing_opt_out_fails(self):
        for annotations in ({}, {"linkerd.io/inject": "enabled"}):
            with self.subTest(annotations), self.assertRaises(AssertionError):
                tm.assert_issuer_solver_unmeshed(self.issuer(annotations), [])


class NamespaceBloom(unittest.TestCase):
    def test_passes(self):
        tm.assert_namespace_bloom([{"kind": "Namespace", "metadata": {"name": "bloom"}},
                                   {"kind": "ConfigMap", "metadata": {"name": "x", "namespace": "bloom"}}], "single")

    def test_missing_or_wrong_namespace_fails(self):
        for ns in ({}, {"namespace": "default"}):
            with self.subTest(ns), self.assertRaises(AssertionError):
                tm.assert_namespace_bloom([{"kind": "ConfigMap", "metadata": {"name": "x", **ns}}], "single")


SIZED = {"requests": {"cpu": "1m", "memory": "1Mi"}, "limits": {"memory": "1Mi"}}


def data_docs():
    """A minimal valid data tier: Cluster, Databases, Poolers, Redis sets + policies, migrate Job."""
    dbs = tm.DB_SERVICES
    docs = [{"kind": "Cluster", "metadata": {"name": "bloom-pg"}, "spec": {
        "resources": {"requests": {"cpu": "1", "memory": "1Gi"}, "limits": {"memory": "1Gi"}},
        "postgresql": {"parameters": {"max_connections": "200"}},
        "managed": {"roles": [{"name": r, "passwordSecret": {"name": "pg-role-" + r.replace("_", "-")}} for r in [*dbs, "inventory_app"]]}}}]
    for s in dbs:
        docs.append({"kind": "Database", "metadata": {"name": f"bloom-{s}"}, "spec": {"name": f"bloom_{s}", "owner": s, "cluster": {"name": "bloom-pg"}}})
        docs.append({"kind": "Pooler", "metadata": {"name": f"pg-pooler-{s}"}, "spec": {
            "type": "rw", "cluster": {"name": "bloom-pg"},
            "template": {"spec": {"containers": [{"name": "pgbouncer", "resources": {"requests": {"cpu": "1m", "memory": "1Mi"}, "limits": {"memory": "1Mi"}}}]}},
            "pgbouncer": {"poolMode": "transaction", "parameters": {"default_pool_size": str(tm.POOL_BUDGET.get(s, 15)), "max_prepared_statements": "100",
                                                                          "max_client_conn": str(tm.POOL_BUDGET.get(s, 15) * tm.MAX_CLIENT_PODS.get(s, 5))}}}})
    for s in tm.REDIS_SERVICES:
        name = f"{s}-redis"
        args = ["--appendonly", "yes", "--appendfsync", "everysec"] if s == "launch" else []
        docs.append({"kind": "StatefulSet", "metadata": {"name": name}, "spec": {"template": {
            "metadata": {"labels": {NAME: name}}, "spec": {"containers": [{"name": "redis", "args": args, "resources": SIZED}]}}}})
        docs.append(policy(f"{name}-ingress", name, [{"from": [pod(s)], "ports": [{"port": 6379}]}]))
    for s in dbs:
        docs.append({"kind": "NetworkPolicy", "metadata": {"name": f"pg-pooler-{s}"},
                     "spec": {"podSelector": {"matchLabels": {"cnpg.io/poolerName": f"pg-pooler-{s}"}}, "ingress": [{"from": [pod(s)], "ports": [{"port": 5432}]}]}})
    docs.append({"kind": "NetworkPolicy", "metadata": {"name": "bloom-pg"}, "spec": {
        "podSelector": {"matchLabels": {"cnpg.io/cluster": "bloom-pg"}},
        "ingress": [{"from": [{"podSelector": {"matchLabels": {"cnpg.io/podRole": "pooler"}}}], "ports": [{"port": 5432}]}]}})
    docs.append({"kind": "ConfigMap", "metadata": {"name": "rabbitmq-config"}, "data": {
        "20-bloom.conf": "cluster_formation.peer_discovery_backend = rabbit_peer_discovery_k8s\n",
        "enabled_plugins": "[rabbitmq_management,rabbitmq_peer_discovery_k8s].\n"}})
    docs.append({"kind": "StatefulSet", "metadata": {"name": "rabbitmq"}, "spec": {"template": {"metadata": {"labels": {}}, "spec": {
        "volumes": [{"name": "config", "configMap": {"name": "rabbitmq-config"}}],
        "containers": [{"name": "rabbitmq", "resources": SIZED, "volumeMounts": [
            {"name": "config", "mountPath": "/etc/rabbitmq/conf.d/20-bloom.conf", "subPath": "20-bloom.conf"},
            {"name": "config", "mountPath": "/etc/rabbitmq/enabled_plugins", "subPath": "enabled_plugins"}]}]}}}})
    docs.append({"kind": "Job", "metadata": {"name": "migrate"}, "spec": {"template": {"spec": {"containers": [{
        "name": "migrate", "resources": SIZED, "envFrom": [{"secretRef": {"name": "migrate-credentials"}}], "env": [{"name": "PG_HOST", "value": "bloom-pg-rw"}]}]}}}})
    return docs


class DataTier(unittest.TestCase):
    CHECKS = [tm.assert_databases_and_roles, tm.assert_pooler_budgets, tm.assert_app_pool_matches_pooler, tm.assert_redis_set, tm.assert_redis_isolated, tm.assert_rabbitmq_peer_discovery_enabled, tm.assert_pooler_policies_use_operator_labels, tm.assert_migrate_direct, tm.assert_resources_set]

    def broken(self, mutate):
        docs = copy.deepcopy(data_docs())
        mutate(docs)
        return docs

    def failing(self, mutate):
        docs = self.broken(mutate)
        return [c.__name__ for c in self.CHECKS if not self.passes(c, docs)]

    @staticmethod
    def passes(check, docs):
        try:
            check(docs, "single")
            return True
        except AssertionError:
            return False

    def test_valid_set_passes(self):
        for check in self.CHECKS:
            check(data_docs(), "single")

    def test_each_break_trips_its_assertion(self):
        def kind(docs, k, name=None):
            return next(d for d in docs if d["kind"] == k and (name is None or d["metadata"]["name"] == name))

        def drop(k, name):
            return lambda docs: docs.remove(kind(docs, k, name))

        def set_(k, name, path, value):
            def f(docs):
                node = kind(docs, k, name)
                for p in path[:-1]:
                    node = node[p]
                node[path[-1]] = value
            return f

        def allow(src):
            return lambda docs: docs.append(policy("extra", "launch-redis", [{"from": [src], "ports": [{"port": 6379}]}]))

        cases = {
            "database owner": (set_("Database", "bloom-catalog", ["spec", "owner"], "bloom"), "assert_databases_and_roles"),
            "database missing": (drop("Database", "bloom-order"), "assert_databases_and_roles"),
            "role secret": (set_("Cluster", "bloom-pg", ["spec", "managed", "roles", 0, "passwordSecret", "name"], "pg-role-x"), "assert_databases_and_roles"),
            "pool mode": (set_("Pooler", "pg-pooler-catalog", ["spec", "pgbouncer", "poolMode"], "session"), "assert_pooler_budgets"),
            "launch budget": (set_("Pooler", "pg-pooler-launch", ["spec", "pgbouncer", "parameters", "default_pool_size"], "15"), "assert_pooler_budgets"),
            "app pool differs from pooler": (set_("Pooler", "pg-pooler-catalog", ["spec", "pgbouncer", "parameters", "default_pool_size"], "20"), "assert_app_pool_matches_pooler"),
            "budget over max_connections": (set_("Cluster", "bloom-pg", ["spec", "postgresql", "parameters", "max_connections"], "100"), "assert_pooler_budgets"),
            "pooler missing": (drop("Pooler", "pg-pooler-order"), "assert_pooler_budgets"),
            "launch client limit below its 10 pods x 40": (set_("Pooler", "pg-pooler-launch", ["spec", "pgbouncer", "parameters", "max_client_conn"], "399"), "assert_pooler_budgets"),
            "client limit left at the pgbouncer default": (set_("Pooler", "pg-pooler-order", ["spec", "pgbouncer", "parameters"], {"default_pool_size": "40", "max_prepared_statements": "100"}), "assert_pooler_budgets"),
            "pooler instances multiply the budget": (set_("Pooler", "pg-pooler-launch", ["spec", "instances"], 2), "assert_pooler_budgets"),
            "pooler no resources": (set_("Pooler", "pg-pooler-order", ["spec", "template", "spec", "containers", 0, "resources"], {}), "assert_resources_set"),
            "cluster no resources": (set_("Cluster", "bloom-pg", ["spec", "resources"], {}), "assert_resources_set"),
            "redis for payment": (lambda docs: docs.append({"kind": "StatefulSet", "metadata": {"name": "payment-redis"}, "spec": {"template": {"metadata": {"labels": {}}, "spec": {"containers": []}}}}), "assert_redis_set"),
            "launch aof off": (set_("StatefulSet", "launch-redis", ["spec", "template", "spec", "containers", 0, "args"], []), "assert_redis_set"),
            "redis open to other service": (allow(pod("order")), "assert_redis_isolated"),
            "redis open to namespace": (allow({"namespaceSelector": {}}), "assert_redis_isolated"),
            "redis rule without ports": (lambda docs: docs.append(policy("extra", "launch-redis", [{"from": [pod("order")]}])), "assert_redis_isolated"),
            "redis policy removed": (drop("NetworkPolicy", "launch-redis-ingress"), "assert_redis_isolated"),
            "plugin missing from enabled_plugins": (set_("ConfigMap", "rabbitmq-config", ["data", "enabled_plugins"], "[rabbitmq_management].\n"), "assert_rabbitmq_peer_discovery_enabled"),
            "enabled_plugins not mounted": (set_("StatefulSet", "rabbitmq", ["spec", "template", "spec", "containers", 0, "volumeMounts"], [{"name": "config", "mountPath": "/etc/rabbitmq/conf.d/20-bloom.conf", "subPath": "20-bloom.conf"}]), "assert_rabbitmq_peer_discovery_enabled"),
            "pooler policy on template label": (set_("NetworkPolicy", "pg-pooler-order", ["spec", "podSelector", "matchLabels"], {NAME: "pg-pooler-order"}), "assert_pooler_policies_use_operator_labels"),
            "bloom-pg admits poolers by template label": (set_("NetworkPolicy", "bloom-pg", ["spec", "ingress", 0, "from", 0, "podSelector", "matchLabels"], {"app.kubernetes.io/component": "pooler"}), "assert_pooler_policies_use_operator_labels"),
            "migrate via pooler": (set_("Job", "migrate", ["spec", "template", "spec", "containers", 0, "env"], [{"name": "PG_HOST", "value": "pg-pooler-order"}]), "assert_migrate_direct"),
            "migrate extra envFrom": (set_("Job", "migrate", ["spec", "template", "spec", "containers", 0, "envFrom"], [{"secretRef": {"name": "migrate-credentials"}}, {"secretRef": {"name": "order-env"}}]), "assert_migrate_direct"),
        }
        for label, (mutate, expect) in cases.items():
            with self.subTest(label):
                self.assertIn(expect, self.failing(mutate))

    def test_redis_own_sentinel_and_replicas_are_allowed(self):
        docs = self.broken(lambda d: d.append(policy("sentinel", "launch-redis", [{"from": [pod("launch-redis-sentinel"), pod("launch-redis")], "ports": [{"port": 6379}]}])))
        tm.assert_redis_isolated(docs, "ha")


class RabbitPermissions(unittest.TestCase):
    def test_file_shape_and_regexes(self):
        perms = json.loads((tm.HERE / "base/data/rabbitmq/permissions.json").read_text())
        self.assertEqual(set(perms), {*tm.SERVICES, "keda"})
        self.assertEqual(perms["keda"], {"tags": "monitoring", "configure": "^$", "write": "^$", "read": "^$"})
        for p in perms.values():
            for key in ("configure", "write", "read"):
                re.compile(p[key])
        # a service reaches its own topology and not another service's
        order, catalog = perms["order"], perms["catalog"]
        self.assertTrue(re.match(order["configure"], "order.events") and re.match(order["read"], "order.payment-succeeded.dlq"))
        self.assertFalse(re.match(catalog["write"], "order.events"))  # may declare and bind it, not publish
        self.assertFalse(re.match(catalog["write"], "inventory.commands"))
        self.assertTrue(re.match(order["write"], "inventory.commands"))


def obs_docs():
    docs = [{"kind": "Deployment", "metadata": {"name": n}, "spec": {"template": {"spec": {"containers": [{"name": n}]}}}} for n in tm.OBSERVABILITY]
    docs[0]["spec"]["template"]["spec"]["volumes"] = [{"name": "config", "configMap": {"name": "otel-collector-config"}}]
    docs.append({"kind": "ConfigMap", "metadata": {"name": "otel-collector-config"}, "data": {"config.yaml": "prometheus:\n  add_metric_suffixes: false\n"}})
    docs.append({"kind": "Service", "metadata": {"name": "grafana"}, "spec": {"selector": {NAME: "grafana"}, "ports": [{"port": 3000}]}})
    return docs


def scaled_docs():
    docs = [{"kind": "Deployment", "metadata": {"name": "order-worker", "labels": {tm.COMPONENT: "worker"}}, "spec": {}}]
    docs.append({"kind": "ScaledObject", "metadata": {"name": "order-worker"}, "spec": {
        "scaleTargetRef": {"name": "order-worker"}, "minReplicaCount": 1, "maxReplicaCount": 4,
        "triggers": [{"type": "rabbitmq", "authenticationRef": {"name": "keda-rabbitmq"}, "metadata": {"queueName": "order.payment-succeeded"}}]}})
    return docs


class Observability(unittest.TestCase):
    def test_valid_passes(self):
        tm.assert_observability_present(obs_docs(), "single")
        tm.assert_scaledobjects(scaled_docs(), "ha")

    def test_observability_breaks_fail(self):
        def drop_loki(d): return [x for x in d if x["metadata"]["name"] != "loki"]
        def suffixes(d): d[-2]["data"]["config.yaml"] = "add_metric_suffixes: true\n"; return d
        def grafana_lb(d): d[-1]["spec"]["type"] = "LoadBalancer"; return d
        def grafana_ingress(d): return d + [{"kind": "Ingress", "metadata": {"name": "x"}, "spec": {"rules": [{"http": {"paths": [{"backend": {"service": {"name": "grafana"}}}]}}]}}]
        for mutate in (drop_loki, suffixes, grafana_lb, grafana_ingress):
            with self.subTest(mutate.__name__), self.assertRaises(AssertionError):
                tm.assert_observability_present(mutate(copy.deepcopy(obs_docs())), "single")

    def test_scaledobject_breaks_fail(self):
        def so(d): return d[1]["spec"]
        def wrong_target(d): so(d)["scaleTargetRef"]["name"] = "order-api"; return d
        def min_zero(d): so(d)["minReplicaCount"] = 0; return d
        def min_removed(d): del so(d)["minReplicaCount"]; return d  # KEDA defaults an omitted value to 0
        def no_auth(d): del so(d)["triggers"][0]["authenticationRef"]; return d
        def wrong_auth(d): so(d)["triggers"][0]["authenticationRef"]["name"] = "other"; return d
        def no_triggers(d): so(d)["triggers"] = []; return d
        def none(d): return d[:1]
        def keeps_replicas(d): d[0]["spec"]["replicas"] = 1; return d  # KEDA owns the count; a deploy would reset it to 1
        for mutate in (wrong_target, min_zero, min_removed, no_auth, wrong_auth, no_triggers, none, keeps_replicas):
            with self.subTest(mutate.__name__), self.assertRaises(AssertionError):
                tm.assert_scaledobjects(mutate(copy.deepcopy(scaled_docs())), "ha")

    def test_scaledobjects_not_asserted_on_single(self):
        tm.assert_scaledobjects([], "single")


def res(mem="64Mi", lim="128Mi"):
    return {"requests": {"cpu": "10m", "memory": mem}, "limits": {"memory": lim}}


def workload(kind, name, component, replicas=1, annotations=None, env=None, **spec):
    labels = {NAME: name.rsplit("-", 1)[0] if component in ("api", "worker") else name, tm.COMPONENT: component}
    meta = {"labels": labels, **({"annotations": annotations} if annotations else {})}
    return {"kind": kind, "metadata": {"name": name, "labels": labels}, "spec": {
        **({"replicas": replicas} if replicas is not None else {}),
        "template": {"metadata": meta, "spec": {"containers": [{"name": "c", "resources": res(), "env": env or []}], **spec}}}}


OFF = {"linkerd.io/inject": "disabled"}
PROXY = {"config.linkerd.io/proxy-cpu-request": "10m", "config.linkerd.io/proxy-memory-request": "20Mi"}
ANTI = {"podAntiAffinity": {"preferredDuringSchedulingIgnoredDuringExecution": [{"podAffinityTerm": {"topologyKey": "kubernetes.io/hostname"}}]}}
REQUIRED_ANTI = {"podAntiAffinity": {"requiredDuringSchedulingIgnoredDuringExecution": [{"topologyKey": "kubernetes.io/hostname"}]}}
MESH = tm.MESH_DOMAIN


SENTINEL_SH = """self="$HOSTNAME.$set_name-sentinel-nodes.bloom.svc.cluster.local"
sentinel resolve-hostnames yes
sentinel announce-hostnames yes
sentinel announce-ip $self
sentinel monitor $set_name $primary 6379 2
"""
REDIS_SH = 'exec docker-entrypoint.sh redis-server --replica-announce-ip "$self" "$@"\n'


def common_docs(single):
    """Docs shared by both profiles: retention config, Prometheus, a service Deployment, the data tier."""
    off = None if single else OFF
    prom_args = ["--config.file=x", "--storage.path=/p", "--storage.tsdb.retention.time=" + ("3d" if single else "15d")]
    prom = workload("StatefulSet", "prometheus", "observability", annotations=off)
    prom["spec"]["template"]["spec"]["containers"][0]["args"] = prom_args
    loki, tempo = (workload("StatefulSet", n, "observability", annotations=off) for n in ("loki", "tempo"))
    for d, var, value in ((loki, "LOKI_RETENTION_PERIOD", "72h" if single else "7d"), (tempo, "TEMPO_BLOCK_RETENTION", "24h" if single else "72h")):
        c = d["spec"]["template"]["spec"]["containers"][0]
        c["args"], c["env"] = ["-config.file=/c.yaml", "-config.expand-env=true"], [{"name": var, "value": value}]
    mesh = None if single else PROXY
    return [
        prom, loki, tempo,
        {"kind": "ConfigMap", "metadata": {"name": "loki-config"}, "data": {"loki.yaml": "limits_config:\n  retention_period: ${LOKI_RETENTION_PERIOD}\n"}},
        {"kind": "ConfigMap", "metadata": {"name": "tempo-config"}, "data": {"tempo.yaml": "compactor:\n  compaction:\n    block_retention: ${TEMPO_BLOCK_RETENTION}\n"}},
        workload("Deployment", "order-api", "api", annotations=mesh), workload("Deployment", "order-worker", "worker", annotations=mesh),
        {"kind": "Cluster", "metadata": {"name": "bloom-pg"}, "spec": {"instances": 1 if single else 2, "resources": res("1Gi", "1536Mi"),
            **({} if single else {"inheritedMetadata": {"annotations": OFF}})}},
        {"kind": "Pooler", "metadata": {"name": "pg-pooler-order"}, "spec": {"template": {"metadata": {**({} if single else {"annotations": OFF})}, "spec": {"containers": [{"name": "pgbouncer", "resources": res()}]}}}},
    ]


def single_docs():
    return common_docs(True) + [workload("StatefulSet", "rabbitmq", "broker")]


def ha_docs():
    docs = common_docs(False)
    docs += [{"kind": "Namespace", "metadata": {"name": "bloom", "annotations": {"linkerd.io/inject": "enabled"}}},
             workload("StatefulSet", "rabbitmq", "broker", 3, OFF, affinity=REQUIRED_ANTI)]
    for svc in ("gateway", "launch"):
        redis = f"{svc}-redis"
        env = [{"name": f"{svc.capitalize()}__Redis", "value": f"{redis}-sentinel:26379,serviceName={redis}"}]
        docs += [workload("StatefulSet", redis, "redis", 2, OFF), workload("StatefulSet", f"{redis}-sentinel", "redis-sentinel", 3, OFF),
                 workload("Deployment", f"{svc}-api", "api", None, PROXY, env=env, affinity=ANTI), workload("Deployment", f"{svc}-worker", "worker", annotations=PROXY, env=env)]
        docs[-4]["spec"]["serviceName"] = f"{redis}-nodes"
        docs[-3]["spec"]["serviceName"] = f"{redis}-sentinel-nodes"
        docs += [{"kind": "Service", "metadata": {"name": n}} for n in (f"{redis}-nodes", f"{redis}-sentinel", f"{redis}-sentinel-nodes")]
        docs.append({"kind": "HorizontalPodAutoscaler", "metadata": {"name": f"{svc}-api"}, "spec": {
            "scaleTargetRef": {"apiVersion": "apps/v1", "kind": "Deployment", "name": f"{svc}-api"}, "minReplicas": 2, "maxReplicas": 6,
            "metrics": [{"type": "Resource", "resource": {"name": "cpu", "target": {"type": "Utilization", "averageUtilization": 70}}}]}})
        docs.append(policy(f"{redis}-sentinel", f"{redis}-sentinel", [{"from": [pod(svc), pod(f"{redis}-sentinel"), pod(redis)], "ports": [{"protocol": "TCP", "port": 26379}]}]))
    docs.append({"kind": "ConfigMap", "metadata": {"name": "redis-ha-scripts"}, "data": {"sentinel-start.sh": SENTINEL_SH, "redis-start.sh": REDIS_SH}})
    # Linkerd mirror of two service policies: an in-mesh caller (order -> catalog) and the unmeshed ingress controller.
    api = {"matchLabels": {NAME: "catalog", tm.COMPONENT: "api"}}
    ingress = {"matchLabels": {NAME: "gateway", tm.COMPONENT: "api"}}
    docs += [
        {"kind": "NetworkPolicy", "metadata": {"name": "grpc-to-catalog"}, "spec": {"podSelector": api, "ingress": [{"from": [pod("order")], "ports": [{"protocol": "TCP", "port": 8081}, {"protocol": "TCP", "port": 4143}]}]}},
        {"kind": "NetworkPolicy", "metadata": {"name": "gateway-from-ingress-nginx"}, "spec": {"podSelector": ingress, "ingress": [{"from": [{"namespaceSelector": {}}], "ports": [{"port": 8080}]}]}},
        {"kind": "Server", "metadata": {"name": "grpc-to-catalog"}, "spec": {"podSelector": api, "port": 8081}},
        {"kind": "Server", "metadata": {"name": "gateway-from-ingress-nginx"}, "spec": {"podSelector": ingress, "port": 8080}},
        {"kind": "AuthorizationPolicy", "metadata": {"name": "grpc-to-catalog"}, "spec": {"targetRef": {"kind": "Server", "name": "grpc-to-catalog"},
            "requiredAuthenticationRefs": [{"kind": "MeshTLSAuthentication", "name": "grpc-to-catalog"}]}},
        {"kind": "AuthorizationPolicy", "metadata": {"name": "gateway-from-ingress-nginx"}, "spec": {"targetRef": {"kind": "Server", "name": "gateway-from-ingress-nginx"},
            "requiredAuthenticationRefs": [{"kind": "NetworkAuthentication", "name": "ingress-nginx"}]}},
        {"kind": "MeshTLSAuthentication", "metadata": {"name": "grpc-to-catalog"}, "spec": {"identities": [f"order.{MESH}"]}},
        {"kind": "NetworkAuthentication", "metadata": {"name": "ingress-nginx"}, "spec": {"networks": [{"cidr": "0.0.0.0/0"}]}},
    ]
    return docs


class Overlays(unittest.TestCase):
    CHECKS = [tm.assert_single_trims, tm.assert_retention, tm.assert_memory_budget, tm.assert_sentinel_env, tm.assert_ha_topology, tm.assert_linkerd_policies, tm.assert_linkerd_inbound_port, tm.assert_linkerd_scope]

    def failing(self, profile, mutate):
        docs = copy.deepcopy(single_docs() if profile == "single" else ha_docs())
        mutate(docs)
        bad = []
        for c in self.CHECKS:
            try:
                c(docs, profile)
            except AssertionError:
                bad.append(c.__name__)
        return bad

    def test_valid_docs_pass(self):
        for profile in ("single", "ha"):
            self.assertEqual(self.failing(profile, lambda d: None), [])

    def test_each_break_trips_its_assertion(self):
        def get(docs, kind, name):
            return next(d for d in docs if d["kind"] == kind and d["metadata"]["name"] == name)

        def ctr(docs, name):
            return get(docs, "Deployment", name)["spec"]["template"]["spec"]["containers"][0]

        def drop(kind, name):
            return lambda docs: docs.remove(get(docs, kind, name))

        def put(kind, name, path, value):
            def f(docs):
                node = get(docs, kind, name)
                for p in path[:-1]:
                    node = node[p]
                node[path[-1]] = value
            return f

        def add(doc):
            return lambda docs: docs.append(doc)

        def scale(name, n): return put("StatefulSet", name, ["spec", "replicas"], n)
        hpa = lambda name: {"kind": "HorizontalPodAutoscaler", "metadata": {"name": name}, "spec": {"scaleTargetRef": {"name": name}, "minReplicas": 1}}
        pol = ["spec", "ingress", 0, "from", 0]
        single = {
            "ScaledObject": (add({"kind": "ScaledObject", "metadata": {"name": "x"}}), "assert_single_trims"),
            "HPA": (add(hpa("order-api")), "assert_single_trims"),
            "Linkerd annotation": (put("Deployment", "order-api", ["spec", "template", "metadata", "annotations"], OFF), "assert_single_trims"),
            "two replicas": (put("Deployment", "order-api", ["spec", "replicas"], 2), "assert_single_trims"),
            "two CNPG instances": (put("Cluster", "bloom-pg", ["spec", "instances"], 2), "assert_single_trims"),
            "two pooler instances": (put("Pooler", "pg-pooler-order", ["spec", "instances"], 2), "assert_single_trims"),
            "long prometheus retention": (put("StatefulSet", "prometheus", ["spec", "template", "spec", "containers", 0, "args", 2], "--storage.tsdb.retention.time=15d"), "assert_retention"),
            "long loki retention": (put("StatefulSet", "loki", ["spec", "template", "spec", "containers", 0, "env", 0, "value"], "7d"), "assert_retention"),
            "long tempo retention": (put("StatefulSet", "tempo", ["spec", "template", "spec", "containers", 0, "env", 0, "value"], "72h"), "assert_retention"),
            "loki config not driven by the env": (put("ConfigMap", "loki-config", ["data", "loki.yaml"], "retention_period: 72h\n"), "assert_retention"),
            "tempo config not driven by the env": (put("ConfigMap", "tempo-config", ["data", "tempo.yaml"], "block_retention: 24h\n"), "assert_retention"),
            "loki env expansion off": (put("StatefulSet", "loki", ["spec", "template", "spec", "containers", 0, "args"], ["-config.file=/c.yaml"]), "assert_retention"),
            "requests over 12 GiB": (put("Deployment", "order-api", ["spec", "template", "spec", "containers", 0, "resources", "requests", "memory"], "13Gi"), "assert_memory_budget"),
            "limits over 14 GiB": (put("Deployment", "order-api", ["spec", "template", "spec", "containers", 0, "resources", "limits", "memory"], "15Gi"), "assert_memory_budget"),
            "sentinel env on single": (lambda d: ctr(d, "order-api").update(env=[{"name": "Order__Redis", "value": "x"}]), "assert_sentinel_env"),
        }
        ha = {
            "one CNPG instance": (put("Cluster", "bloom-pg", ["spec", "instances"], 1), "assert_ha_topology"),
            "rabbitmq 1": (scale("rabbitmq", 1), "assert_ha_topology"),
            "rabbitmq without anti-affinity": (put("StatefulSet", "rabbitmq", ["spec", "template", "spec", "affinity"], {}), "assert_ha_topology"),
            "rabbitmq preferred anti-affinity only": (put("StatefulSet", "rabbitmq", ["spec", "template", "spec", "affinity"], ANTI), "assert_ha_topology"),
            "gateway-redis without replica": (scale("gateway-redis", 1), "assert_ha_topology"),
            "launch-redis serviceName names no Service": (put("StatefulSet", "launch-redis", ["spec", "serviceName"], "launch-redis"), "assert_ha_topology"),
            "two sentinels": (scale("launch-redis-sentinel", 2), "assert_ha_topology"),
            "sentinel quorum 3": (put("ConfigMap", "redis-ha-scripts", ["data", "sentinel-start.sh"], SENTINEL_SH.replace("6379 2", "6379 3")), "assert_ha_topology"),
            "sentinel does not announce hostnames": (put("ConfigMap", "redis-ha-scripts", ["data", "sentinel-start.sh"], SENTINEL_SH.replace("sentinel announce-hostnames yes\n", "")), "assert_ha_topology"),
            "sentinel does not announce its DNS name": (put("ConfigMap", "redis-ha-scripts", ["data", "sentinel-start.sh"], SENTINEL_SH.replace("sentinel announce-ip $self\n", "")), "assert_ha_topology"),
            "sentinel announces an IP": (put("ConfigMap", "redis-ha-scripts", ["data", "sentinel-start.sh"], SENTINEL_SH.replace("$self", "$POD_IP")), "assert_ha_topology"),
            "replica does not announce its hostname": (put("ConfigMap", "redis-ha-scripts", ["data", "redis-start.sh"], "exec docker-entrypoint.sh redis-server \"$@\"\n"), "assert_ha_topology"),
            "sentinel serviceName names no Service": (put("StatefulSet", "gateway-redis-sentinel", ["spec", "serviceName"], "gateway-redis-sentinel-peers"), "assert_ha_topology"),
            "sentinel closed to its own redis pods": (put("NetworkPolicy", "gateway-redis-sentinel", ["spec", "ingress", 0, "from"], [pod("gateway"), pod("gateway-redis-sentinel")]), "assert_ha_topology"),
            "mesh port missing on a meshed rule": (put("NetworkPolicy", "grpc-to-catalog", ["spec", "ingress", 0, "ports"], [{"protocol": "TCP", "port": 8081}]), "assert_linkerd_inbound_port"),
            "mesh port without a protocol match": (put("NetworkPolicy", "grpc-to-catalog", ["spec", "ingress", 0, "ports"], [{"protocol": "TCP", "port": 8081}, {"protocol": "UDP", "port": 4143}]), "assert_linkerd_inbound_port"),
            "meshed rule without ports": (put("NetworkPolicy", "grpc-to-catalog", ["spec", "ingress", 0, "ports"], []), "assert_linkerd_inbound_port"),
            "sentinel open to another service": (put("NetworkPolicy", "gateway-redis-sentinel", pol + ["podSelector", "matchLabels", NAME], "order"), "assert_ha_topology"),
            "sentinel policy without ports": (put("NetworkPolicy", "launch-redis-sentinel", ["spec", "ingress", 0, "ports"], []), "assert_ha_topology"),
            "sentinel policy removed": (drop("NetworkPolicy", "launch-redis-sentinel"), "assert_ha_topology"),
            "HPA removed": (drop("HorizontalPodAutoscaler", "launch-api"), "assert_ha_topology"),
            "extra HPA": (add(hpa("order-api")), "assert_ha_topology"),
            "HPA max 8": (put("HorizontalPodAutoscaler", "gateway-api", ["spec", "maxReplicas"], 8), "assert_ha_topology"),
            "HPA cpu 80": (put("HorizontalPodAutoscaler", "gateway-api", ["spec", "metrics", 0, "resource", "target", "averageUtilization"], 80), "assert_ha_topology"),
            "HPA-owned Deployment keeps replicas": (put("Deployment", "launch-api", ["spec", "replicas"], 2), "assert_ha_topology"),
            "API without anti-affinity": (put("Deployment", "gateway-api", ["spec", "template", "spec", "affinity"], {}), "assert_ha_topology"),
            "namespace not injected": (put("Namespace", "bloom", ["metadata", "annotations"], {}), "assert_ha_topology"),
            "sentinel env missing on worker": (lambda d: ctr(d, "launch-worker").update(env=[]), "assert_sentinel_env"),
            "sentinel env wrong master": (lambda d: ctr(d, "gateway-api").update(env=[{"name": "Gateway__Redis", "value": "gateway-redis:6379"}]), "assert_sentinel_env"),
            "stray __Redis override": (lambda d: ctr(d, "order-api").update(env=[{"name": "Order__Redis", "value": "x"}]), "assert_sentinel_env"),
            "ha over 17 GiB": (put("Cluster", "bloom-pg", ["spec", "resources", "requests", "memory"], "9Gi"), "assert_memory_budget"),
            "Server removed": (drop("Server", "grpc-to-catalog"), "assert_linkerd_policies"),
            "Server wrong port": (put("Server", "grpc-to-catalog", ["spec", "port"], 8080), "assert_linkerd_policies"),
            "Server wrong selector": (put("Server", "grpc-to-catalog", ["spec", "podSelector"], {"matchLabels": {NAME: "order"}}), "assert_linkerd_policies"),
            "AuthorizationPolicy removed": (drop("AuthorizationPolicy", "gateway-from-ingress-nginx"), "assert_linkerd_policies"),
            "identity added beyond the NetworkPolicy": (put("MeshTLSAuthentication", "grpc-to-catalog", ["spec", "identities"], [f"order.{MESH}", f"launch.{MESH}"]), "assert_linkerd_policies"),
            "identity missing": (put("MeshTLSAuthentication", "grpc-to-catalog", ["spec", "identities"], []), "assert_linkerd_policies"),
            "identity in the wrong namespace": (put("MeshTLSAuthentication", "grpc-to-catalog", ["spec", "identities"], ["order.other.serviceaccount.identity.linkerd.cluster.local"]), "assert_linkerd_policies"),
            "NetworkAuthentication removed": (drop("NetworkAuthentication", "ingress-nginx"), "assert_linkerd_policies"),
            "data tier meshed": (put("StatefulSet", "rabbitmq", ["spec", "template", "metadata", "annotations"], {}), "assert_linkerd_scope"),
            "observability meshed": (put("StatefulSet", "prometheus", ["spec", "template", "metadata", "annotations"], {}), "assert_linkerd_scope"),
            "proxy cpu request missing": (put("Deployment", "order-api", ["spec", "template", "metadata", "annotations"], {"config.linkerd.io/proxy-memory-request": "20Mi"}), "assert_linkerd_scope"),
            "proxy memory request missing": (put("Deployment", "order-worker", ["spec", "template", "metadata", "annotations"], {"config.linkerd.io/proxy-cpu-request": "10m"}), "assert_linkerd_scope"),
            "proxy memory counted in the budget": (put("Deployment", "order-api", ["spec", "template", "metadata", "annotations"], {**PROXY, "config.linkerd.io/proxy-memory-request": "30Gi"}), "assert_memory_budget"),
            "service pod opted out": (put("Deployment", "order-api", ["spec", "template", "metadata", "annotations"], OFF), "assert_linkerd_scope"),
            "CNPG meshed": (put("Cluster", "bloom-pg", ["spec", "inheritedMetadata"], {}), "assert_linkerd_scope"),
            "Pooler meshed": (put("Pooler", "pg-pooler-order", ["spec", "template", "metadata"], {}), "assert_linkerd_scope"),
        }
        for profile, cases in (("single", single), ("ha", ha)):
            for label, (mutate, expect) in cases.items():
                with self.subTest(f"{profile}: {label}"):
                    self.assertIn(expect, self.failing(profile, mutate))

    def test_profile_dependent_checks_are_inert_elsewhere(self):
        tm.assert_single_trims(ha_docs(), "ha")
        for c in (tm.assert_ha_topology, tm.assert_linkerd_policies, tm.assert_linkerd_scope):
            c(single_docs(), "single")

    def test_migrate_job_must_opt_out_of_injection(self):
        job = {"kind": "Job", "metadata": {"name": "migrate"}, "spec": {"template": {"metadata": {"annotations": OFF}, "spec": {"containers": []}}}}
        tm.assert_migrate_unmeshed([job], "migrate")
        for annotations in ({}, {"linkerd.io/inject": "enabled"}):
            with self.subTest(annotations), self.assertRaises(AssertionError):
                tm.assert_migrate_unmeshed([{**job, "spec": {"template": {"metadata": {"annotations": annotations}, "spec": {"containers": []}}}}], "migrate")


class CiRoleCoverage(unittest.TestCase):
    """bootstrap/ci-rbac.yaml must hold every verb the deploy needs on every rendered kind (and what rendered Roles grant)."""

    def role(self, rules):
        extras = [self.full([""], ["configmaps", "pods", "pods/log"]), self.full(["batch"], ["jobs"])]  # always needed, not under test
        return [{"kind": "Role", "metadata": {"name": "ci-deployer"}, "rules": rules + extras}]

    def full(self, groups, resources):
        return {"apiGroups": groups, "resources": resources, "verbs": ["get", "list", "watch", "create", "update", "patch", "delete"]}

    def test_full_rules_cover_a_rendered_kind(self):
        rendered = [{"kind": "Deployment", "apiVersion": "apps/v1", "metadata": {"name": "x"}}]
        tm.assert_ci_role_covers(self.role([self.full(["apps"], ["deployments"])]), rendered)

    def test_missing_kind_fails(self):
        rendered = [{"kind": "Pooler", "apiVersion": "postgresql.cnpg.io/v1", "metadata": {"name": "x"}}]
        with self.assertRaisesRegex(AssertionError, "poolers"):
            tm.assert_ci_role_covers(self.role([self.full(["apps"], ["deployments"])]), rendered)

    def test_rendered_role_grants_must_be_held(self):
        rendered = [{"kind": "Role", "apiVersion": "rbac.authorization.k8s.io/v1", "metadata": {"name": "x"},
                     "rules": [{"apiGroups": [""], "resources": ["endpoints"], "verbs": ["get"]}]}]
        rules = [self.full(["rbac.authorization.k8s.io"], ["roles"])]
        with self.assertRaisesRegex(AssertionError, "endpoints"):
            tm.assert_ci_role_covers(self.role(rules), rendered)
        tm.assert_ci_role_covers(self.role(rules + [{"apiGroups": [""], "resources": ["endpoints"], "verbs": ["get"]}]), rendered)


if __name__ == "__main__":
    unittest.main()
