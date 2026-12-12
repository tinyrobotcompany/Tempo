#!/usr/bin/env bash
# Conventional Commits rule for pull request titles. Input: PR_TITLE.
set -euo pipefail
PATTERN='^(feat|fix|chore|docs|refactor|test|ci|perf|build|revert)(\([a-z0-9_/-]+\))?(!)?: .{1,100}$'
if echo "${PR_TITLE:-}" | grep -qE "$PATTERN"; then
  echo "PR title matches Conventional Commits format."
else
  echo "PR title does not match Conventional Commits format."
  echo "Required: <type>[(scope)]: <description>"
  echo "Example: ci: add Tempo repository guardrails"
  exit 1
fi
