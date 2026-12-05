"""Checks that every service's .env.example and .env.test list every key its Options.Validate() reads (spec 5.2),
and that no .env.example holds a filled secret. Stdlib only: python3 -I deploy/env/check_env_keys.py"""
import re
import sys
from pathlib import Path

SERVICES = ["Gateway", "Identity", "Catalog", "Inventory", "Launch", "Order", "Payment", "Fulfillment", "Notification"]
# The gateway has no Options file with literals; its keys are fixed (spec 5.2).
GATEWAY_KEYS = {f"Gateway__{k}" for k in ["Redis", "RabbitMq", "JwksUrl", "AllowedOrigins__0", "TrustedProxies__0", "RateLimits"]}
SECRET = re.compile(r"(Password|Secret|ApiKey|Pepper|Key|Pem|Certificate|AccessKey)$")
LITERAL = re.compile(r'"([A-Z][A-Za-z]*(?::[A-Za-z0-9{}]+)+)"')
LINE = re.compile(r"^(#\s*)?([A-Za-z_][A-Za-z0-9_]*)=(.*)$")


def validated_keys(options_cs: str) -> set:
    keys = {m.replace("{i}", "0").replace(":", "__") for m in LITERAL.findall(options_cs)}
    keys = {k for k in keys if not k.endswith("__Mode")}
    # A key that is a segment prefix of another (Launch:PassKeys of Launch:PassKeys:{i}:Key) is a section, not a variable.
    return {k for k in keys if not any(o.startswith(k + "__") for o in keys)}


def env_names(text: str) -> set:
    return {m.group(2) for line in text.splitlines() if (m := LINE.match(line.strip()))}


def missing_keys(expected: set, text: str) -> list:
    names = env_names(text)
    return sorted(k for k in expected if k not in names and not any(n.startswith(k + "__") for n in names))


def blank_secret_violations(text: str) -> list:
    out = []
    for line in text.splitlines():
        m = LINE.match(line.strip())
        if m and not m.group(1) and SECRET.search(m.group(2).split("__")[-1]) and m.group(3).strip():
            out.append(m.group(2))
    return out


def main(repo_root: str) -> int:
    root = Path(repo_root)
    problems = []
    for svc in SERVICES:
        expected = GATEWAY_KEYS if svc == "Gateway" else validated_keys(
            (root / "src" / svc / f"Bloom.{svc}" / f"{svc}Options.cs").read_text())
        for name in (".env.example", ".env.test"):
            path = root / "src" / svc / name
            if not path.is_file():
                problems.append(f"{path.relative_to(root)}: file missing")
                continue
            text = path.read_text()
            problems += [f"{path.relative_to(root)}: missing key {k}" for k in missing_keys(expected, text)]
            if name == ".env.example":
                problems += [f"{path.relative_to(root)}: secret {k} is not blank" for k in blank_secret_violations(text)]
    if problems:
        print("\n".join(problems))
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main(str(Path(__file__).resolve().parents[2])))
