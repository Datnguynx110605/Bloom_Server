"""Builds every Kubernetes Secret from src/<Service>/.env and deploy/k8s/data.env and seals it with kubeseal
over the committed placeholder files (spec 6.5). Stdlib only: python3 -I deploy/k8s/seal_secrets.py --help"""
import argparse
import base64
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import quote, unquote, urlsplit

SERVICES = ["Gateway", "Identity", "Catalog", "Inventory", "Launch", "Order", "Payment", "Fulfillment", "Notification"]
NAMESPACE = "bloom"
HASH_ALGORITHM = "rabbit_password_hashing_sha256"
PERMISSIONS = "deploy/k8s/base/data/rabbitmq/permissions.json"
ADMIN = {"tags": "administrator", "configure": ".*", "write": ".*", "read": ".*"}
# Npgsql key synonyms (case and spaces ignored).
USER_KEYS, PASSWORD_KEYS = {"username", "userid", "uid"}, {"password", "pwd"}
PLACEHOLDER = re.compile(r"<[a-z][a-z0-9-]*>")  # <domain>, <bucket>, <region>...: never a real value; `Bloom <no-reply@x.com>` has no such token
CONN_PAIR = re.compile(r"""\s*([^=;]+?)\s*=\s*(?:'((?:[^']|'')*)'|"((?:[^"]|"")*)"|([^;]*?))\s*(?:;|$)""")


class Refusal(Exception):
    """An input problem; the message names the file and key. Nothing is written."""


def parse_env(text: str) -> dict:
    env = {}
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, _, value = line.partition("=")
        key, value = key.strip(), value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
            value = value[1:-1]
        if key.endswith("PrivateKeyPem"):
            value = value.replace("\\n", "\n")
        env[key] = value
    return env


def _check(user: str, password: str) -> tuple:
    if not user or not password or re.fullmatch(r"<[^>]*>", password):
        raise ValueError("user or password is missing or still a <placeholder>")
    return user, password


def conn_credentials(conn: str) -> tuple:
    pairs = {}
    for m in CONN_PAIR.finditer(conn):
        if m[2] is not None:
            value = m[2].replace("''", "'")
        elif m[3] is not None:
            value = m[3].replace('""', '"')
        else:
            value = m[4]
        pairs[re.sub(r"\s", "", m[1]).lower()] = value
    return _check(next((pairs[k] for k in USER_KEYS if k in pairs), ""), next((pairs[k] for k in PASSWORD_KEYS if k in pairs), ""))


def amqp_credentials(uri: str) -> tuple:
    u = urlsplit(uri)
    return _check(unquote(u.username or ""), unquote(u.password or ""))


def rabbit_password_hash(password: str, salt: bytes) -> str:
    return base64.b64encode(salt + hashlib.sha256(salt + password.encode()).digest()).decode()


def npgsql_escape(password: str) -> str:
    if re.search(r"[;'\"]", password) or password != password.strip():
        return "'" + password.replace("'", "''") + "'"
    return password


def load_env(root: Path, rel: str, example_rel: str) -> dict:
    path = root / rel
    if not path.is_file():
        raise Refusal(f"{rel}: file missing (copy {example_rel} and fill it)")
    env = parse_env(path.read_text())
    for key in parse_env((root / example_rel).read_text()):
        if key not in env:
            raise Refusal(f"{rel}: missing key {key}")
    for key, value in env.items():
        if not value:  # never seal an empty value
            raise Refusal(f"{rel}: {key} is blank")
        if PLACEHOLDER.search(value):
            raise Refusal(f"{rel}: {key} still contains a <placeholder>")
    return env


def creds(parse, env: dict, key: str, rel: str) -> tuple:
    try:
        return parse(env[key])
    except ValueError as e:
        raise Refusal(f"{rel}: {key}: {e}")


def secret(name: str, data: dict, type_: str = "", labels: dict = None) -> dict:
    s = {"apiVersion": "v1", "kind": "Secret", "metadata": {"name": name, "namespace": NAMESPACE}, "stringData": data}
    if type_:
        s["type"] = type_
    if labels:
        s["metadata"]["labels"] = labels  # kubeseal copies it into the SealedSecret template
    return s


