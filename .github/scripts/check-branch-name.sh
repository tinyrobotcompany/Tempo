#!/usr/bin/env bash
# Branch naming rule for pull requests. Input: BRANCH.
set -euo pipefail
PATTERN='^((feature|feat|fix|hardening|chore|docs|refactor|test|ci)/[a-z0-9][a-z0-9_-]*(/[a-z0-9][a-z0-9_-]*)?|dependabot/[a-z0-9._-]+(/[a-z0-9._-]+)+)$'
if echo "${BRANCH:-}" | grep -qE "$PATTERN"; then
  echo "Branch name '$BRANCH' matches required pattern."
else
  echo "Branch name '${BRANCH:-}' does not match required pattern."
  echo "Required format: <type>/<description> or dependabot/<ecosystem>/<package>"
  echo "Example: feature/setup-ci-hooks-actions or dependabot/github_actions/actions/setup-node-7.1.0"
  exit 1
fi
