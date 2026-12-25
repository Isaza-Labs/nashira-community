#!/usr/bin/env bash
# Local security scan — same tools the Security workflow runs in CI.
# Usage: scripts/security-scan.sh [gitleaks|semgrep|trivy|all]
set -euo pipefail

cd "$(dirname "$0")/.."
WHAT="${1:-all}"

# Scanner images are pinned to tag plus multi-arch index digest; bump both together.

run_gitleaks() {
  echo "== gitleaks (secrets) =="
  docker run --rm -v "$PWD:/repo:ro" zricethezav/gitleaks:v8.30.1@sha256:c00b6bd0aeb3071cbcb79009cb16a60dd9e0a7c60e2be9ab65d25e6bc8abbb7f detect \
    --source=/repo --config=/repo/.gitleaks.toml --verbose --redact --exit-code 1
}

run_semgrep() {
  local -a scan=(
    docker run --rm -v "$PWD:/src:ro" -w /src semgrep/semgrep:1.190.0@sha256:7addb2e70ff1a67e571b3b5ace219c6148b3cb0ba533008a6e1cf5d6ef164402
    semgrep scan --config p/default --metrics=off
    --exclude nashira_backend.Tests --exclude frontend/node_modules --exclude frontend/.svelte-kit
  )

  # Report the full ruleset, then fail on ERROR findings. Propagate scan failures even in "all" mode.
  echo "== semgrep (p/default, all severities, report only) =="
  "${scan[@]}" || return $?
  echo "== semgrep (blocking ERROR findings) =="
  "${scan[@]}" --severity ERROR --error
}

run_trivy() {
  echo "== trivy (vulns, secrets, misconfig) =="
  docker run --rm -v "$PWD:/repo:ro" aquasec/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36 fs /repo \
    --scanners vuln,secret,misconfig --severity HIGH,CRITICAL --exit-code 1
}

case "$WHAT" in
  gitleaks) run_gitleaks ;;
  semgrep) run_semgrep ;;
  trivy) run_trivy ;;
  all)
    status=0
    run_gitleaks || status=1
    run_semgrep || status=1
    run_trivy || status=1
    exit "$status"
    ;;
  *) echo "usage: $0 [gitleaks|semgrep|trivy|all]" >&2; exit 2 ;;
esac
