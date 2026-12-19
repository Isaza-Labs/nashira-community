#!/usr/bin/env bash
# Local security scan — same tools the Security workflow runs in CI.
# Usage: scripts/security-scan.sh [gitleaks|semgrep|trivy|all]
set -euo pipefail

cd "$(dirname "$0")/.."
WHAT="${1:-all}"

run_gitleaks() {
  echo "== gitleaks (secrets) =="
  docker run --rm -v "$PWD:/repo:ro" zricethezav/gitleaks:v8.30.1 detect \
    --source=/repo --config=/repo/.gitleaks.toml --verbose --redact --exit-code 1
}

run_semgrep() {
  local -a scan=(
    docker run --rm -v "$PWD:/src:ro" -w /src semgrep/semgrep:1.190.0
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
  docker run --rm -v "$PWD:/repo:ro" aquasec/trivy:0.77.0 fs /repo \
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
