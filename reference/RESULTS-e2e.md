# `task e2e`: every piece in one run

**2026-12-31, 15:06 to 2027-01-01, 00:00 local time, commit `6857e58`: exit 0 in 32,070 s (8 h 54 min).** One Mac, the Podman machine `cad` (applehv with Rosetta, 6 CPUs, 16 GiB, 60 GB disk), the minikube profile `cad`, one node. Nobody helped. Only what this run and the four runs before it showed is recorded here; the `RESULTS.md` of each piece holds the detail of each assertion. The run of 2026-12-22, with the eight pieces of phase 1, is in `RESULTS-phase-1.md`.

## Pieces, in the order of the run

A row in italics is a profile that was deleted and made again. The times are rounded to the minute; the free disk of the machine was measured about every 40 s.

| Piece | Result | About | Lowest free disk |
|---|---|---|---|
| `ref:isolation` | `All isolation checks passed (P1-P6, W1, W2, A0-A6).` | 3 min | 8,126 MiB |
| `ref:tenant-data` | `All tenant-data checks passed (P1-P15, B1-B2, Q1-Q10, M1-M4).` | 1 min | 7,624 MiB |
| `services:test:db` | 82 tests of the service, 64 of the provisioner | 1 min | 7,955 MiB |
| `ref:gitops-bootstrap` | `All 25 bootstrap assertions passed.`, and the 6 cluster tests of the provisioning Job | 6 min | 4,339 MiB |
| `ref:control-plane` | `All 20 control-plane assertions passed.` | 74 min | 2,681 MiB |
| *new profile* | | | |
| `ref:tenant-releases` | preflight and E1 to E5 passed, E6 recorded, in 1,368 s | 24 min | 5,023 MiB |
| `ref:operator-access` | `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 632 s.` | 11 min | 4,290 MiB |
| *new profile* | | | |
| `ref:identity`, with the ids `acme` and `globex` | `All 26 assertions passed in 72 s` | 5 min | 6,841 MiB |
| *new profile* | | | |
| `ref:isolation`, for Kyverno | as above | 2 min | 8,377 MiB |
| `ref:gitops-promotion` | `G1 to G11 passed, in 3576 s` | 62 min | 3,292 MiB |
| `ref:pipelines` | 40 assertions passed, 2 observations recorded | 3 min | 3,212 MiB |
| *no profile: containers only* | | | |
| `ref:database-releases` | 25 checks of the drivers' TLS and 152 cases: PostgreSQL 72 (36 for each stack), SQL Server 40, MongoDB 40 | 11 min | 9,879 MiB |
| `ref:service-contracts` | K4 11 of 11, `46 of 46 cases passed` | 3 min | 10,228 MiB |
| *new profile* | | | |
| `ref:tenant-recovery` | `R1 to R10 passed in 702 s` | 17 min | 3,109 MiB |
| `ref:provider-migration-records` | 16 cases | 7 min | 4,917 MiB |
| `ref:provider-migration-jobs` | 15 cases | 6 min | 4,673 MiB |
| *new profile* | | | |
| `ref:database-releases-cluster` | L8 with the Python image in 1,696 s; L8 with .NET in 1,881 s; L9 with .NET in 1,177 s | 93 min | 3,406 MiB |
| `ref:product-application` | 6 cases | 29 min | 3,489 MiB |
| `ref:product-changeover` | X1 to X3, 3 cases | 28 min | 3,095 MiB |
| *new profile* | | | |
| `ref:provider-migration-source` | 18 cases in 2,248 s | 42 min | 4,001 MiB |
| *new profile* | | | |
| `ref:provider-migration-target` | 13 cases in 2,061 s | 38 min | 3,982 MiB |
| *new profile, twice* | | | |
| `ref:platform-recovery` | `P1 to P3 passed in 2339 s`, with the 25 assertions of the bootstrap on the rebuilt platform | 51 min | 3,640 MiB |

Measured once, not targets: `202` to `ready` in 208 s for three tenants and 239 s for the fourth; the tier change of `acme` refused writes for 82.7 s, for 26 MB.

## The four runs before it, and what they changed

1. **`563491a`, in the night of 2026-12-30 to 31**, stopped at `ref:identity`: the machine's disk was full, and the image of Keycloak had no room. The profile is now made again between the parts.
2. **`89c914d`, 2026-12-31, 09:10 to 12:49**, stopped at `ref:tenant-recovery`: Argo CD had not read a new public key (`reference/gitops/bootstrap/keyring.sh` says why). The scripts now look whether it has, and restart the repo-server once if not. Did not happen in the run above.
3. **`cebe0f8`, 13:16 to 14:54**, was ended in `ref:tenant-releases` by the limit that the starter of these runs sets for free disk, 2,560 MiB. No assertion had failed. The profile is now made again before that piece too, and the limit was set to 2,048 MiB.
4. **`4d8124a`, 14:56 to 15:03**, stopped at `ref:gitops-bootstrap`: the id of the key that signs production releases was `0017435890856602`. Without quotes YAML read it as a number, and Argo CD refused the AppProject. An id is 16 random hexadecimal characters, so about one in 1,800 has only digits. The ids are quoted now, and `reference/testbed/key-ids.test.mjs` checks it. On the same cluster, with the same key, `up.sh` then ended well.

## What this run does not show

- The tasks whose names end in `-failures`. They run on request, and `task e2e` leaves them out.
- A move of a tenant between two clusters. The other hub is a service without a cluster in one half and a stand-in in the other.
- Anything on a cloud, on more than one node, or on RKE2.
