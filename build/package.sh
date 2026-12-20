#!/usr/bin/env bash
# Builds one zip per generation of Jellyfin in pkg/, and pkg/versions.json, the entries for manifest.json.
#   build/package.sh 1.3.0 [base URL of the downloads] [changelog]
#
# The last number of the version is the generation: 1.3.0.10 for Jellyfin 10.10, 1.3.0.11 for 10.11 and
# 1.3.0.12 for 12.x. A server offers the highest version whose targetAbi it meets, so each one gets its own.
set -euo pipefail
cd "$(dirname "$0")/.."

BASE="${1:?Usage: build/package.sh 1.3.0 [url] [changelog]}"
URL="${2:-http://localhost:8000}"
CHANGELOG="${3:-GuestAccess $BASE.}"
[[ "$BASE" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3 (got $BASE)." >&2; exit 1; }

PROJECT=Jellyfin.Plugin.GuestAccess
TIME=$(date -u +%Y-%m-%dT%H:%M:%SZ)
rm -rf pkg
mkdir -p pkg
echo '[]' > pkg/versions.json

# framework  targetAbi  generation, oldest first: the most recent ends up at the top of the manifest.
while read -r FRAMEWORK ABI GENERATION; do
  VERSION="$BASE.$GENERATION"
  DIR="pkg/$FRAMEWORK"
  ZIP="guestaccess_$VERSION.zip"
  mkdir -p "$DIR"
  dotnet publish "src/$PROJECT" -c Release -f "$FRAMEWORK" -p:Version="$VERSION" -o "$DIR/publish" --nologo -v q < /dev/null
  mv "$DIR/publish/$PROJECT.dll" "$DIR/"
  rm -rf "$DIR/publish"
  cp logo.png "$DIR/"
  jq --arg v "$VERSION" --arg abi "$ABI" --arg fw "$FRAMEWORK" --arg ts "$TIME" \
    '.version = $v | .targetAbi = $abi | .framework = $fw | .timestamp = $ts' "src/$PROJECT/meta.json" > "$DIR/meta.json"
  (cd "$DIR" && zip -X -q "../$ZIP" "$PROJECT.dll" meta.json logo.png)
  jq --arg v "$VERSION" --arg abi "$ABI" --arg url "$URL/$ZIP" --arg md5 "$(md5sum "pkg/$ZIP" | cut -d' ' -f1)" --arg ts "$TIME" --arg log "$CHANGELOG" \
    '[{version: $v, changelog: $log, targetAbi: $abi, sourceUrl: $url, checksum: $md5, timestamp: $ts}] + .' \
    pkg/versions.json > pkg/versions.tmp
  mv pkg/versions.tmp pkg/versions.json
  echo "$ZIP (Jellyfin $ABI and later)"
done <<'TARGETS'
net8.0  10.10.0.0 10
net9.0  10.11.0.0 11
net10.0 12.0.0.0  12
TARGETS
