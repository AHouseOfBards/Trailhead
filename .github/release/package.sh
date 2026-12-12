#!/bin/sh
# Packages the release zip from a production build: the plugin, the libraries it brings, and meta.json.
#   sh .github/release/package.sh <build output dir> <zip path>
# Refuses a staging build, a missing library and any DLL it wasn't told about: Jellyfin loads every DLL in the
# plugin folder, so one of Jellyfin's own assemblies in the zip would be loaded twice (that is why the csproj marks
# Jellyfin's packages ExcludeAssets="runtime").
set -eu
BUILD=${1:?build output dir}
ZIP=${2:?zip path}
PY=${PYTHON:-python3}
here=$(cd "$(dirname "$0")" && pwd)

# What ships. A new PackageReference that brings a DLL must be added here, on purpose.
SHIPS="BouncyCastle.Cryptography.dll Certes.dll DnsClient.dll Jellyfin.Plugin.Trailhead.dll QRCoder.dll System.IO.Hashing.dll Yarp.ReverseProxy.dll"

dll="$BUILD/Jellyfin.Plugin.Trailhead.dll"
[ -f "$dll" ] || { echo "::error::$dll is missing."; exit 1; }

node "$here/release.mjs" marker "$dll"

have=$(cd "$BUILD" && ls *.dll | sort | tr '\n' ' ')
want=$(echo "$SHIPS" | tr ' ' '\n' | sort | tr '\n' ' ')
if [ "$have" != "$want" ]; then
    echo "::error::The build has these DLLs: $have"
    echo "::error::The release ships these:   $want"
    exit 1
fi

stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
for f in $SHIPS; do cp "$BUILD/$f" "$stage/"; done
node "$here/release.mjs" meta "$stage" "${RELEASE_TIME:-}"

mkdir -p "$(dirname "$ZIP")"
rm -f "$ZIP"
zip_abs=$(cd "$(dirname "$ZIP")" && pwd)/$(basename "$ZIP")
# Python's zipfile, not zip: the same tool on the runner and at a Windows desk. Files sit at the zip's top level.
(cd "$stage" && "$PY" -m zipfile -c "$zip_abs" meta.json $SHIPS)

# Read back what was written.
got=$("$PY" -m zipfile -l "$zip_abs" | awk 'NR > 1 { print $1 }' | sort | tr '\n' ' ')
expect=$(echo "meta.json $SHIPS" | tr ' ' '\n' | sort | tr '\n' ' ')
if [ "$got" != "$expect" ]; then
    echo "::error::The zip holds: $got"
    exit 1
fi
echo "packaged $ZIP: $got"
