"""Negative tests for the assertions in test_manifests.py: each bypass must fail with AssertionError."""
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


if __name__ == "__main__":
    unittest.main()
