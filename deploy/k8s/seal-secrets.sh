#!/usr/bin/env bash
# Seal src/<Service>/.env and deploy/k8s/data.env into the SealedSecret files under deploy/k8s/base.
# Usage: seal-secrets.sh [--cert PATH] [--plain-out DIR]   (run with --help for details; needs kubeseal unless --plain-out)
set -euo pipefail
command -v python3 >/dev/null || { echo "seal-secrets: python3 is required" >&2; exit 1; }
exec python3 -I "$(dirname "$0")/seal_secrets.py" "$@"
