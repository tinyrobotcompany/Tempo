#!/usr/bin/env bash
# Tests for scripts/sync-github-secrets.sh. A fake gh records each call; no real secret is used.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SCRIPT="$ROOT/scripts/sync-github-secrets.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

fail() {
  echo "FAIL: $1" >&2
  exit 1
}

mkdir -p "$WORK/bin"
cat > "$WORK/bin/gh" <<'EOF'
#!/usr/bin/env bash
# Record the arguments and the exact standard input of every call.
printf '%s\n' "$*" >> "$GH_LOG"
value="$(cat; printf x)"
printf '%s|' "${value%x}" >> "$GH_LOG"
printf '\n' >> "$GH_LOG"
exit "${GH_STATUS:-0}"
EOF
chmod +x "$WORK/bin/gh"

STATUS=0
OUT=""
ERR=""
# run <case> [args...]: runs the helper from $WORK/<case> with the fake gh first on PATH.
run() {
  local case_dir="$WORK/$1"
  shift
  : > "$case_dir/gh.log"
  STATUS=0
  (cd "$case_dir" && PATH="$WORK/bin:$PATH" GH_LOG="$case_dir/gh.log" \
    bash "$SCRIPT" "$@" > "$case_dir/out" 2> "$case_dir/err") || STATUS=$?
  OUT="$(cat "$case_dir/out")"
  ERR="$(cat "$case_dir/err")"
}

new_case() {
  mkdir -p "$WORK/$1"
  cat > "$WORK/$1/${2:-.env}"
}

