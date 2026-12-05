#!/usr/bin/env bash
# Publish self-contained, single-file builds of the GUI for one or more runtimes.
#
#   ./publish.sh                 # publish for the current machine's runtime
#   ./publish.sh linux-x64       # publish for one runtime
#   ./publish.sh all             # publish for every supported runtime
#
# Output goes to publish/<rid>/. A self-contained build bundles the .NET runtime,
# so the target machine does not need .NET installed. On Linux the embedded
# PROSPEROPatches browser additionally needs WebKitGTK (libwebkit2gtk) present.
set -euo pipefail
cd "$(dirname "$0")"

ALL_RIDS=(win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64)
# The GUI (FetchPkg) and the console tool (fetchpkg) are published side by side.
PROJECTS=(src/FetchPkg.App/FetchPkg.App.csproj src/FetchPkg.Cli/FetchPkg.Cli.csproj)

case "${1:-host}" in
  all) RIDS=("${ALL_RIDS[@]}") ;;
  host) RIDS=("$(dotnet --info | awk -F'[: ]+' '/RID:/{print $3; exit}')") ;;
  *) RIDS=("$@") ;;
esac

for rid in "${RIDS[@]}"; do
  echo "==> Publishing $rid"
  for project in "${PROJECTS[@]}"; do
    dotnet publish "$project" -c Release -r "$rid" --self-contained true \
      -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:EnableCompressionInSingleFile=true \
      -p:DebugType=embedded \
      -o "publish/$rid"
  done
  echo "    -> publish/$rid  (FetchPkg GUI + fetchpkg CLI)"
done
