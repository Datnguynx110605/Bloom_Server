"""Tests for seal_secrets.py. Run: python3 -I -m unittest discover -s deploy/k8s -p 'test_seal*.py' -v
Fixture trees copy the real .env.example files; every value is a throwaway generated here."""
import base64
import contextlib
import hashlib
import io
import json
import re
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest import mock
from urllib.parse import quote

import seal_secrets as ss

REPO = Path(__file__).resolve().parents[2]
PEM = "-----BEGIN PRIVATE KEY-----\\nAAA\\n-----END PRIVATE KEY-----"
KEY_LINE = re.compile(r"^([A-Za-z_]\w*)=(.*)$")
ANGLE = re.compile(r"<[a-z][a-z0-9-]*>")


def raw_pw(svc):  # carries @ : / ; so the quoting and percent-encoding paths run
    return f"{svc}@:/;pw"


def fill(svc, line):
    m = KEY_LINE.match(line)
    if not m:
        return line
    key, value = m.groups()
    if key.endswith("__Database"):
        return f"{key}={value.replace('<password>', repr(raw_pw(svc)))}"
    if key.endswith("__RabbitMq"):
        return f"{key}={value.replace('<password>', quote(raw_pw(svc), safe=''))}"
    if not value:
        return f'{key}="{PEM}"' if key.endswith("PrivateKeyPem") else f"{key}=v-{key}"
    return f"{key}={ANGLE.sub('v', value.replace('<domain>', 'example.com'))}"


def make_repo(root):
    for svc in ss.SERVICES:
        d = root / "src" / svc
        d.mkdir(parents=True)
        example = (REPO / "src" / svc / ".env.example").read_text()
        (d / ".env.example").write_text(example)
        (d / ".env").write_text("\n".join(fill(svc, ln) for ln in example.splitlines()) + "\n")
    k8s = root / "deploy/k8s"
    (k8s / "base/data/rabbitmq").mkdir(parents=True)
    shutil.copy(REPO / "deploy/k8s/base/data/rabbitmq/permissions.json", k8s / "base/data/rabbitmq")
    shutil.copy(REPO / "deploy/k8s/data.env.example", k8s)
    (k8s / "data.env").write_text("\n".join(
        f"{k}=d-{k}" for k in ss.parse_env((k8s / "data.env.example").read_text())) + "\n")


