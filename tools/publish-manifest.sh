#!/usr/bin/env bash
# Lists a release in the plugin manifest through a pull request, so that main keeps its rules.
# Usage (from a checkout of the repository): publish-manifest.sh <directory with *.zip.json>
# With MERGE=false it stops before merging and removes the pull request again.
set -euo pipefail
: "${VERSION:?}" "${GH_TOKEN:?}" "${GITHUB_RUN_ID:?}" "${GITHUB_RUN_ATTEMPT:?}"
dist=${1:?directory with the manifest entries}
branch="release/manifest-v$VERSION-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"

git fetch -q origin main
git checkout -qb "$branch" origin/main
python3 tools/package.py manifest --manifest manifest.json "$dist"/*.zip.json
if git diff --quiet -- manifest.json; then
    echo "v$VERSION is already listed."
    exit 0
fi

git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
git commit -qm "Update plugin manifest for v$VERSION" -- manifest.json
commit=$(git rev-parse HEAD)
git push -q origin "$branch"
pr=$(gh pr create --base main --head "$branch" --title "Update plugin manifest for v$VERSION" \
    --body "Adds v$VERSION to the plugin manifest. Opened by the release workflow.")

# A pull request opened with the workflow token starts no workflows. A dispatched run does,
# and its results count for the required checks of this commit.
gh workflow run build.yml --ref "$branch"
run=""
for _ in $(seq 30); do
    run=$(gh run list --workflow build.yml --event workflow_dispatch --commit "$commit" --json databaseId --jq '.[0].databaseId // empty')
    [ -n "$run" ] && break
    sleep 5
done
[ -n "$run" ] || { echo "The checks for $pr did not start." >&2; exit 1; }
gh run watch "$run" --exit-status --interval 30 > /dev/null

if [ "${MERGE:-true}" != true ]; then
    state=""
    for _ in $(seq 12); do
        state=$(gh pr view "$pr" --json mergeStateStatus --jq .mergeStateStatus)
        [ "$state" = CLEAN ] && break
        sleep 10
    done
    echo "Dry run, merge state: $state"
    gh pr close "$pr" --delete-branch
    [ "$state" = CLEAN ]
    exit
fi

for _ in $(seq 12); do
    gh pr merge "$pr" --squash --match-head-commit "$commit" && exit 0
    sleep 10
done
echo "Could not merge $pr. Run this job again to retry on the current main." >&2
exit 1
