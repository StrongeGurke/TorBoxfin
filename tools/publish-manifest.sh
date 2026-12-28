#!/usr/bin/env bash
# Prepares the plugin manifest for a release on a branch of its own. main only accepts
# pull requests with passing checks, and GitHub holds those checks back for pull requests
# a workflow opens itself. So the maintainer opens it, through the link in the job summary.
# Usage (from a checkout of main): publish-manifest.sh <directory with *.zip.json>
set -euo pipefail
: "${VERSION:?}" "${GITHUB_REPOSITORY:?}"
dist=${1:?directory with the manifest entries}
branch="release/manifest-v$VERSION"

python3 tools/package.py manifest --manifest manifest.json "$dist"/*.zip.json
if git diff --quiet -- manifest.json; then
    echo "v$VERSION is already listed."
    exit 0
fi

git checkout -qb "$branch"
git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
git commit -qm "Update plugin manifest for v$VERSION" -- manifest.json
# The branch belongs to this job, so a repeated run may replace it.
git push -q --force origin "$branch"
echo "Open a pull request: https://github.com/$GITHUB_REPOSITORY/compare/main...$branch?expand=1" |
    tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
