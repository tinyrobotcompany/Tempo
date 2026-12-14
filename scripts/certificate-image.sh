#!/usr/bin/env bash
# Builds the immutable .NET backend package (design 6.3): one zip per Functions
# app and SHA256SUMS, published as the assets of a backend-package-<run id>
# GitHub prerelease. No Azure access: a reviewed PR promotes the package by
# setting backendPackageSha256 (the SHA-256 of SHA256SUMS) and backendBuildRunId.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "${GITHUB_ACTIONS:-}" == true && "${GITHUB_EVENT_NAME:-}" == push && "${GITHUB_REF:-}" == refs/heads/main ]] || { echo 'Expected main push workflow' >&2; exit 1; }
[[ "${GITHUB_REPOSITORY:-}" == tinyrobotcompany/Tempo ]] || { echo 'Unexpected repository' >&2; exit 1; }
[[ "${GITHUB_SHA:-}" =~ ^[0-9a-f]{40}$ && "${GITHUB_RUN_ID:-}" =~ ^[0-9]+$ ]] || { echo 'Invalid run metadata' >&2; exit 1; }
[[ $(git rev-parse HEAD) == "$GITHUB_SHA" ]] || { echo 'Checkout is not the pushed commit' >&2; exit 1; }
# Do not publish the superseded shared-product implementation.
if grep -REq 'WAVEFORM_DEVICE_SUFFIX|WAVEFORM-DEVICE-V1' backend/src; then
  echo 'Merge the Tempo-only backend correction before publishing.' >&2
  exit 1
fi

out=build-host/backend-package
rm -rf "$out"
mkdir -p "$out"
for app in device-api:Tempo.Certificates.Api worker:Tempo.Certificates.Worker; do
  name=${app%%:*}
  project=${app#*:}
  # Locked restore: the package contains exactly the reviewed lock files' dependencies.
  dotnet publish "backend/src/$project/$project.csproj" -c Release -r linux-x64 --self-contained false \
    -p:RestoreLockedMode=true -p:Deterministic=true -p:ContinuousIntegrationBuild=true -o "$out/$name"
  # The Functions host finds the app only through these two files.
  [[ -f "$out/$name/host.json" && -f "$out/$name/functions.metadata" ]] || { echo "$name: publish output is not a Functions app" >&2; exit 1; }
  # Fixed timestamps and order, no extra attributes: the same build output gives the same zip.
  (cd "$out/$name" && find . -exec touch -h -t 198001010000 {} + && find . -type f | LC_ALL=C sort | zip -X -D -q "../$name.zip" -@)
done
(cd "$out" && sha256sum device-api.zip worker.zip > SHA256SUMS)
package=$(sha256sum "$out/SHA256SUMS" | cut -d' ' -f1)
tag="backend-package-$GITHUB_RUN_ID"
gh release create "$tag" "$out/device-api.zip" "$out/worker.zip" "$out/SHA256SUMS" \
  --prerelease --target "$GITHUB_SHA" --title "Backend package $GITHUB_RUN_ID" \
  --notes "Source $GITHUB_SHA. Promote through a reviewed PR: backendBuildRunId $GITHUB_RUN_ID, backendPackageSha256 $package."
{
  printf '## Backend package\n\nSource: `%s`\n\nRelease: `%s`\n\n' "$GITHUB_SHA" "$tag"
  printf 'backendBuildRunId: `%s`\n\nbackendPackageSha256 (SHA-256 of SHA256SUMS): `%s`\n\n' "$GITHUB_RUN_ID" "$package"
  printf '```\n%s\n```\n\nThis build does not deploy.\n' "$(cat "$out/SHA256SUMS")"
} >> "$GITHUB_STEP_SUMMARY"
