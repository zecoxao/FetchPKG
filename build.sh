#!/usr/bin/env bash
# Restore and build the whole solution in Release. Works on Linux and macOS.
set -euo pipefail
cd "$(dirname "$0")"
dotnet restore FetchPkg.sln
dotnet build FetchPkg.sln -c Release --no-restore
