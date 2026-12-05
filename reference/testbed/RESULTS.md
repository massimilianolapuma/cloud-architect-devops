# Local test bed results

Observed with `task testbed:smoke` (script: `smoke.sh`). Only facts seen in a
run are recorded here. The run of 2026-12-05 on the dedicated machine `cad` is
the current one: it is the only one made with the SQL Server image the script
now pins. The runs of 2026-12-04 on `cad`, with the full record of the
environment and of the findings, and the run of 2026-11-10 on the user's
default machine are kept below.

## Run of 2026-12-05 on machine `cad`, SQL Server image pinned (current)

`smoke.sh` used the floating tag `mcr.microsoft.com/mssql/server:2022-latest`.
Between 2026-12-04 and 2026-12-05 that tag moved from build 16.0.4325.4 (CU28)
back to 16.0.4315.2 (see `reference/tenant-data/RESULTS.md`, runs 13 and 14),
and on 2026-12-05 the registry held no `2022-CU28` tag. The script now pins
`mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04`, which on that
day had the same digest as `2022-latest`
(`sha256:11927f5edc5122658e90b3a80ee36e8aef779310bf771415c1d89271859c73fd`).

One run, same machine, Podman, minikube, Kubernetes and Calico as on
2026-12-04, Rosetta on: `task testbed:smoke`, 16:15:38 to 16:19:17, exit 0,
"All 7 assertions passed (cni=calico, sqlserver=amd64+rosetta)". The cluster
was created by the run (no profile `cad` before it).

| # | Assertion | Result |
|---|-----------|--------|
| 1 | `minikube start -p cad` with Calico | PASS |
| 2 | `t-a` -> Service in `t-b` succeeds without policy | PASS (first success after 0 s) |
| 3 | After default-deny ingress in `t-b`, same request fails with curl exit 28; after deleting the policy it succeeds again | PASS (exit code 28, then success) |
| 4 | `postgres:17` answers `SELECT 1` | PASS |
| 5 | `mongo:8` answers `ping` | PASS |
| 6 | `mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04` (`linux/amd64`) answers `SELECT 1` | PASS; `binfmt_misc` entries `qemu-aarch64_be qemu-i386 qemu-i486 register rosetta status` |
| 7 | Free memory with cluster and three databases | PASS (figures below) |

`free -m` in the machine:

    total 15941  used 2956  free 4349  buff/cache 8907  available 12984

`podman stats`: minikube node `cad` 733.2 MB (limit 6.442 GB),
`cad-smoke-postgres` 20.91 MB, `cad-smoke-mongo` 114.2 MB, `cad-smoke-mssql`
980.5 MB. `task testbed:down` then exited 0 (16:19:57) and removed the three
containers and the profile `cad`.

## Runs of 2026-12-04 on machine `cad`

### Environment

- macOS 27.2.1 arm64; Podman 6.1.4 (client and server), machine `cad`
  (applehv, 6 CPUs, 16384 MiB, 60 GB disk, Fedora CoreOS 44.20260928.3.2,
  kernel 7.2.7, aarch64 guest), rootless connection `cad`.
- minikube v1.39.0, kubectl client v1.37.3.
- Cluster: profile `cad`, driver podman (rootless), containerd 2.3.4,
  Kubernetes v1.37.0, `--memory=6g --cpus=4`, CNI Calico (node image
  `quay.io/calico/node:v3.32.2`).
- Databases: PostgreSQL 17.12 (aarch64), MongoDB 8.3.17, SQL Server 2022
  RTM-CU28 16.0.4325.4 (`mcr.microsoft.com/mssql/server:2022-latest`, amd64).

### Assertions

Two runs on the same day. The first ran with Rosetta off in the machine (see
"Rosetta is decided at every start"); the second with Rosetta on.

| # | Assertion | Run 1, 16:51, Rosetta off | Run 2, 17:10, Rosetta on |
|---|-----------|---------------------------|--------------------------|
| 1 | `minikube start -p cad` with Calico | PASS | PASS (node Ready, age 31 s) |
| 2 | `t-a` -> Service in `t-b` succeeds without policy | PASS (first success after 0 s) | PASS (first success after 0 s) |
| 3 | After default-deny ingress in `t-b`, same request fails with curl exit 28; after deleting the policy it succeeds again | PASS (exit code 28, then success) | PASS (exit code 28, then success) |
| 4 | `postgres:17` answers `SELECT 1` | PASS | PASS |
| 5 | `mongo:8` answers `ping` | PASS | PASS |
| 6 | SQL Server 2022 (`linux/amd64`) answers `SELECT 1` | FAIL (container exit 139) | PASS |
| 7 | Free memory with cluster and three databases | NOT REACHED | PASS (figures below) |

