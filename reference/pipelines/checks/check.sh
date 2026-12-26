#!/usr/bin/env bash
# task pipelines:check, C1 to C8. Node, Git, GnuPG, Helm, yq and actionlint; no network, no machine.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
for tool in node git gpg helm yq actionlint; do
  command -v "$tool" >/dev/null || { echo "pipelines:check needs ${tool}" >&2; exit 1; }
done

echo "==> C1 actionlint on the GitHub wrappers"
# Without shellcheck and pyflakes: they are optional parts of actionlint, and a wrapper has no script.
actionlint -shellcheck= -pyflakes= "${HERE}"/../product/.github/workflows/*.yml
bad="$(sed 's/runs-on:/run-on:/' "${HERE}/../product/.github/workflows/release.yml" | actionlint -shellcheck= -pyflakes= - 2>&1)" && { echo "actionlint accepts a wrong key" >&2; exit 1; }
case "$bad" in *run-on*) echo "actionlint: no problem; a planted wrong key is found" ;; *) echo "$bad" >&2; exit 1 ;; esac

echo "==> C2 to C5 the wrappers as they are"
node "${HERE}/wrappers.mjs" "${HERE}/../product"
echo "==> the chart, as chart:push fills it"
D="sha256:$(printf 'a%.0s' $(seq 64))"
helm lint --quiet "${HERE}/../product/chart" --set "product.images.orders=r/shop/orders@${D}"
n="$(helm template x "${HERE}/../product/chart" --set "product.images.orders=r/shop/orders@${D}" | awk '/image: .*@sha256:/ {n++} END {print n+0}')"
[ "$n" = 1 ] || { echo "the chart renders ${n} images by digest, 1 expected" >&2; exit 1; }
echo "==> C2 to C8 planted faults and their controls"
node --test "${HERE}/wrappers.test.mjs" "${HERE}/tasks.test.mjs" "${HERE}/release.test.mjs"
echo "pipelines:check OK"
