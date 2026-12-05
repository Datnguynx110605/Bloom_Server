#!/usr/bin/env bash
# Seal src/<Service>/.env and deploy/k8s/data.env into the SealedSecret files under deploy/k8s/base.
# Usage: seal-secrets.sh [--cert PATH]   (run with --help for details; needs kubeseal)
set -euo pipefail
exec python3 -I "$(dirname "$0")/seal_secrets.py" "$@"