Run 1: `task testbed:smoke` exited non-zero, 16:51:40 to 16:54:01, images
pulled. Run 2: exit 0, "All 7 assertions passed (cni=calico,
sqlserver=amd64+rosetta)", 17:10:19 to 17:11:23, images already in the machine.
After each run `task testbed:down` removed the three containers and the
minikube profile `cad`; `podman --connection cad ps -a` then listed nothing.

### SQL Server

- Run 1, under QEMU: the container exits with code 139 right after start
  (`/opt/mssql/bin/launch_sqlservr.sh: line 28: 9 Segmentation fault (core
  dumped)`). The machine's `binfmt_misc` held `qemu-x86_64` and no `rosetta`.
  This is the same failure as on 2026-11-10 in the `libkrun` machine.
- Run 2, under Rosetta: `SELECT 1` answers `1`. `binfmt_misc` entries:
  `qemu-aarch64_be qemu-i386 qemu-i486 register rosetta status` (no
  `qemu-x86_64`). The process list of the container shows
  `/mnt/rosetta /opt/mssql/bin/sqlservr`.

### Memory (assertion 7, run 2: cluster and three databases up)

`free -m` in the machine:

    total 15941  used 2572  free 9282  buff/cache 4329  available 13369

`podman stats`: minikube node `cad` 696.8 MB (limit 6.442 GB),
`cad-smoke-postgres` 21.61 MB, `cad-smoke-mongo` 115 MB, `cad-smoke-mssql`
984.4 MB. After `task testbed:down`: available 15282 MiB.

The cluster in this measure runs only Calico and one nginx Pod. Argo CD,
Keycloak, OpenBao and the operators that later phases add are not measured.

### Findings that shape later phases

- **Rosetta is decided at every start, not at init.** `podman machine start`
  copies `[machine] rosetta` from the active `containers.conf` into the
  machine (Podman 6.1.4, `pkg/machine/applehv/stubber.go`, `StartVM`), and the
  default is false. `cad` was created with Rosetta, was started with a plain
  `podman machine start cad`, and came up with `"Rosetta": false` (run 1).
  Stopped and started again with
  `CONTAINERS_CONF_OVERRIDE=<repo>/reference/testbed/podman/containers.rosetta.conf podman machine start cad`
  it came up with Rosetta (run 2). The user's own `containers.conf` was not
  changed. `machine.sh init` and `machine.sh status` now print that start
  command; `machine.sh rosetta` exits 1 when Rosetta is off, and `smoke.sh`
  refuses to start in that case.
- Rule for `task e2e`: on `cad` one 6 GiB cluster and the three databases run
  together and leave about 13 GiB available. The rule of 2026-11-10 (one
  cluster and at most two databases, no SQL Server) no longer applies on this
  machine. What the cluster holds in later phases still has to be measured.
- Pod DNS: the script still uses absolute Service names (trailing dot).
  Relative names were not tried again in this run, so the finding of
  2026-11-10 is neither confirmed nor withdrawn for `cad`.
- minikube runs in the rootless connection `cad` (`CONTAINER_CONNECTION=cad`,
  `MINIKUBE_ROOTLESS=true`); the databases run in the same connection. The
  split between a rootless and a root connection described on 2026-11-10 does
  not exist on this machine.
- The kube contexts `dol-lab-aks` and `minikube` and the minikube profile
  `minikube` were not touched; the context `cad` exists only while the test
  bed is up.

## Run of 2026-11-10 on machine `podman-machine-default` (history)

Superseded by the run above. Kept as it was written.

### Environment

- macOS arm64; Podman 6.1.4, machine `podman-machine-default` (libkrun, 9 CPUs,
  7349 MiB RAM, 4 KiB pages, aarch64 guest).
- minikube v1.39.0, kubectl client v1.37.2.
- Cluster: profile `cad`, driver podman (rootless), containerd 2.3.4,
  Kubernetes v1.37.0, `--memory=3g --cpus=2`, CNI Calico (node image
  `quay.io/calico/node:v3.32.2`). Cilium was not needed and was not tried.
