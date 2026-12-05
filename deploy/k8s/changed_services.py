"""Which images a deploy must build, and whether a sealed-secrets placeholder still blocks it (spec 6.6).

  changed_services.py <deployed_sha|""> <head_sha>   prints `services=...` and `migrate=...` for $GITHUB_OUTPUT
  changed_services.py --check-placeholders [DIR]     exits 1 listing manifests still marked bloom.dev/placeholder
"""
from __future__ import annotations

import re
import subprocess
import sys
from pathlib import Path

SERVICES = {"gateway", "identity", "catalog", "inventory", "launch", "order", "payment", "fulfillment", "notification"}
# Anything that feeds every image.
ALL_PREFIXES = ("src/Shared/", "deploy/docker/")
ALL_FILES = {"Directory.Build.props", "Directory.Packages.props", "global.json"}
PLACEHOLDER = re.compile(r'bloom\.dev/placeholder:\s*"true"')
REPO = Path(__file__).resolve().parents[2]


def services_to_build(changed: list[str], deployed_sha: str | None) -> tuple[set[str], bool]:
    """(services to build, migrations changed). No recorded sha (first deploy) builds everything."""
    if not deployed_sha:
        return set(SERVICES), True
    services: set[str] = set()
    migrate = any("/Migrations/" in p for p in changed)
    for path in changed:
        if path in ALL_FILES or path.startswith(ALL_PREFIXES):
            services |= SERVICES
            migrate = True  # the EF bundles come from the same sources and Dockerfile; rerunning them is idempotent
        parts = path.split("/")
        if parts[0] == "src" and len(parts) > 1 and parts[1].lower() in SERVICES:
            services.add(parts[1].lower())
    return services, migrate


def placeholder_files(root: Path) -> list[Path]:
    return sorted(p for p in root.rglob("*.yaml") if PLACEHOLDER.search(p.read_text()))


def changed_files(deployed_sha: str, head_sha: str) -> list[str] | None:
    r = subprocess.run(["git", "-C", str(REPO), "diff", "--name-only", f"{deployed_sha}..{head_sha}"], capture_output=True, text=True)
    return r.stdout.splitlines() if r.returncode == 0 else None  # unknown sha (rewritten history): caller builds everything


def main(argv: list[str]) -> int:
    if argv and argv[0] == "--check-placeholders":
        found = placeholder_files(Path(argv[1]) if len(argv) > 1 else REPO / "deploy/k8s")
        for p in found:
            print(f"placeholder still present: {p}", file=sys.stderr)
        return 1 if found else 0
    if len(argv) != 2:
        print(__doc__, file=sys.stderr)
        return 2
    deployed, head = argv
    files = changed_files(deployed, head) if deployed else None
    services, migrate = services_to_build(files or [], deployed if files is not None else None)
    print(f"services={' '.join(sorted(services))}")
    print(f"migrate={'true' if migrate else 'false'}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
