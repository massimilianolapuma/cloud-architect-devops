# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of records.sh, jobs.sh, fit.sh and down.sh. Sourced, never run. Containers only: no cluster, no minikube.
# Every podman call names the connection cad. Everything made here has the label below and a name that begins with
# cad-pm-, and nothing else is ever touched.
PM="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${PM}/../.." && pwd)"
MACHINE="cad"
LABEL=cad.piece=provider-migration
# shellcheck source-path=SCRIPTDIR source=versions.sh
. "${PM}/versions.sh"
umask 077

pm() { podman --connection "$MACHINE" "$@"; }
step() { STEP="$*"; echo; echo "==> $* ($(date +%H:%M:%S))"; }
note() { echo "  $*"; }
refuse() { echo "REFUSED: $*" >&2; exit 3; }
setup_fail() { echo "SETUP FAILURE: $*" >&2; exit 1; }
STEP=start

# --- the one lock of the machine, in the main checkout: `.work/` is not in Git, and a worktree has none of its own ---
LOCK="${CAD_LOCK:-$(cd "$(git -C "$ROOT" rev-parse --path-format=absolute --git-common-dir)/.." && pwd)/.work/cad.lock}"
HELD=no
take_lock() { # take_lock <what runs>. It does not wait: whoever holds the machine decides when it is free
  [ -d "$(dirname "$LOCK")" ] || setup_fail "there is no folder for the lock: ${LOCK}"
  if ! (set -C; echo "provider-migration $$: $1, since $(date '+%Y-%m-%d %H:%M:%S')" > "$LOCK") 2>/dev/null; then
    refuse "the machine is in use: $(cat "$LOCK" 2>/dev/null)"
  fi
  HELD=yes
}
give_lock() { # only its own
  if [ "$HELD" = yes ] && grep -q "^provider-migration $$:" "$LOCK" 2>/dev/null; then rm -f "$LOCK"; fi
  HELD=no
}
require_machine() { bash "${ROOT}/reference/testbed/podman/machine.sh" status || refuse "the project machine cad is not the running one (CLAUDE.md)"; }

# --- room ---------------------------------------------------------------------------------------------------
FLOOR=2048 # MiB that stay free, always
free_mib() { podman machine ssh "$MACHINE" 'df -m --output=avail /var | tail -n 1' </dev/null 2>/dev/null | tr -dc 0-9; }
free_memory_mib() { podman machine ssh "$MACHINE" "awk '/^MemAvailable/ {print int(\$2/1024)}' /proc/meminfo" </dev/null 2>/dev/null | tr -dc 0-9; }
room() { # room <MiB that the next step writes> <what>
  local free; free="$(free_mib)"
  [ -n "$free" ] || setup_fail "the free disk of the machine cannot be read"
  note "free disk: ${free} MiB; ${2} may take $1, and ${FLOOR} stay free"
  [ "$free" -ge $(($1 + FLOOR)) ] || refuse "not enough disk for: $2"
}

# --- what is ours -------------------------------------------------------------------------------------------
ours() { # ours <containers|volumes|networks|secrets|images>: the names with our label
  case "$1" in
    containers) pm ps -a --filter "label=${LABEL}" --format '{{.Names}}' ;;
    volumes) pm volume ls --filter "label=${LABEL}" --format '{{.Name}}' ;;
    networks) pm network ls --filter "label=${LABEL}" --format '{{.Name}}' ;;
    secrets) pm secret ls --filter "name=cad-pm-" --format '{{.Name}}' ;; # Podman cannot filter secrets by label
    # A build that takes the name of the one before leaves that one without a name, with our label.
    images) pm images --filter "label=${LABEL}" --format '{{.Repository}}:{{.Tag}} {{.ID}}' | sed -e 's/^<none>:<none> /untagged:/' -e 's/ .*//' ;;
    *) return 2 ;;
  esac
}
nothing_there() {
  local kind left
  for kind in containers networks secrets; do
    left="$(ours "$kind")"
    [ -z "$left" ] || refuse "there is something of an earlier run (${kind}: $(echo "$left" | tr '\n' ' ')): run down.sh first"
  done
}
remove_ours() { # images only with --images: they are built again in minutes
  local kind name
  for kind in containers volumes networks secrets $([ "${1:-}" != --images ] || echo images); do
    while IFS= read -r name; do
      case "$name" in
        "") continue ;;
        cad-pm-* | localhost/cad-pm/* | untagged:*) ;;
        *) echo "left alone, its name is not ours: ${kind} ${name}" >&2; continue ;;
      esac
      case "$kind" in
        containers) pm rm -f -v "$name" >/dev/null ;;
        volumes) pm volume rm "$name" >/dev/null ;;
        networks) pm network rm "$name" >/dev/null ;;
        secrets) pm secret rm "$name" >/dev/null ;;
        images) pm rmi "${name#untagged:}" >/dev/null ;;
      esac
      echo "removed ${kind%s} ${name}"
    done <<EOF_OURS
$(ours "$kind")
EOF_OURS
  done
}

# --- one run ------------------------------------------------------------------------------------------------
# secret <name>: standard input into one of Podman's secrets. Nothing of it is in an argument or in `podman inspect`.
secret() { pm secret create --label "$LABEL" "cad-pm-$1" - >/dev/null; }
random() { openssl rand -hex 24 | tr -d '\n'; }
published() { pm port "$1" "$2/tcp" | head -n 1 | sed 's/.*://'; }
wait_for() { # wait_for <seconds> <what> <command...>
  local end=$((SECONDS + $1)) what="$2"; shift 2
  until "$@" >/dev/null 2>&1; do [ "$SECONDS" -lt "$end" ] || { echo "TIMEOUT: ${what}" >&2; return 1; }; sleep 1; done
}
# macOS has no `timeout`. A run that hangs would keep the machine from everybody.
limited() { perl -e 'alarm shift; exec @ARGV or die "$ARGV[0]: $!\n"' "$@"; }
WORK=""
FINISHED=no
MINE=no # from here on what has our label is of this run
finish() { # bash 3.2 can end with 0 when a trap is set and the script stopped early: say so
  local rc=$?
  trap - EXIT INT TERM
  if [ "$MINE" = yes ]; then
    if [ "$rc" != 0 ] && [ "${CAD_KEEP:-0}" = 1 ]; then echo "CAD_KEEP=1: the containers stay, down.sh removes them" >&2; else remove_ours >/dev/null || rc=1; fi
  fi
  give_lock
  if [ -n "$WORK" ]; then rm -rf "$WORK"; fi
  if [ "$FINISHED" != yes ] && [ "$rc" = 0 ]; then rc=1; fi
  case "$rc" in 0 | 3) ;; *) echo "FAIL: stopped at: ${STEP}" >&2 ;; esac # 3: refused, and it said why
  exit "$rc"
}
begin() { # begin <what runs> <MiB it may take>
  trap finish EXIT
  trap 'exit 130' INT TERM
  take_lock "$1"
  require_machine
  room "$2" "$1"
  nothing_there
  MINE=yes
  WORK="$(mktemp -d "${TMPDIR:-/tmp}/cad-pm.XXXXXX")" # mode 700
}
