#!/usr/bin/env bash
# Dedicated Podman machine for the project test bed.
#   machine.sh status   read-only; exit 0 only when machine "cad" is the running one;
#                       warns (still exit 0) when it runs without Rosetta
#   machine.sh rosetta  read-only; exit 0 only when "cad" is running with Rosetta
#   machine.sh init     create "cad" (applehv + Rosetta) if missing; never starts,
#                       stops, removes or switches any machine
# The user swaps machines by hand; nothing here does it.
#
# Rosetta is decided at every start, not only at init: `podman machine start`
# copies `[machine] rosetta` from the active containers.conf into the machine
# (Podman 6.1.4, pkg/machine/applehv/stubber.go, StartVM), and the default is
# false. A plain `podman machine start cad` therefore turns Rosetta off; the
# start command printed below passes the project's override file.
set -euo pipefail

MACHINE="cad"
CPUS=6
MEMORY_MIB=16384
DISK_GIB=60
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROSETTA_CONF="${HERE}/containers.rosetta.conf"
START_CMD="CONTAINERS_CONF_OVERRIDE=\"${ROSETTA_CONF}\" podman machine start ${MACHINE}"

rosetta_on() {
  [ "$(podman machine inspect "$MACHINE" --format '{{.Rosetta}}' 2>/dev/null)" = "true" ]
}

print_rosetta_fix() {
  echo "machine \"${MACHINE}\" is running WITHOUT Rosetta: amd64-only images (SQL Server) will not run"
  echo "to turn it on: podman machine stop ${MACHINE} && ${START_CMD}"
}

# Prints "<name> <running>" per machine; a trailing "*" marks the default one.
list_machines() {
  podman machine list --format '{{.Name}} {{.Running}}' | sed 's/\*//'
}

cmd_status() {
  local lines running
  lines="$(list_machines)"
  if ! printf '%s\n' "$lines" | awk -v m="$MACHINE" '$1 == m { f = 1 } END { exit !f }'; then
    echo "project machine \"${MACHINE}\" is not active"
    echo "machine \"${MACHINE}\" does not exist (run: task machine:init)"
    return 1
  fi
  running="$(printf '%s\n' "$lines" | awk '$2 == "true" { print $1 }')"
  if [ "$running" = "$MACHINE" ]; then
    echo "project machine \"${MACHINE}\" is active"
    rosetta_on || print_rosetta_fix
    return 0
  fi
  echo "project machine \"${MACHINE}\" is not active"
  if [ -z "$running" ]; then
    echo "no Podman machine is running"
  else
    echo "running machine: $(printf '%s' "$running" | tr '\n' ' ')"
  fi
  return 1
}

cmd_init() {
  if list_machines | awk -v m="$MACHINE" '$1 == m { f = 1 } END { exit !f }'; then
    echo "machine \"${MACHINE}\" already exists; nothing changed"
    return 0
  fi
  [ -f "$ROSETTA_CONF" ] || { echo "missing ${ROSETTA_CONF}" >&2; return 1; }
  CONTAINERS_CONF_OVERRIDE="$ROSETTA_CONF" podman machine init "$MACHINE" \
    --provider applehv --cpus "$CPUS" --memory "$MEMORY_MIB" --disk-size "$DISK_GIB"
  if [ "$(podman machine inspect "$MACHINE" --format '{{.Rosetta}}')" != "true" ]; then
    echo "machine \"${MACHINE}\" was created WITHOUT Rosetta; remove it and investigate" >&2
    return 1
  fi
  echo "machine \"${MACHINE}\" created (applehv, Rosetta, ${CPUS} CPUs, ${MEMORY_MIB} MiB, ${DISK_GIB} GB), not started."
  echo "Stop your current machine and run: ${START_CMD}"
}

cmd_rosetta() {
  cmd_status >/dev/null || { cmd_status || true; return 1; }
  if rosetta_on; then
    echo "machine \"${MACHINE}\" runs with Rosetta"
    return 0
  fi
  print_rosetta_fix
  return 1
}

case "${1:-}" in
  status) cmd_status ;;
  rosetta) cmd_rosetta ;;
  init) cmd_init ;;
  *) echo "usage: machine.sh status|rosetta|init" >&2; exit 2 ;;
esac
