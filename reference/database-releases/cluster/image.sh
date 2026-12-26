#!/usr/bin/env bash
# image.sh <folder>: lays out in it what cluster/Dockerfile.dotnet copies. The .NET SDK of this machine only: no cluster.
set -euo pipefail
DR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="${1:?a folder that does not exist yet}"
mkdir "$out"; mkdir "${out}/contract"
dotnet publish "${DR}/dotnet/Dbrel.csproj" -c Release -v quiet --nologo -o "${out}/app" --artifacts-path "${out}.build"
cp "${DR}/builds.json" "${DR}/migrations.json" "${DR}/cluster/Dockerfile.dotnet" "$out/"
cp "${DR}/contract/postgres.sql" "${out}/contract/"
chmod -R a+rX "$out" # the Pod runs as another user
