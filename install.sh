#!/bin/sh
# Installs the sklz binary from GitHub releases.
#
# Usage:
#   curl -fsSL https://raw.githubusercontent.com/rodsfreitas/sklz/main/install.sh | sh
#
# Pin a version:
#   SKLZ_VERSION=v0.5.0 sh install.sh

set -eu

REPO="rodsfreitas/sklz"
BIN_NAME="sklz"

if ! command -v curl >/dev/null 2>&1; then
  echo "error: curl is required to install $BIN_NAME." >&2
  exit 1
fi

os="$(uname -s)"
arch="$(uname -m)"

case "$os" in
  Darwin)
    case "$arch" in
      arm64) rid="osx-arm64" ;;
      x86_64) rid="osx-x64" ;;
      *) echo "error: unsupported macOS architecture: $arch" >&2; exit 1 ;;
    esac
    ;;
  Linux)
    case "$arch" in
      x86_64) rid="linux-x64" ;;
      aarch64|arm64) rid="linux-arm64" ;;
      *) echo "error: unsupported Linux architecture: $arch" >&2; exit 1 ;;
    esac
    ;;
  *)
    echo "error: unsupported OS: $os (build from source instead: dotnet build src/Sklz/Sklz.fsproj)" >&2
    exit 1
    ;;
esac

asset="sklz-${rid}"
version="${SKLZ_VERSION:-}"

if [ -n "$version" ]; then
  download_url="https://github.com/${REPO}/releases/download/${version}/${asset}"
else
  download_url="https://github.com/${REPO}/releases/latest/download/${asset}"
fi

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

tmp_binary="$tmp_dir/$asset"
echo "Downloading $asset${version:+ ($version)}..."
curl -fL --retry 3 --output "$tmp_binary" "$download_url"
chmod +x "$tmp_binary"

install_dir="$HOME/.local/bin"
mkdir -p "$install_dir"

if [ -w "$install_dir" ]; then
  mv "$tmp_binary" "$install_dir/$BIN_NAME"
else
  install_dir="/usr/local/bin"
  echo "~/.local/bin is not writable, trying $install_dir (may prompt for sudo)..."
  sudo mv "$tmp_binary" "$install_dir/$BIN_NAME"
fi

echo "Installed $BIN_NAME to $install_dir/$BIN_NAME"

case ":$PATH:" in
  *":$install_dir:"*) ;;
  *) echo "note: $install_dir is not on your PATH. Add it, e.g.: export PATH=\"$install_dir:\$PATH\"" ;;
esac