- Databases: PostgreSQL 17.11 (aarch64), MongoDB 8.3.13, SQL Server
  `mcr.microsoft.com/mssql/server:2022-latest`.

### Assertions

| # | Assertion | Result |
|---|-----------|--------|
| 1 | `minikube start -p cad` with Calico | PASS (about 1 to 2 minutes; Ready after 54 s to 92 s) |
| 2 | `t-a` -> Service in `t-b` succeeds without policy | PASS (first success after 1 s) |
| 3 | After default-deny ingress in `t-b`, same request fails with curl exit 28 (timeout); after deleting the policy it succeeds again | PASS (exit code 28, then success after policy removal) |
| 4 | `postgres:17` answers `SELECT 1` | PASS |
| 5 | `mongo:8` answers `ping` | PASS |
| 6 | SQL Server 2022 answers `SELECT 1` | FAIL in both modes |
| 7 | Free memory with cluster and three databases | NOT REACHED (see below) |

Conclusion for the test bed: Calico enforces NetworkPolicy on this machine.
The script requires curl exit code 28 under the policy and a successful
request again after the policy is deleted, so the timeout is attributable to
the policy and not to a DNS, kubectl or pod fault.

### SQL Server

- The image has no arm64 variant: `docker image inspect` reports
  `amd64`. So "native" and `--platform linux/amd64` ran the same emulated image.
- Both attempts: the container exits with code 139 right after start
  (`launch_sqlservr.sh: line 28: Segmentation fault (core dumped)`), so
  `sqlcmd` never connected. No substitute was tried; the choice is open.

### Memory (assertion 7 not reached; measured with cluster + PostgreSQL + MongoDB, no SQL Server)

`free -m` in the Podman machine, with the user's own `minikube` profile also
running plus three unrelated containers:

    total 7349  used 5286  free 158  buff/cache 2143  available 2062

`docker stats`: user's `minikube` container 3.713 GiB (limit 6 GiB),
`cad-smoke-postgres` 23.9 MiB, `cad-smoke-mongo` 117.6 MiB. Before starting
this test bed the same machine showed available 2890 MiB with the user's
profile running.

### Findings that shape later phases

- Rule for `task e2e`: on this 7.3 GiB machine, with another minikube profile
  already running, one 3 GiB cluster plus PostgreSQL plus MongoDB fits and
  leaves about 2 GiB available. Run one cluster and at most those two
  databases together; do not plan to run SQL Server alongside until it starts
  at all (see above) and its memory is measured. A SQL Server container
  needs roughly 2 GiB by vendor guidance (not measured here).
- Pod DNS: the host search domain leaks into pod `resolv.conf`. With musl-based
  `curlimages/curl`, relative names such as `web.t-b.svc.cluster.local`
  timed out (resolving) even after minutes, because the upstream SERVFAILed on
  the search-domain expansions. Absolute names (trailing dot, e.g.
  `web.t-b.svc.cluster.local.`) worked immediately. Tests must use absolute
  names or pod/Service IPs.
- minikube is configured rootless (`MINIKUBE_ROOTLESS=true` in its global
  config) but, in the run that failed first, `podman info` on the default
  connection reported rootless=false, so `minikube start` failed with "does
  not seem rootless". The script and `testbed:down` therefore set
  `CONTAINER_CONNECTION=podman-machine-default` for minikube only (the `cad`
  cluster runs in the rootless connection); `docker` containers run in the
  root connection.

### Incident: Podman default connection changed during this task

- Before: `podman system connection list` showed no connection as default
  (both `Default` false). The user's `minikube` container was visible through
  plain `podman ps` and the `docker` CLI (root connection).
- Run during debugging (mistake): `podman system connection default
  podman-machine-default`. Effect: the default became the rootless connection
  and `minikube profile list` reported the user's `minikube` profile as
  errored (its container is in the root connection). The container itself was
  never stopped.
- Attempted to unset the default by editing
  `~/.config/containers/podman-connections.json`; that was denied and not
  done. Then ran `podman system connection default podman-machine-default-root`
  to restore the earlier behavior.
- Now: `podman-machine-default-root` is marked default (`true`); it was unset
  originally. Behavior matches the original (root), but the stored setting is
  not identical to the original unset state. The user has been informed.

- `task testbed:smoke` does not depend on `doctor`: `doctor` currently exits 1
  (unrelated broken `drawio`), which would block it.
