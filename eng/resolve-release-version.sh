#!/usr/bin/env bash
set -euo pipefail

: "${GITHUB_OUTPUT:?GITHUB_OUTPUT is required}"

version="$(sed -nE '/^## \[[0-9]+\.[0-9]+\.[0-9]+\] - [0-9]{4}-[0-9]{2}-[0-9]{2}/{s/^## \[([^]]+)\].*/\1/p;q}' CHANGELOG.md)"
if [[ -z "$version" ]]; then
  echo "::error::CHANGELOG.md has no dated version heading"
  exit 1
fi

is_draft="$(gh release view "v$version" --json isDraft -q .isDraft 2>/dev/null || true)"
if [[ "$is_draft" == "false" ]]; then
  echo "v$version is already released; nothing to publish."
  exit 0
fi

echo "version=$version" >>"$GITHUB_OUTPUT"
