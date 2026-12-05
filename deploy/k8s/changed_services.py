"""Which images a deploy must build, and whether a sealed-secrets placeholder still blocks it (spec 6.6).

  changed_services.py <deployed_sha|""> <head_sha> [images_file]
      prints `skip=...`, `services=...` and `migrate=...` for $GITHUB_OUTPUT. images_file: lines `<deployment> <image>` of what runs now;
      a service whose <svc>-api image has no tag (a manual `kubectl apply -k` resets it to the placeholder name) is built too.
      skip=true: head is an older commit than the deployed one (out-of-order ci completions); nothing may deploy.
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


def parse_images(text: str) -> dict[str, str]:
    """`<svc>-api <image>` lines to {svc: image}; other deployments are ignored."""
    pairs = (line.split() for line in text.splitlines())
    return {p[0][:-4]: p[1] for p in pairs if len(p) == 2 and p[0].endswith("-api") and p[0][:-4] in SERVICES}


def has_tag(image: str | None) -> bool:
    return bool(image) and ":" in image.rsplit("/", 1)[-1]  # a registry port (host:5000/img) is not a tag


def services_to_build(changed: list[str], deployed_sha: str | None, running: dict[str, str] | None = None) -> tuple[set[str], bool]:
    """(services to build, migrations changed). No recorded sha (first deploy) builds everything. `running` (service -> image)
    adds every service with no tagged image to keep, which the apply step could not otherwise pin."""
    if not deployed_sha:
        return set(SERVICES), True
    services = {svc for svc in SERVICES if running is not None and not has_tag(running.get(svc))}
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


def is_stale(deployed_sha: str, head_sha: str, repo: Path | None = None) -> bool:
    """True if head is a strict ancestor of the deployed commit. An unknown deployed sha (rewritten history) is not stale."""
    if not deployed_sha or deployed_sha == head_sha:
        return False
    r = subprocess.run(["git", "-C", str(repo or REPO), "merge-base", "--is-ancestor", head_sha, deployed_sha], capture_output=True)
    return r.returncode == 0


def changed_files(deployed_sha: str, head_sha: str) -> list[str] | None:
    r = subprocess.run(["git", "-C", str(REPO), "diff", "--name-only", f"{deployed_sha}..{head_sha}"], capture_output=True, text=True)
    return r.stdout.splitlines() if r.returncode == 0 else None  # unknown sha (rewritten history): caller builds everything


def main(argv: list[str]) -> int:
    if argv and argv[0] == "--check-placeholders":
        found = placeholder_files(Path(argv[1]) if len(argv) > 1 else REPO / "deploy/k8s")
        for p in found:
            print(f"placeholder still present: {p}", file=sys.stderr)
        return 1 if found else 0
    if len(argv) not in (2, 3):
        print(__doc__, file=sys.stderr)
        return 2
    deployed, head = argv[:2]
    if is_stale(deployed, head):
        print(f"skip: {head} is older than the deployed {deployed}; a later ci run owns the deploy", file=sys.stderr)
        print("skip=true\nservices=\nmigrate=false")
        return 0
    running = parse_images(Path(argv[2]).read_text()) if len(argv) == 3 else None
    files = changed_files(deployed, head) if deployed else None
    services, migrate = services_to_build(files or [], deployed if files is not None else None, running)
    print("skip=false")
    print(f"services={' '.join(sorted(services))}")
    print(f"migrate={'true' if migrate else 'false'}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