test_sends_only_named_keys_with_values_on_stdin() {
  new_case named <<'EOF'
# comment line
UNRELATED=do-not-send
PRIM_KEY=never-send
export OPENAI_API_KEY = "sk-test value"
  REPO_ADMIN_TOKEN='admin-token'
no equals sign here

EOF
  run named
  [[ "$STATUS" == 0 ]] || fail "valid file must succeed (status $STATUS): $ERR"
  [[ "$(cat "$WORK/named/gh.log")" == "secret set OPENAI_API_KEY --repo tinyrobotcompany/Tempo
sk-test value|
secret set REPO_ADMIN_TOKEN --repo tinyrobotcompany/Tempo
admin-token|" ]] || fail "unexpected gh calls: $(cat "$WORK/named/gh.log")"
  [[ "$OUT" == "OPENAI_API_KEY configured; value withheld.
REPO_ADMIN_TOKEN configured; value withheld." ]] || fail "unexpected output: $OUT"
  [[ "$OUT$ERR" != *sk-test* && "$OUT$ERR" != *admin-token* ]] || fail 'a value was printed'
}

test_default_env_path_and_optional_admin_token() {
  new_case default <<'EOF'
OPENAI_API_KEY=sk-only
REPO_ADMIN_TOKEN=
EOF
  run default
  [[ "$STATUS" == 0 ]] || fail "default .env must be read: $ERR"
  [[ "$(cat "$WORK/default/gh.log")" == "secret set OPENAI_API_KEY --repo tinyrobotcompany/Tempo
sk-only|" ]] || fail "empty admin token must be skipped: $(cat "$WORK/default/gh.log")"
}

test_env_flag_forms_and_crlf() {
  new_case flag custom.env < /dev/null
  printf 'OPENAI_API_KEY=sk-crlf\r\nREPO_ADMIN_TOKEN=a=b\r\n' > "$WORK/flag/custom.env"
  run flag --env "$WORK/flag/custom.env"
  [[ "$STATUS" == 0 ]] || fail "--env PATH must work: $ERR"
  [[ "$(cat "$WORK/flag/gh.log")" == "secret set OPENAI_API_KEY --repo tinyrobotcompany/Tempo
sk-crlf|
secret set REPO_ADMIN_TOKEN --repo tinyrobotcompany/Tempo
a=b|" ]] || fail "CRLF and = in values: $(cat "$WORK/flag/gh.log")"
  run flag --env="$WORK/flag/custom.env"
  [[ "$STATUS" == 0 ]] || fail "--env=PATH must work: $ERR"
}

test_missing_or_empty_openai_key_fails_without_calling_gh() {
  new_case missing <<'EOF'
REPO_ADMIN_TOKEN=admin
EOF
  run missing
  [[ "$STATUS" == 1 ]] || fail "missing key must exit 1, got $STATUS"
  [[ "$ERR" == 'OPENAI_API_KEY is missing or empty.' ]] || fail "unexpected error: $ERR"
  [[ ! -s "$WORK/missing/gh.log" ]] || fail 'gh must not be called'
  new_case empty <<'EOF'
OPENAI_API_KEY=""
EOF
  run empty
  [[ "$STATUS" == 1 && "$ERR" == 'OPENAI_API_KEY is missing or empty.' ]] || fail "empty key must fail: $STATUS $ERR"
}

test_duplicate_names_fail_without_calling_gh() {
  new_case duplicate <<'EOF'
OPENAI_API_KEY=
OPENAI_API_KEY=sk-second
EOF
  run duplicate
  [[ "$STATUS" == 1 ]] || fail "duplicate must exit 1, got $STATUS"
  [[ "$ERR" == 'Duplicate CI secret name in environment file.' ]] || fail "unexpected error: $ERR"
  [[ ! -s "$WORK/duplicate/gh.log" ]] || fail 'gh must not be called'
}

test_missing_file_and_bad_arguments_fail() {
  mkdir -p "$WORK/nofile"
  run nofile --env "$WORK/nofile/absent.env"
  [[ "$STATUS" == 1 && "$ERR" == *absent.env* ]] || fail "missing file must exit 1: $STATUS $ERR"
  run nofile --bogus
  [[ "$STATUS" == 2 && "$ERR" == usage:* ]] || fail "unknown option must exit 2: $STATUS $ERR"
  run nofile --env
  [[ "$STATUS" == 2 && "$ERR" == usage:* ]] || fail "--env without a path must exit 2: $STATUS $ERR"
  run nofile --help
  [[ "$STATUS" == 0 && "$OUT" == usage:* ]] || fail "--help must exit 0: $STATUS $OUT"
}

test_gh_failure_stops_and_fails() {
  new_case ghfail <<'EOF'
OPENAI_API_KEY=sk-fail
REPO_ADMIN_TOKEN=admin
EOF
  STATUS=0
  (cd "$WORK/ghfail" && PATH="$WORK/bin:$PATH" GH_LOG="$WORK/ghfail/gh.log" GH_STATUS=1 \
    bash "$SCRIPT" > "$WORK/ghfail/out" 2> "$WORK/ghfail/err") || STATUS=$?
  [[ "$STATUS" != 0 ]] || fail 'gh failure must fail the helper'
  [[ "$(grep -c '^secret set' "$WORK/ghfail/gh.log")" == 1 ]] || fail 'must stop after the first failure'
  [[ ! -s "$WORK/ghfail/out" ]] || fail 'a failed secret must not be reported as configured'
  ! grep -q sk-fail "$WORK/ghfail/out" "$WORK/ghfail/err" || fail 'a value was printed'
}

test_unusual_line_separators_are_refused_without_calling_gh() {
  local i=0 separator
  for separator in $'\r' $'\f' $'\v' $'\x1c' $'\x1d' $'\x1e' $'\xc2\x85' $'\xe2\x80\xa8' $'\xe2\x80\xa9'; do
    i=$((i + 1))
    mkdir -p "$WORK/sep$i"
    printf 'OPENAI_API_KEY=sk-sep%sREPO_ADMIN_TOKEN=admin-sep\n' "$separator" > "$WORK/sep$i/.env"
    run "sep$i"
    [[ "$STATUS" == 1 ]] || fail "separator $i must be refused (status $STATUS)"
    [[ "$ERR" == 'Environment file uses an unsupported line separator; use LF or CRLF line endings.' ]] || fail "separator $i message: $ERR"
    [[ ! -s "$WORK/sep$i/gh.log" ]] || fail "separator $i must not call gh"
    ! grep -q -e sk-sep -e admin-sep "$WORK/sep$i/out" "$WORK/sep$i/err" || fail "separator $i printed a value"
  done
}

test_sends_only_named_keys_with_values_on_stdin
test_default_env_path_and_optional_admin_token
test_env_flag_forms_and_crlf
test_missing_or_empty_openai_key_fails_without_calling_gh
test_duplicate_names_fail_without_calling_gh
test_missing_file_and_bad_arguments_fail
test_gh_failure_stops_and_fails
test_unusual_line_separators_are_refused_without_calling_gh

echo "sync-github-secrets tests passed."
