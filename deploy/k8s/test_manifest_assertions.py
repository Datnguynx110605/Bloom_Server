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
            "pgbouncer": {"poolMode": "transaction", "parameters": {"default_pool_size": str(tm.POOL_BUDGET.get(s, 15)), "max_prepared_statements": "100"}}}})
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
    docs = [{"kind": "Deployment", "metadata": {"name": "order-worker", "labels": {tm.COMPONENT: "worker"}}}]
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
        for mutate in (wrong_target, min_zero, min_removed, no_auth, wrong_auth, no_triggers, none):
            with self.subTest(mutate.__name__), self.assertRaises(AssertionError):
                tm.assert_scaledobjects(mutate(copy.deepcopy(scaled_docs())), "ha")

    def test_scaledobjects_not_asserted_on_single(self):
        tm.assert_scaledobjects([], "single")


if __name__ == "__main__":
    unittest.main()
