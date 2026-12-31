# Identity and routing proof results

Only facts seen in the runs of **2026-12-21** and in the two reruns of **2026-12-22** (one listed under "Commands and outcome", one in its own section) are recorded here.

**On 2026-12-31 it passed with the design's ids `acme` and `globex`**, on a profile made new for it, in the whole `task e2e` at commit `6857e58`: `All 26 assertions passed in 72 s (tenants acme and globex).` (`reference/RESULTS-e2e.md`).

**The runs before that used the tenant ids `idr-acme` and `idr-globex`.** With `acme` and `globex` the task stopped at its guard (exit 2, IR-D9), because `tenant-acme` and `tenant-globex` on the profile belong to `ref:control-plane`. They were not touched, and the profile was not deleted. The tenant id is the only variable of the templates.

## 2026-12-26: under enforced impersonation

`task ref:identity`, commit `a08799e`, 23:41 to 23:44 local time: **exit 0**, `All 26 assertions passed in 73 s (tenants acme and globex).`. Lowest free disk 2,164 MiB. For the first time with the ids of the design: `ref:control-plane` had not run on this profile, so they were free.

## Environment

- **Machine:** Podman machine `cad` (applehv, 6 CPUs, 16 GiB), active, running without Rosetta (no image of this piece needs it).
- **Profile:** minikube `cad`, containerd 2.3.4, Kubernetes v1.37.0, Calico, a node limited to 6 GiB. It was stopped and was started through `reference/testbed/profile.sh`. The control-plane bootstrap and its four tenants were on it during every run.
- **Installed:** Gateway API CRDs v1.6.3, Standard channel (10 CRDs, no other channel); Traefik `docker.io/traefik:v3.7.19`, chart `traefik-42.4.1`; Keycloak and its Operator 26.8.2; `postgres:17`; `curlimages/curl:8.23.0`; the sample image on `node:26.15.1-alpine3.25` with `jose` 6.3.1.
- **Traefik's Pods (PF8):** namespace `edge`, labels `app.kubernetes.io/name=traefik` and `app.kubernetes.io/instance=traefik-edge`; entry point `web` on port 8000.
- **Kube context:** `minikube` before and after.

## Commands and outcome

| Command | Outcome |
|---|---|
| `npm test` in `service/`, against a stub | 40 of 40 failed (`501`), as expected before the code |
| `npm run typecheck`, `npm test` | 40 of 40 passed |
| `task ref:identity` (ids `acme`, `globex`) | **stopped, script exit 2**: `SETUP FAILURE (preflight): namespace tenant-acme exists without the label cad.local/piece=identity: it belongs to another piece and is not touched` |
| `IDENTITY_TENANT_A=idr-acme IDENTITY_TENANT_B=idr-globex task ref:identity`, from clean state, 23:31:29 to 23:34:27 CET | **exit 0**: `All 26 assertions passed in 72 s (tenants idr-acme and idr-globex).` |
| `task ref:identity IDENTITY_TENANT_A=idr-acme IDENTITY_TENANT_B=idr-globex`, 2026-12-22, ended 00:05:30 CET: the ids given as task variables, the way `task e2e` passes them | **exit 0**: `All 26 assertions passed in 73 s (tenants idr-acme and idr-globex).` `task e2e` itself was not run |

An earlier `check.sh` stopped at PF5 on a syntax error of the script under bash 3.2; it was fixed before the runs above. No assertion of the design failed in a run with the piece's own configuration.

## Assertions, as printed by the clean run

```
PASS A0: before the policies, identity-control reaches web in tenant-idr-acme directly: 200, x-refused-by: none
PASS A0b: before the policies, tenant-idr-acme reaches echo in identity-control directly: 200, x-refused-by: none
PASS A1: T_acme on idr-acme.cad.local: 200, x-refused-by: none; the service read tenant=idr-acme from the token and received X-Tenant-Id: idr-acme
PASS A1b: T_globex on idr-globex.cad.local: 200, x-refused-by: none
PASS A1c: T_batch (machine client) on idr-acme.cad.local: 200, x-refused-by: none
PASS A2: T_acme on idr-globex.cad.local: 403, x-refused-by: validator
PASS A2b: T_globex on idr-acme.cad.local: 403, x-refused-by: validator
PASS A2c: T_batch on idr-globex.cad.local: 403, x-refused-by: validator
PASS A3: no token on idr-acme.cad.local: 401, x-refused-by: validator
PASS A4c: T_none on probe.cad.local, token check only: 200, x-refused-by: none
PASS A4d: no token on probe.cad.local: 401, x-refused-by: validator
PASS A4: T_none (no tenant claim) on idr-acme.cad.local: 403, x-refused-by: validator
PASS A5: T_other (tenant=idr-acme, signed by realm other) on idr-acme.cad.local: 401, x-refused-by: validator
PASS A6: route with no filter: T_acme 200, x-refused-by: none; T_globex 403, x-refused-by: service; no token 401, x-refused-by: service
PASS A7: (i) client-sent X-Tenant-Id: idr-globex on idr-acme.cad.local: 200, x-refused-by: none, the service received X-Tenant-Id: idr-acme; (ii) client-sent X-Forwarded-Host: idr-acme.cad.local on idr-globex.cad.local: 403, x-refused-by: validator
PASS A8: directly inside tenant-idr-acme: T_acme 200, x-refused-by: none; T_globex 403, x-refused-by: service; no token 401, x-refused-by: service; T_none 403, x-refused-by: service
PASS A9: T_acme from identity-control directly to web in tenant-idr-acme by ClusterIP: curl exit 28
PASS A12: from tenant-idr-acme: Keycloak's key set 200, x-refused-by: none; echo in identity-control: curl exit 28
PASS A13c: L_ok on forged.cad.local: 200, x-refused-by: none
PASS A13: L_expired: 401, x-refused-by: validator
PASS A14: L_aud (audience other-api): 401, x-refused-by: validator
PASS A15: L_iss (issuer https://other.test): 401, x-refused-by: validator
PASS A16: T_bad (broken signature) on idr-acme.cad.local: 401, x-refused-by: validator
PASS A10: limit 3 per minute, burst 3; 20 requests of T_acme in 1 s: first 200, x-refused-by: none; 3 admitted, 17 got 429, x-refused-by: none (Retry-After: 20 X-Retry-In: 19.743815467s); T_globex on idr-globex.cad.local: 200, x-refused-by: none
PASS A11: alice posts tenant=idr-globex to the account interface: HTTP 204 ; her new token says tenant=idr-acme (control: the same interface changed her first name, HTTP 204); an administrator's change on a throwaway user: idr-acme, then idr-globex
PASS A17: validator scaled to zero: five requests of T_acme on idr-acme.cad.local, each 500, x-refused-by: none; none reached the service (17 requests logged before and after); 200 again with the validator back
```

