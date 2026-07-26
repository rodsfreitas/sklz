#!/bin/sh
# Installs the sklz binary from GitHub releases via the gh CLI.
#
# The sklz repo is currently private, so downloads require an authenticated
# `gh`. Once the repo goes public this script can grow a plain-curl fallback
# for anonymous installs; until then, `gh auth login` is a hard requirement.
#
# Usage:
#   gh api repos/rodsfreitas/sklz/contents/install.sh --jq '.content' | base64 -d | sh
#
# Pin a version:
#   SKLZ_VERSION=v0.2.0 sh install.sh

set -eu

REPO="rodsfreitas/sklz"
BIN_NAME="sklz"

if ! command -v gh >/dev/null 2>&1; then
  echo "error: gh (GitHub CLI) is required to install $BIN_NAME from this private repo." >&2
  echo "Install it from https://cli.github.com, run 'gh auth login', then re-run this script." >&2
  exit 1
fi

if ! gh auth status >/dev/null 2>&1; then
  echo "error: gh is not authenticated. Run 'gh auth login' first." >&2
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

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

echo "Downloading $asset${version:+ ($version)}..."
if [ -n "$version" ]; then
  gh release download "$version" --repo "$REPO" --pattern "$asset" --dir "$tmp_dir" --clobber
else
  gh release download --repo "$REPO" --pattern "$asset" --dir "$tmp_dir" --clobber
fi

chmod +x "$tmp_dir/$asset"

install_dir="$HOME/.local/bin"
mkdir -p "$install_dir"

if [ -w "$install_dir" ]; then
  mv "$tmp_dir/$asset" "$install_dir/$BIN_NAME"
else
  install_dir="/usr/local/bin"
  echo "~/.local/bin is not writable, trying $install_dir (may prompt for sudo)..."
  sudo mv "$tmp_dir/$asset" "$install_dir/$BIN_NAME"
fi

echo "Installed $BIN_NAME to $install_dir/$BIN_NAME"

case ":$PATH:" in
  *":$install_dir:"*) ;;
  *) echo "note: $install_dir is not on your PATH. Add it, e.g.: export PATH=\"$install_dir:\$PATH\"" ;;
esac