class SealSecretsTest(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name) / "repo"
        make_repo(self.root)

    def run_main(self, *extra):
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            code = ss.main(["--repo-root", str(self.root), *extra])
        return code, err.getvalue()

    def plain(self):
        return {s["metadata"]["name"]: s for s in ss.build_secrets(self.root)}

    def refused(self):
        with self.assertRaises(ss.Refusal) as cm:
            ss.build_secrets(self.root)
        return str(cm.exception)

    def test_pem_newlines_expanded(self):
        value = ss.parse_env(f'K__PrivateKeyPem="{PEM}"')["K__PrivateKeyPem"]
        self.assertEqual(value.count("\n"), 2)
        self.assertNotIn("\\", value)

    def test_amqp_password_percent_decoded(self):
        self.assertEqual(ss.amqp_credentials("amqp://order:p%40ss%3Aw%2Fd@rabbitmq:5672"), ("order", "p@ss:w/d"))

    def test_conn_string_quoted_password(self):
        self.assertEqual(ss.conn_credentials("Host=h;Username=u;Password='a;b';Database=d"), ("u", "a;b"))

    def test_rabbit_hash_verifies(self):
        salt = b"\x01\x02\x03\x04"
        raw = base64.b64decode(ss.rabbit_password_hash("pw", salt))
        self.assertEqual(raw, salt + hashlib.sha256(salt + b"pw").digest())

    def test_blank_secret_refused(self):
        env = self.root / "src/Payment/.env"
        env.write_text(re.sub(r"(?m)^Payment__Stripe__ApiKey=.*$", "Payment__Stripe__ApiKey=", env.read_text()))
        self.assertIn("Payment__Stripe__ApiKey", self.refused())

    def test_missing_key_refused(self):
        env = self.root / "src/Launch/.env"
        env.write_text(re.sub(r"(?m)^Launch__PassKeys__0__Key=.*\n", "", env.read_text()))
        self.assertIn("Launch__PassKeys__0__Key", self.refused())

    def test_missing_env_file_refused(self):
        (self.root / "src/Order/.env").unlink()
        self.assertIn("src/Order/.env", self.refused())

    def test_each_service_secret_isolated(self):
        secrets = self.plain()
        for svc in ss.SERVICES:
            keys = set(ss.parse_env((self.root / "src" / svc / ".env").read_text()))
            self.assertEqual(set(secrets[f"{svc.lower()}-env"]["stringData"]), keys)
        with_pem = [n for n, s in secrets.items() if any(k.endswith("PrivateKeyPem") for k in s["stringData"])]
        self.assertEqual(with_pem, ["identity-env"])
        self.assertEqual(secrets["identity-env"]["stringData"]["Identity__SigningKeys__0__PrivateKeyPem"].count("\n"), 2)

    def test_role_passwords_match_connection_strings(self):
        secrets = self.plain()
        self.assertEqual(secrets["pg-role-order"]["stringData"], {"username": "order", "password": raw_pw("Order")})
        self.assertEqual(secrets["pg-role-order"]["type"], "kubernetes.io/basic-auth")
        mig = secrets["migrate-credentials"]["stringData"]
        self.assertEqual(mig["PG_USER_ORDER"], "order")
        self.assertEqual(mig["PG_USER_INVENTORY"], "inventory")
        self.assertEqual(mig["PG_PASSWORD_INVENTORY"], "d-INVENTORY_OWNER_PASSWORD")
        self.assertNotIn("PG_HOST", mig)
        self.assertEqual(secrets["pg-role-inventory-app"]["stringData"], {"username": "inventory_app", "password": raw_pw("Inventory")})
        self.assertEqual(secrets["pg-role-inventory"]["stringData"]["password"], "d-INVENTORY_OWNER_PASSWORD")

    def test_migrate_password_survives_pasting_into_a_connection_string(self):
        # migrate.sh builds "Host=..;Password=$PG_PASSWORD_<SVC>;..." unquoted; the pg-role Secret stays raw for CNPG.
        tricky = "o'k;\"x"
        env = self.root / "src/Order/.env"
        env.write_text(re.sub(r"Password='[^;]*;pw'", "Password='o''k;\"x'", env.read_text()))
        data = self.root / "deploy/k8s/data.env"
        data.write_text(data.read_text().replace("=d-INVENTORY_OWNER_PASSWORD", "=a;b"))
        secrets = self.plain()
        mig = secrets["migrate-credentials"]["stringData"]
        self.assertEqual(secrets["pg-role-order"]["stringData"]["password"], tricky)
        self.assertEqual(secrets["pg-role-inventory"]["stringData"]["password"], "a;b")
        for svc, raw in (("ORDER", tricky), ("INVENTORY", "a;b"), ("CATALOG", raw_pw("Catalog"))):
            conn = f"Host=h;Username=u;Password={mig[f'PG_PASSWORD_{svc}']};Database=d"
            self.assertEqual(ss.conn_credentials(conn), ("u", raw))
        self.assertEqual(ss.npgsql_escape("plain"), "plain")
        self.assertEqual(ss.npgsql_escape(" pad"), "' pad'")

    def test_data_tier_secrets(self):
        secrets = self.plain()
        defs = json.loads(secrets["rabbitmq-definitions"]["stringData"]["definitions.json"])
        users = {u["name"]: u for u in defs["users"]}
        self.assertEqual(set(users), {s.lower() for s in ss.SERVICES} | {"admin", "keda"})
        self.assertEqual(users["admin"]["tags"], "administrator")
        self.assertEqual(users["keda"]["tags"], "monitoring")
        self.assertEqual(users["order"]["hashing_algorithm"], "rabbit_password_hashing_sha256")
        raw = base64.b64decode(users["order"]["password_hash"])
        salt = raw[:4]
        self.assertEqual(raw[4:], hashlib.sha256(salt + raw_pw("Order").encode()).digest())
        self.assertEqual(len(defs["permissions"]), len(users))
        self.assertEqual(secrets["keda-rabbitmq"]["stringData"], {"host": "http://keda:d-KEDA_RABBITMQ_PASSWORD@rabbitmq:15672/"})
        self.assertEqual(secrets["rabbitmq-erlang-cookie"]["stringData"], {"cookie": "d-RABBITMQ_ERLANG_COOKIE"})
        self.assertEqual(set(secrets["cnpg-backup-s3"]["stringData"]), {"ACCESS_KEY_ID", "ACCESS_SECRET_KEY"})
        self.assertEqual(secrets["grafana-admin"]["stringData"], {"admin-user": "admin", "admin-password": "d-GRAFANA_ADMIN_PASSWORD"})
        ghcr = secrets["ghcr-pull"]
        self.assertEqual(ghcr["type"], "kubernetes.io/dockerconfigjson")
        auth = json.loads(ghcr["stringData"][".dockerconfigjson"])["auths"]["ghcr.io"]
        self.assertEqual(base64.b64decode(auth["auth"]), b"d-GHCR_USERNAME:d-GHCR_PULL_TOKEN")

    def test_keda_password_percent_encoded(self):
        data = self.root / "deploy/k8s/data.env"
        data.write_text(data.read_text().replace("KEDA_RABBITMQ_PASSWORD=d-KEDA_RABBITMQ_PASSWORD", "KEDA_RABBITMQ_PASSWORD=a@b/c"))
        self.assertEqual(self.plain()["keda-rabbitmq"]["stringData"]["host"], "http://keda:a%40b%2Fc@rabbitmq:15672/")

    def test_every_secret_has_a_committed_placeholder(self):
        for s in ss.build_secrets(self.root):
            name = s["metadata"]["name"]
            self.assertIn(f"  name: {name}\n", ss.target_path(REPO, name).read_text(), name)

    def test_other_angle_placeholders_refused(self):
        for rel, key, token in (("src/Catalog/.env", "Catalog__Storage__Bucket", "<bucket>"), ("src/Catalog/.env", "Catalog__Storage__Region", "<region>"),
                                ("src/Fulfillment/.env", "Fulfillment__Warehouse__Street1", "<street>"), ("src/Gateway/.env", "Gateway__AllowedOrigins__0", "https://<domain>")):
            with self.subTest(key):
                env = self.root / rel
                original = env.read_text()
                env.write_text(re.sub(rf"(?m)^{key}=.*$", f"{key}={token}", original))
                err = self.refused()
                self.assertIn(rel, err)
                self.assertIn(key, err)
                env.write_text(original)
        data = self.root / "deploy/k8s/data.env"
        data.write_text(data.read_text().replace("GHCR_USERNAME=d-GHCR_USERNAME", "GHCR_USERNAME=<owner>"))
        self.assertIn("GHCR_USERNAME", self.refused())

    def test_real_values_with_angle_brackets_pass(self):
        env = self.root / "src/Notification/.env"
        env.write_text(re.sub(r"(?m)^Notification__Email__From=.*$", "Notification__Email__From=Bloom <no-reply@shop.example.org>", env.read_text()))
        self.assertEqual(self.plain()["notification-env"]["stringData"]["Notification__Email__From"], "Bloom <no-reply@shop.example.org>")

    def test_role_secrets_reload_on_change(self):
        # CNPG applies a changed password at once only for Secrets labelled cnpg.io/reload (1.30 docs: declarative role management)
        roles = {n: s for n, s in self.plain().items() if n.startswith("pg-role-")}
        self.assertEqual(len(roles), 9)
        for name, s in roles.items():
            self.assertEqual(s["metadata"].get("labels"), {"cnpg.io/reload": "true"}, name)
            self.assertIn('cnpg.io/reload: "true"', ss.target_path(REPO, name).read_text(), name)  # the committed placeholder agrees
        self.assertNotIn("labels", self.plain()["order-env"]["metadata"])

    def stage_placeholders(self, text=None):
        for s in ss.build_secrets(self.root):
            name = s["metadata"]["name"]
            t = ss.target_path(self.root, name)
            t.parent.mkdir(parents=True, exist_ok=True)
            t.write_text(text if text is not None else ss.target_path(REPO, name).read_text())

    def test_seal_invokes_kubeseal_and_overwrites_placeholders(self):
        self.stage_placeholders()
        done = mock.Mock(returncode=0, stdout="kind: SealedSecret\n", stderr="")
        with mock.patch.object(ss.subprocess, "run", return_value=done) as run:
            code, err = self.run_main("--cert", "c.pem")
        self.assertEqual(code, 0, err)
        self.assertEqual(run.call_args.args[0],
                         ["kubeseal", "--format", "yaml", "--cert", "c.pem", "--scope", "strict", "--namespace", "bloom"])
        self.assertEqual(json.loads(run.call_args.kwargs["input"])["kind"], "Secret")
        self.assertEqual(ss.target_path(self.root, "order-env").read_text(), "kind: SealedSecret\n")
        self.assertEqual(run.call_count, len(ss.build_secrets(self.root)))

    def test_kubeseal_failure_refused_and_writes_nothing(self):
        self.stage_placeholders("placeholder")
        bad = mock.Mock(returncode=1, stdout="", stderr="no cert")
        with mock.patch.object(ss.subprocess, "run", return_value=bad):
            code, err = self.run_main("--cert", "c.pem")
        self.assertEqual(code, 1)
        self.assertEqual(ss.target_path(self.root, "order-env").read_text(), "placeholder")


if __name__ == "__main__":
    unittest.main()
