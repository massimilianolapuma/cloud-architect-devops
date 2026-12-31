# Tenant identity and routing: the proof

Shows that a tenant's token opens that tenant's host and no other: the check is made at the gateway (Traefik Proxy calling a ForwardAuth validator) and again in the service. Design: `.work/identity-routing/design.md`, "Planned runnable piece" (ADR 0007). What was observed, and with which tenant ids: `RESULTS.md`.

**The validator in `service/` is a sample that shows the mechanism, not the platform's validator**: one replica, no load test, no hardening.

## Run it

```
task ref:identity          # down, up, check, down; about 3 minutes with the images cached
```

By hand: `bash reference/identity/up.sh`, then `check.sh` (repeatable), then `down.sh`. A failed `check.sh` leaves everything up to look at.

`check.sh` exits 0 when all 26 assertions pass, 1 at the first failed assertion, 2 on a setup error. Through `task` any failure is a non-zero exit of go-task's own; the script's code is in its message.

## Prerequisites

- Podman machine `cad` running (`task machine:status`). The scripts start no machine. They start the minikube profile `cad` if it is stopped.
- On the Mac: `kubectl`, `helm`, `minikube`, `podman`, `jq`, `openssl`, Node.js 26, network access for the images, the charts and the manifests pinned in `versions.sh`.
- **The names `tenant-acme` and `tenant-globex` free.** `ref:control-plane` leaves namespaces with the same names. The piece touches only namespaces labelled `cad.local/piece=identity` and stops with exit 2 if one of its names exists without the label. Either recreate the profile (`task testbed:down`, which deletes everything in it), or run with other ids:

  ```
  IDENTITY_TENANT_A=idr-acme IDENTITY_TENANT_B=idr-globex task ref:identity
  ```

## What is here

| Path | Holds |
|---|---|
| `versions.sh`, `lib.sh` | the pins; shared helpers |
| `up.sh`, `check.sh`, `down.sh` | setup, assertions, teardown |
| `service/` | one Node/TypeScript image (`jose`) in three modes, `service`, `validator`, `echo`; unit tests: `npm ci && npm test` |
| `gateway/` | namespaces, Traefik's Helm values, the Gateway, the two validators |
| `tenants/` | what one tenant has: service, two `Middleware`, `HTTPRoute`; the NetworkPolicies. The tenant id is the only variable |
| `keycloak/` | database, Keycloak, realm `cad` and the untrusted realm `other` |
| `fixtures/` | the caller, the `echo` backend, a route left open on purpose, the script that mints test tokens |

The files with `__NAME__` placeholders are rendered by `lib.sh`; do not apply them as they are.

`down.sh` keeps the CRDs of Gateway API, Traefik and Keycloak, because deleting a CRD deletes every object of its kind in the cluster. Passwords are made per run and live in Secrets of the namespace `keycloak`; tokens reach `curl` on standard input, so they are not in the API server's audit log.
