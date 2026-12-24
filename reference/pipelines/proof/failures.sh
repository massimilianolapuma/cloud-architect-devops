#!/usr/bin/env bash
# Assertions X1 to X4: something is down, or a key is taken away. Needs `up.sh --memory 2m`. Kyverno is
# shared, so while X2 and X3 run every namespace that it covers is affected; down.sh puts it back.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
[ -s "${STATE}/chart" ] || setup_fail "the stage is not set: run up.sh --memory 2m"
trap finish EXIT
watchdog "$(cat "${STATE}/whole")"
GOOD="$(cat "${STATE}/good")"; GOOD2="$(cat "${STATE}/good2")"
MEMORY=120

is_admitted() { ask "$PROD" "$1" >/dev/null; }
is_refused() { ! is_admitted "$1"; }
running() { [ "$(kc -n "$1" get pod "$2" -o jsonpath='{.status.phase}/{.status.containerStatuses[0].restartCount}')" = Running/0 ]; }
start() { # start <namespace> <name> <image>: a Pod that really runs
  pod "$@" | kc create -f - >/dev/null || return 1
  kc -n "$1" wait --for=condition=Ready "pod/$2" --timeout="${LIMIT}s" >/dev/null
}
webhooks() { kc get validatingwebhookconfiguration -o name | grep kyverno-resource || true; }

step "X1 the registry stops"
admitted "X1 control: the image, verified now" "$PROD" "$GOOD"; from=$SECONDS
pm stop -t 1 cad-pipelines-registry >/dev/null
admitted "X1 registry down, signature and provenance verified $((SECONDS - from)) s ago" "$PROD" "$GOOD"
out="$(ask "$PROD" "$GOOD2")" && fail "X1 an image that Kyverno has not verified is admitted"
pass "X1 registry down, an image not verified before: refused"
note "$(echo "$out" | tr '\n' ' ' | cut -c1-400)"
wait_for $((MEMORY + 120)) "the end of the memory" is_refused "$GOOD" || fail "X1 still admitted"
record "X1 the verified image is refused $((SECONDS - from)) s after its verification (memory ${MEMORY} s)"
pm start cad-pipelines-registry >/dev/null; from=$SECONDS
wait_for "$LIMIT" "the registry" is_admitted "$GOOD" || fail "X1 not admitted after the return of the registry"
record "X1 admitted again $((SECONDS - from)) s after the registry is back"

REPOSITORY_TOO=yes apply_policy prod release
wait_for "$LIMIT" "the policy that reads the repository" policy_answers "$PROD" "$(variant x1)" || fail "X1 the policy does not answer"
sleep 5; admitted "X1 control: with a policy that reads the repository in the provenance" "$PROD" "$GOOD"
pm stop -t 1 cad-pipelines-registry >/dev/null
out="$(ask "$PROD" "$GOOD")" && fail "X1 with that policy the verified image is admitted: render.mjs says otherwise"
pass "X1 with that policy, registry down: refused, although verified a moment before"
note "$(echo "$out" | tr '\n' ' ' | cut -c1-400)"
pm start cad-pipelines-registry >/dev/null
apply_policy prod release
wait_for "$LIMIT" "the registry" is_admitted "$GOOD" || fail "X1 not admitted after the return of the registry"
sleep 5

step "X2 Kyverno is out: its replica is gone and the next one finds no node"
start "$PROD" before "$GOOD" || fail "X2 the Pod does not run"
kyverno_outage
out="$(ask "$PROD" "$GOOD")" && fail "X2 a new Pod is admitted without Kyverno"
case "$out" in *"failed calling webhook"*) pass "X2 a new Pod with the good image: refused, the webhook does not answer" ;; *) fail "X2 refused for another reason: ${out}" ;; esac
running "$PROD" before || fail "X2 the running Pod did not go on"
pass "X2 the Pod that ran before goes on"
start kube-system cad-pipelines-probe "$GOOD" || fail "X2 the Pod in kube-system does not start"
kc -n kube-system delete pod cad-pipelines-probe --wait=false >/dev/null
pass "X2 a Pod in kube-system starts"

step "X3 the last resort: the webhook configurations are deleted while Kyverno is down"
UNSIGNED="$(variant last-resort)"
[ -n "$(webhooks)" ] || fail "X3 there is no webhook configuration to delete"
for w in $(webhooks); do kc delete "$w" >/dev/null; note "deleted ${w}"; done
start "$PROD" unsigned "$UNSIGNED" || fail "X3 the unsigned image does not start"
pass "X3 an unsigned image STARTS: the gate is open"

step "X2 and X3 Kyverno comes back"
from=$SECONDS
kyverno_on
wait_for "$LIMIT" "the policies" policy_answers "$PROD" "$UNSIGNED" || fail "X3 the gate did not close"
record "X3 the gate is closed again $((SECONDS - from)) s after the start of Kyverno, which writes its configuration back"
wait_for "$LIMIT" "admission" is_admitted "$GOOD" || fail "X2 the good image is not admitted"
record "X2 the good image is admitted $((SECONDS - from)) s after the start of Kyverno"
running "$PROD" unsigned || fail "X3 the unsigned Pod is gone"
pass "X3 the unsigned Pod that got in goes on running: closing the gate does not remove it"

step "X2 an orderly stop is something else: Kyverno scaled to zero"
kc -n kyverno scale deployment/kyverno-admission-controller --replicas=0 >/dev/null
wait_for "$LIMIT" "the end of Kyverno" kyverno_is_off || fail "X2 Kyverno does not stop"
sleep 3
if [ -z "$(webhooks)" ] && is_admitted "$UNSIGNED"; then record "X2 scaled to zero, Kyverno deletes its webhook configurations: an unsigned image is ADMITTED"
else record "X2 scaled to zero, the webhook configurations stay and new Pods are refused"; fi
from=$SECONDS
kyverno_on
wait_for "$LIMIT" "the policies" policy_answers "$PROD" "$UNSIGNED" || fail "X2 the gate did not close"
record "X2 closed again $((SECONDS - from)) s after the start of Kyverno"

step "X4 the release key is taken out of the policy"
admitted "X4 control: before" "$PROD" "$GOOD"; from=$SECONDS
apply_policy prod other
wait_for "$LIMIT" "a refusal of an image not verified before" policy_answers "$PROD" "$GOOD2" || fail "X4 a good image not verified before is still admitted"
record "X4 an image not verified before is refused $((SECONDS - from)) s after the change"
wait_for $((MEMORY + 120)) "the end of the memory" is_refused "$GOOD" || fail "X4 the verified image is still admitted"
record "X4 the image verified just before the change is refused $((SECONDS - from)) s after it"
running "$PROD" before || fail "X4 the running Pod did not go on"
pass "X4 the Pod that runs with that image goes on"

FINISHED=yes
echo; echo "failures OK, $(($(date +%s) - $(cat "${STATE}/started"))) s since the start of the run"
