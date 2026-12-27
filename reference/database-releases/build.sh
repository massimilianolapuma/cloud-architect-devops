#!/usr/bin/env bash
# Builds the programs for this machine into the state folder: Python packages, .NET, Node packages.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
mkdir -p "$STATE"
want() { local e; for e in "${ENGINES[@]}"; do [ "$e" = "$1" ] && return 0; done; return 1; }
ENGINES=("$@")
# --reinstall: macOS removes old files from the temporary folder one by one, and uv looks at the list of packages only.
if want postgres; then UV_PROJECT_ENVIRONMENT="${STATE}/python" uv sync --quiet --frozen --reinstall --project "${DR}/python"; fi
if want postgres || want sqlserver; then
  dotnet publish "${DR}/dotnet/Dbrel.csproj" -c Release -v quiet --nologo -o "${STATE}/dotnet" --artifacts-path "${STATE}/dotnet-build"
fi
if want mongodb; then
  mkdir -p "${STATE}/node"; cp "${DR}/typescript/package.json" "${DR}/typescript/package-lock.json" "${STATE}/node/"
  # From inside the folder: with --prefix and a path through a link (/var on macOS) npm ci refused.
  (cd -P "${STATE}/node" && npm ci --silent --no-audit --no-fund)
fi
