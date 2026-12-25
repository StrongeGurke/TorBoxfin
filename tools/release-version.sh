#!/usr/bin/env bash
# Prints the version of this commit and whether it still has to be released, for the release workflow.
set -euo pipefail
cd "$(dirname "$0")/.."

if [ "${GITHUB_REF_TYPE:-}" = tag ]; then
  version="${GITHUB_REF_NAME#v}"
  release=true
else
  version=$(sed -n 's/.*<PluginBaseVersion [^>]*>\([^<]*\)<.*/\1/p' src/Jellyfin.Plugin.TorBoxfin/Jellyfin.Plugin.TorBoxfin.csproj)
  tags=$(git ls-remote --tags origin "refs/tags/v$version")
  release=$([ -z "$tags" ] && echo true || echo false)
fi

if ! [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Not a version: $version" >&2
  exit 1
fi

if [ "$release" = true ] && ! grep -qF "## [$version]" CHANGELOG.md; then
  echo "CHANGELOG.md has no section for $version" >&2
  exit 1
fi

echo "value=$version"
echo "release=$release"
