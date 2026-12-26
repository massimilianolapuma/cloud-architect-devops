# shellcheck shell=bash
# P0 (second half) to P5: what Kyverno answers. Sourced by check.sh.
GOOD2="$(cat "${STATE}/good2")"; MIRROR="${REG}/mirror/busybox@$(cat "${STATE}/mirror")"

step "P0, second half: the image signed without a service is admitted, and runs"
admitted "P0 the image of the first half" "$PROD" "$GOOD"
admitted "P0 the second service" "$PROD" "$GOOD2"
pod "$PROD" good "$GOOD" "$MIRROR" | kc create -f - >/dev/null || fail "P0 the Pod is refused"
kc -n "$PROD" wait --for=condition=Ready pod/good --timeout="${LIMIT}s" >/dev/null || { kc -n "$PROD" get events >&2; fail "P0 the Pod does not run"; }
pass "P0 the Pod runs on the node, with an init container from the approved mirror"

step "P1 to P5: variants"
UNSIGNED="$(variant unsigned)"
OTHERKEY="$(variant other-key)"; csign "$OTHER" "$OTHERKEY"; cattest "$OTHER" /w/prov-ours.json "$OTHERKEY"
SIGONLY="$(variant signature-only)"; csign "$KEY" "$SIGONLY"
PROVONLY="$(variant provenance-only)"; cattest "$KEY" /w/prov-ours.json "$PROVONLY"
PROVOTHER="$(variant provenance-other-key)"; csign "$KEY" "$PROVOTHER"; cattest "$OTHER" /w/prov-ours.json "$PROVOTHER"
PROVFOREIGN="$(variant provenance-other-repository)"; csign "$KEY" "$PROVFOREIGN"; cattest "$KEY" /w/prov-foreign.json "$PROVFOREIGN"
SNAPSHOT="$(variant snapshot)"; csign /w/keys/snapshot.key "$SNAPSHOT"; cattest /w/keys/snapshot.key /w/prov-ours.json "$SNAPSHOT"
MIXED="$(variant mixed-keys)"; csign "$KEY" "$MIXED"; cattest /w/keys/snapshot.key /w/prov-ours.json "$MIXED"

refused "P1 an unsigned image" "$SIGNATURE" "$PROD" "$UNSIGNED"
refused "P1 an unsigned image as init container of a good one" "$SIGNATURE" "$PROD" "$GOOD" "$UNSIGNED"
refused "P1 a provenance and no signature" "$SIGNATURE" "$PROD" "$PROVONLY"
t -- cosign verify --key /w/keys/release.pub --insecure-ignore-tlog=true "$PROVONLY" >/dev/null 2>&1 && fail "P1 Cosign takes a provenance for a signature"
pass "P1 the same image: refused by cosign verify too"
refused "P1 an image from elsewhere, by digest" "$SOURCE" "$PROD" "docker.io/library/busybox@${BUSYBOX_IMAGE##*@}"
# An ephemeral container is added to a Pod that runs already.
if out="$(kc -n "$PROD" debug good --image="$UNSIGNED" --profile=restricted -c late -- true 2>&1)"; then fail "P1 an unsigned ephemeral container is admitted"; fi
case "$out" in *"$SIGNATURE"*) pass "P1 an unsigned ephemeral container in a running Pod: refused with \"${SIGNATURE}\"" ;; *) fail "P1 the ephemeral container is refused for another reason: ${out}" ;; esac
# An image can also be mounted as a volume: refused, signed or not.
for image in "$UNSIGNED" "$GOOD"; do
  if out="$(pod "$PROD" x "$GOOD" | jq --arg i "$image" '.spec.volumes += [{name: "extra", image: {reference: $i}}]' | kc create --dry-run=server -f - 2>&1)"; then fail "P1 an image as a volume is admitted: ${image}"; fi
  case "$out" in *"an image as a volume is not allowed"*) ;; *) fail "P1 the image volume is refused for another reason: ${out}" ;; esac
done
pass "P1 an image as a volume: refused, unsigned or signed"
# Whether the refusal comes at the apply of a Deployment, or only when its Pods are made.
if out="$(pod "$PROD" x "$UNSIGNED" | jq '{apiVersion: "apps/v1", kind: "Deployment", metadata: {name: "late", namespace: .metadata.namespace}, spec: {selector: {matchLabels: {app: "late"}}, template: {metadata: {labels: {app: "late"}}, spec: .spec}}}' | kc create --dry-run=server -f - 2>&1)"; then
  record "P1 a Deployment with the unsigned image is accepted: only its Pods are refused"
else
  case "$out" in *"$SIGNATURE"*) record "P1 a Deployment with the unsigned image is refused at its apply" ;; *) fail "P1 the Deployment is refused for another reason: ${out}" ;; esac
fi
refused "P2 signed with another key" "$SIGNATURE" "$PROD" "$OTHERKEY"
# Both policies refuse a tag, and the API server passes on the answer that comes first.
if out="$(ask "$PROD" "${REG}/shop/orders:v1.6.0")"; then fail "P3 the good image by tag is admitted"; fi
case "$out" in *"$SOURCE"* | *"pl-shop-prod-signed failed"*"does not have a digest"*) pass "P3 the good image by tag: refused, it is not named by digest" ;; *) fail "P3 the tag is refused for another reason: ${out}" ;; esac
t -- crane tag "$OTHERKEY" v1.6.0 >/dev/null 2>&1
moved="$(t -- crane digest "${REG}/shop/orders:v1.6.0")"
[ "$moved" = "${OTHERKEY##*@}" ] || fail "P3 the tag did not move"
refused "P3 the tag moved to a foreign image: its new digest" "$SIGNATURE" "$PROD" "${REG}/shop/orders@${moved}"
admitted "P3 the digest that the tag had before" "$PROD" "$GOOD"
refused "P4 a signature without provenance" "$PROVENANCE" "$PROD" "$SIGONLY"
refused "P4 a provenance signed with another key" "$PROVENANCE" "$PROD" "$PROVOTHER"
admitted "P4 our key's provenance of another repository, where the policy does not read it (PROD)" "$PROD" "$PROVFOREIGN"
refused "P4 the same, where the policy reads it (DEV)" "$PROVENANCE" "$DEV" "$PROVFOREIGN"
admitted "P5 the snapshot key in DEV" "$DEV" "$SNAPSHOT"
refused "P5 the snapshot key in PROD" "$SIGNATURE" "$PROD" "$SNAPSHOT"
admitted "P5 the release key in DEV" "$DEV" "$GOOD"
refused "P5 in PROD, the release key's signature with a provenance of the snapshot key" "$PROVENANCE" "$PROD" "$MIXED"
kc -n "$PROD" delete pod good --wait=false >/dev/null
