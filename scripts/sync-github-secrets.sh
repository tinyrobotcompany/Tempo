#!/usr/bin/env bash
# Send explicitly named CI secrets to Tempo through authenticated gh; never print values.
# The environment file is parsed as data, never sourced as shell code. Only OPENAI_API_KEY
# (required) and REPO_ADMIN_TOKEN (optional) are sent; every other entry is ignored.
set -euo pipefail

REPOSITORY='tinyrobotcompany/Tempo'
USAGE='usage: sync-github-secrets.sh [-h] [--env ENV]'

usage_error() {
  printf '%s\nsync-github-secrets.sh: error: %s\n' "$USAGE" "$1" >&2
  exit 2
}

trim() {
  local text="$1"
  text="${text#"${text%%[![:space:]]*}"}"
  printf '%s' "${text%"${text##*[![:space:]]}"}"
}

# Remove any run of single or double quotes from both ends of a value.
strip_quotes() {
  local text="$1"
  while [[ "$text" == [\"\']* ]]; do text="${text:1}"; done
  while [[ "$text" == *[\"\'] ]]; do text="${text%?}"; done
  printf '%s' "$text"
}

env_file='.env'
while (($#)); do
  case "$1" in
    -h|--help) printf '%s\n\nSend explicitly named CI secrets to Tempo through authenticated gh.\n' "$USAGE"; exit 0 ;;
    --env) (($# >= 2)) || usage_error 'argument --env: expected one argument'; env_file="$2"; shift 2 ;;
    --env=*) env_file="${1#--env=}"; shift ;;
    *) usage_error "unrecognized arguments: $1" ;;
  esac
done

[[ -f "$env_file" && -r "$env_file" ]] || { echo "Cannot read environment file: $env_file" >&2; exit 1; }

# Only LF and CRLF end a line here. Refuse any other separator (a lone CR, FF, VT, \x1c-\x1e,
# NEL, U+2028, U+2029) so one line can never swallow the next as part of a secret value.
if LC_ALL=C grep -qE $'[\f\v\x1c\x1d\x1e]|\r.|\xc2\x85|\xe2\x80[\xa8\xa9]' "$env_file"; then
  echo 'Environment file uses an unsupported line separator; use LF or CRLF line endings.' >&2
  exit 1
fi

names=()
openai_api_key=''
repo_admin_token=''
while IFS= read -r raw || [[ -n "$raw" ]]; do
  line="$(trim "$raw")"
  [[ -z "$line" || "$line" == '#'* || "$line" != *=* ]] && continue
  line="${line#export }"
  name="$(trim "${line%%=*}")"
  case "$name" in
    OPENAI_API_KEY|REPO_ADMIN_TOKEN) ;;
    *) continue ;;
  esac
  for seen in ${names[@]+"${names[@]}"}; do
    [[ "$seen" == "$name" ]] && { echo 'Duplicate CI secret name in environment file.' >&2; exit 1; }
  done
  names+=("$name")
  value="$(strip_quotes "$(trim "${line#*=}")")"
  if [[ "$name" == OPENAI_API_KEY ]]; then openai_api_key="$value"; else repo_admin_token="$value"; fi
done < "$env_file"

[[ -n "$openai_api_key" ]] || { echo 'OPENAI_API_KEY is missing or empty.' >&2; exit 1; }

for name in "${names[@]}"; do
  if [[ "$name" == OPENAI_API_KEY ]]; then value="$openai_api_key"; else value="$repo_admin_token"; fi
  [[ -n "$value" ]] || continue
  # printf is a shell builtin, so the value never appears in a process argument list.
  printf '%s' "$value" | gh secret set "$name" --repo "$REPOSITORY"
  echo "$name configured; value withheld."
done
