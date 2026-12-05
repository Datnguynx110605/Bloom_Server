#!/usr/bin/env bash
# Render every kustomization, validate with kubeconform, run the assertions per profile.
# Only `docker run --rm` pinned tool containers. Later tasks add dirs to PROFILES / EXTRA.
set -euo pipefail

KUSTOMIZE=registry.k8s.io/kustomize/kustomize:v5.7.1
KUBECONFORM=ghcr.io/yannh/kubeconform:v0.7.0
YQ=mikefarah/yq:4.47.1
# Schema inputs are pinned (k8s version, catalog commit) so an upstream change cannot turn the check red unannounced.
K8S_VERSION=1.33.0
CRDS='https://raw.githubusercontent.com/datreeio/CRDs-catalog/a156431e79b70bc42c4a280a90abc1d5f1045e69/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json'

K8S="$(cd "$(dirname "$0")" && pwd)"
PROFILES=(single ha)
EXTRA=(migrate) # rendered and schema-checked only; skipped while the dir is absent
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

render() { # <dir under deploy/k8s> -> $tmp/<name>.yaml
  docker run --rm --network none -v "$K8S:/k8s:ro" "$KUSTOMIZE" build "/k8s/$1" >"$tmp/$(basename "$1").yaml"
}
schema() { # <name>
  docker run --rm -i "$KUBECONFORM" -strict -summary -kubernetes-version "$K8S_VERSION" -schema-location default -schema-location "$CRDS" - <"$tmp/$1.yaml"
}

status=0
for p in "${PROFILES[@]}"; do
  echo "== overlays/$p"
  render "overlays/$p"
  schema "$p" || status=1
  docker run --rm -i --network none "$YQ" -o=json -I=0 '.' <"$tmp/$p.yaml" >"$tmp/$p.jsonl"
  python3 -I "$K8S/test_manifests.py" "$p" "$tmp/$p.jsonl" || status=1
done
for d in "${EXTRA[@]}"; do
  [ -d "$K8S/$d" ] || continue
  echo "== $d"
  render "$d"
  schema "$(basename "$d")" || status=1
done
exit "$status"