def build_secrets(repo_root: Path) -> list:
    perms = json.loads((repo_root / PERMISSIONS).read_text())
    data = load_env(repo_root, "deploy/k8s/data.env", "deploy/k8s/data.env.example")
    out, roles, migrate, users, permissions = [], [], {}, [], []

    def rabbit_user(user, password, p):
        users.append({"name": user, "password_hash": rabbit_password_hash(password, os.urandom(4)),
                      "hashing_algorithm": HASH_ALGORITHM, "tags": p.get("tags", "")})
        permissions.append({"user": user, "vhost": "/", **{k: p[k] for k in ("configure", "write", "read")}})

    for svc in SERVICES:
        name, rel = svc.lower(), f"src/{svc}/.env"
        env = load_env(repo_root, rel, f"src/{svc}/.env.example")
        out.append(secret(f"{name}-env", env))
        user, password = creds(amqp_credentials, env, f"{svc}__RabbitMq", rel)
        if user not in perms:
            raise Refusal(f"{rel}: {svc}__RabbitMq: user {user} has no entry in {PERMISSIONS}")
        rabbit_user(user, password, perms[user])
        if f"{svc}__Database" not in env:  # the gateway has no database
            continue
        user, password = creds(conn_credentials, env, f"{svc}__Database", rel)
        app_role = "inventory_app" if name == "inventory" else name
        if user != app_role:
            raise Refusal(f"{rel}: {svc}__Database: Username must be {app_role}, got {user}")
        owner_password = data["INVENTORY_OWNER_PASSWORD"] if name == "inventory" else password
        roles += [(name, owner_password), (app_role, password)]
        # migrate.sh pastes the password unquoted into a Npgsql connection string, so store the Npgsql-escaped value.
        migrate[f"PG_USER_{svc.upper()}"], migrate[f"PG_PASSWORD_{svc.upper()}"] = name, npgsql_escape(owner_password)

    rabbit_user("admin", data["RABBITMQ_ADMIN_PASSWORD"], ADMIN)
    rabbit_user("keda", data["KEDA_RABBITMQ_PASSWORD"], perms["keda"])
    definitions = {"vhosts": [{"name": "/"}], "users": users, "permissions": permissions}
    auth = base64.b64encode(f"{data['GHCR_USERNAME']}:{data['GHCR_PULL_TOKEN']}".encode()).decode()
    docker = {"auths": {"ghcr.io": {"username": data["GHCR_USERNAME"], "password": data["GHCR_PULL_TOKEN"], "auth": auth}}}
    # cnpg.io/reload: CNPG applies a changed role password at once only from Secrets carrying it
    out += [secret("pg-role-" + role.replace("_", "-"), {"username": role, "password": pw}, "kubernetes.io/basic-auth", {"cnpg.io/reload": "true"})
            for role, pw in dict(roles).items()]
    out += [
        secret("rabbitmq-definitions", {"definitions.json": json.dumps(definitions, indent=2)}),
        secret("rabbitmq-erlang-cookie", {"cookie": data["RABBITMQ_ERLANG_COOKIE"]}),
        secret("keda-rabbitmq", {"host": f"http://keda:{quote(data['KEDA_RABBITMQ_PASSWORD'], safe='')}@rabbitmq:15672/"}),
        secret("migrate-credentials", migrate),
        secret("cnpg-backup-s3", {"ACCESS_KEY_ID": data["CNPG_BACKUP_ACCESS_KEY_ID"], "ACCESS_SECRET_KEY": data["CNPG_BACKUP_SECRET_ACCESS_KEY"]}),
        secret("ghcr-pull", {".dockerconfigjson": json.dumps(docker)}, "kubernetes.io/dockerconfigjson"),
        secret("grafana-admin", {"admin-user": "admin", "admin-password": data["GRAFANA_ADMIN_PASSWORD"]}),
    ]
    return out


def target_path(repo_root: Path, name: str) -> Path:
    base = repo_root / "deploy/k8s/base"
    if name.endswith("-env"):
        return base / "services" / name[:-4] / "sealed-secret.yaml"
    return base / "data/secrets" / f"{name}.yaml"


def kubeseal(secret_json: str, cert) -> str:
    cmd = ["kubeseal", "--format", "yaml", *(["--cert", cert] if cert else []), "--scope", "strict", "--namespace", NAMESPACE]
    try:
        r = subprocess.run(cmd, input=secret_json, capture_output=True, text=True)
    except FileNotFoundError:
        raise Refusal("kubeseal not found on PATH")
    if r.returncode:
        raise Refusal(f"kubeseal failed: {r.stderr.strip()}")
    return r.stdout


def main(argv: list) -> int:
    ap = argparse.ArgumentParser(description="Seal src/<Service>/.env and deploy/k8s/data.env into the SealedSecret files under deploy/k8s/base.")
    ap.add_argument("--cert", help="kubeseal public certificate (default: kubeseal fetches it from the cluster)")
    ap.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[2]), help="internal (tests): repository root to read and write")
    args = ap.parse_args(argv)
    root = Path(args.repo_root)
    try:
        secrets = build_secrets(root)
        targets = {s["metadata"]["name"]: target_path(root, s["metadata"]["name"]) for s in secrets}
        for t in targets.values():
            if not t.is_file():
                raise Refusal(f"{t.relative_to(root)}: placeholder file missing")
        sealed = {s["metadata"]["name"]: kubeseal(json.dumps(s), args.cert) for s in secrets}  # seal all before writing any
        for name, text in sealed.items():
            targets[name].write_text(text)
    except Refusal as e:
        print(f"seal-secrets: {e}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