Waits: W1 1 of 30 tries, W2 1 of 15, W3 2 of 30; after A17 the edge answered `200` again at try 2 of 45.

## The three predictions

| Prediction | Observed |
|---|---|
| A request over the limit gets `429` from Traefik v3.7 | yes (A10): 3 of 20 admitted, 17 got `429` with `Retry-After` and `X-Retry-In`, neither `x-refused-by` header |
| The validator's headers reach the client on a refusal | yes (A3 and every refusal "by the validator") |
| A route with no validator filter is not checked at the edge | yes (A6): the refusals came from the service |

## Observations

- **OB1.** With `scope=organization`, the claim is a list of aliases, `"organization":["idr-acme"]`; without the scope it is absent. The flat `tenant` claim is there in both cases.
- **OB2.** No token, straight after the burst: `401` by the validator, not `429`. The validator runs before the limit.
- **OB3.** With the validator scaled to zero, Traefik answered `500` in 1.0 to 1.3 ms (five requests). A17 asserts the status and that nothing reached the service.
- **OB4.** `Host: idr-acme.cad.local:8080` gave `200`; the validator received `X-Forwarded-Host: idr-acme.cad.local:8080`. **The port is forwarded**, so a validator has to remove it.
- **A11.** Keycloak answered `204` to a user's attempt to set her own `tenant`: it ignored the attribute and reported no error.
- **PF6.** Keycloak 26.8.2 issued the user tokens through a password grant on a test-only client. The realm sets a token lifetime of 3600 s; Keycloak's default was not exercised.

## Does the proof fail when it should

`check.sh` was run against deliberate misconfigurations, each undone afterwards:

| Change | Outcome |
|---|---|
| `authResponseHeaders` removed | exit 1, A1: the service received no `X-Tenant-Id` |
| `trustForwardHeader: true` | exit 0, **A7 still passes** |
| entry point `web` with `forwardedHeaders.insecure: true` | exit 0, A7 passes |
| both of the last two | exit 1, A7: the forged `X-Forwarded-Host` passed the validator, and the service refused (`403`, `x-refused-by: service`) |

So a client's `X-Forwarded-Host` is stopped by two settings, and either is enough: the entry point does not trust forwarded headers (Traefik's default), and `trustForwardHeader` is unset. **A7 passing does not show that `trustForwardHeader` is unset.** Where the entry point is made to trust forwarded headers, `trustForwardHeader` is the only one left. `forwardedHeaders.trustedIPs` was not tried.

## Memory

Node container (`podman stats`, limit 6.442 GB), clean run: 3.115 GB before `up.sh`, 4.287 GB after it, 4.423 GB at the end of `check.sh`, next to the control-plane bootstrap. No Pod was `Pending` or `OOMKilled`; no container restarted.

## Left on the cluster

`down.sh` removed the five namespaces, the Traefik release and the Keycloak Operator's cluster roles. The CRDs of Gateway API, Traefik and Keycloak, and the sample image, stay.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece last, with the ids `idr-acme` and `idr-globex`: `All 26 assertions passed in 74 s`. An earlier `task e2e` of the same day stopped here, because the Kyverno policy `require-limits` refused the tenant workloads, which had no CPU limit; `tenants/tenant.yaml` sets one now. With the validator down the five `500` answers took 1.9 to 4.3 ms. The node container was at 5.29 GB of 6.44 GB at the end. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Not exercised live

- A validator fit for production: latency, throughput, a validator that hangs (only one that is absent was tried), several replicas, key rotation, Keycloak down.
- On the routes keyed by Keycloak: an expired token, another audience, another issuer signed by a trusted key. A13 to A15 ran against `validator-local`, the same image with a local key set.
- RKE2's bundled Traefik (chart, DaemonSet, hardened image), MetalLB, ServiceLB; AKS and GKE, their managed CRDs and load balancers; any Azure or Google Cloud service.
- Envoy Gateway, the alternative, and every other gateway.
- The admission policy that refuses a route without the validator filter (A6 shows the hole, not the control), and a NetworkPolicy in front of the validator.
- TLS, certificates, DNS records; a premium tenant's dedicated cluster or realm; custom domains.
- Rate-limit counters shared through Redis or across several Traefik instances; limits by client address; a flood of invalid tokens.
- Brokering to a customer's identity provider and how `tenant` is set for a brokered user; browser sign-in; default token lifetimes; revocation; Keycloak with a production database and several replicas.
- The .NET and Python validators; token exchange and an audience per service.

A result on Calico and vanilla Kubernetes does not prove the managed platforms.
