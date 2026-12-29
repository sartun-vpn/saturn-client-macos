#!/usr/bin/env bash
set -euo pipefail
VERSION="${1:-1.0.1}"
VERSION="${VERSION#v}"
TAG="v${VERSION}"
OUT_DIR="$(cd "$(dirname "$0")/.." && pwd)/third_party/saturn"
mkdir -p "$OUT_DIR"

# Prefer a local Release build from a sibling saturn checkout.
LOCAL_BIN="$(cd "$(dirname "$0")/../.." && pwd)/saturn/target/release/saturn-client"
if [[ -x "$LOCAL_BIN" ]]; then
  cp -f "$LOCAL_BIN" "$OUT_DIR/saturn-client"
  chmod +x "$OUT_DIR/saturn-client"
  LOCAL_LICENSE="$(cd "$(dirname "$0")/../.." && pwd)/saturn/LICENSE"
  if [[ -f "$LOCAL_LICENSE" ]]; then
    cp -f "$LOCAL_LICENSE" "$OUT_DIR/LICENSE"
  fi
  echo "Copied local saturn-client -> $OUT_DIR"
  exit 0
fi

# Upstream CI (saturn/.github/workflows/ci.yml) publishes:
#   saturn-macos-universal-v<VERSION>.tar.gz and SHA256SUMS.txt
ASSET="saturn-macos-universal-${TAG}.tar.gz"
RELEASE_URL="https://github.com/saturn-vpn/saturn/releases/download/${TAG}"
SUMS_URL="${RELEASE_URL}/SHA256SUMS.txt"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

curl -fsSL "$RELEASE_URL/$ASSET" -o "$TMP/$ASSET"
curl -fsSL "$SUMS_URL" -o "$TMP/SHA256SUMS.txt"

EXPECTED="$(tr -d '\r' < "$TMP/SHA256SUMS.txt" | \
  awk -v asset="$ASSET" '$2 == asset || $2 == "*" asset { print tolower($1); exit }')"
if [[ -z "$EXPECTED" ]]; then
  echo "error: SHA256SUMS.txt has no entry for $ASSET" >&2
  exit 1
fi
if command -v sha256sum >/dev/null 2>&1; then
  ACTUAL="$(sha256sum "$TMP/$ASSET" | awk '{ print tolower($1) }')"
elif command -v shasum >/dev/null 2>&1; then
  ACTUAL="$(shasum -a 256 "$TMP/$ASSET" | awk '{ print tolower($1) }')"
else
  echo "error: sha256sum or shasum is required to verify $ASSET" >&2
  exit 1
fi
if [[ "$ACTUAL" != "$EXPECTED" ]]; then
  echo "error: SHA-256 mismatch for $ASSET (expected $EXPECTED, got $ACTUAL)" >&2
  exit 1
fi
echo "Verified SHA-256 for $ASSET"

tar -xzf "$TMP/$ASSET" -C "$TMP"
BIN="$(find "$TMP" -type f -name saturn-client -print -quit)"
if [[ -z "$BIN" ]]; then
  echo "error: saturn-client not found in $ASSET" >&2
  exit 1
fi
cp -f "$BIN" "$OUT_DIR/saturn-client"
chmod +x "$OUT_DIR/saturn-client"
TAR_LICENSE="$(find "$TMP" -type f -name LICENSE -print -quit)"
if [[ -n "$TAR_LICENSE" ]]; then
  cp -f "$TAR_LICENSE" "$OUT_DIR/LICENSE"
fi
echo "Installed saturn-client ${TAG} -> $OUT_DIR"
