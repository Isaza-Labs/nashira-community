# Review checklist — gap classes external reviewers find

Use this checklist on every PR before pushing. Each item maps to a class of
finding an external reviewer (GitHub Copilot) has raised on this repository.

## 1. Vendor CLI facts (verify against the vendor's documented CLI)

- [ ] Every command string in a vendor catalog is valid syntax for that
      platform — check the vendor's CLI reference, not plausibility.
- [ ] Comparison/diff commands use a source the platform actually accepts
      (e.g. NX-OS `show diff rollback-patch` takes `checkpoint <name>`,
      `file <path>` or `running-config` — not `startup-config`).
- [ ] No command blocks on an interactive prompt (`save configuration`,
      `confirm`, `[yes/no]`, `press any key`).
- [ ] No command loops or refreshes forever on a terminal (`refresh` without
      `no-refresh`).
- [ ] No pager pipes, shell redirects or `?` help queries (Junos output
      filters like `| compare` are fine).
- [ ] Read-only intents use read verbs only; write intents are explicitly
      `read_only: false`.
- [ ] The capability matrix in `Skills/vendors/README.md` matches the
      catalog's actual read/write intents.
- [ ] **Output semantics, not just syntax:** every evidence/runbook command
      returns the operational data the runbook uses. Configuration/settings
      commands are not evidence (e.g. RouterOS STP needs
      `/interface bridge monitor [find] once`, not `/interface bridge print`;
      RouterOS VLAN membership needs `/interface bridge vlan print`, not only
      `/interface vlan print`).
- [ ] Each runbook check names the intent/command that produces its evidence,
      and the catalog has that intent for every platform the runbook targets.

## 2. Gating and permissions

- [ ] Every module prerequisite is actually needed by the content (e.g. a
      troubleshooting guide should not require `Secrets`). Safety guides
      (`config-management`, `change-management`, `network-troubleshooting`)
      require only `Core`, `Fleet`, `AiStudio` (plus `Knowledge` for
      `network-troubleshooting`) — not `Automation` or `Governance`.
- [ ] Workflow triggers match the permissions the job needs: a read-only
      token cannot upload SARIF, so `push` scans should be limited to `main`
      (Dependabot branches run with a read-only token).
- [ ] `permissions:` blocks are least-privilege and match each job.

## 3. Manifests and configuration paths

- [ ] Every dependency manifest path referenced by Dependabot or CI exists
      and actually declares the dependencies (e.g. Python deps declared in a
      Dockerfile need a `requirements.txt` for pip Dependabot).
- [ ] New files referenced by config, tests or docs are committed.

## 4. Tests and evidence

- [ ] New behavior has a test; fixed bugs have a regression test.
- [ ] Build and the relevant test subset pass locally before pushing.
- [ ] Claims in the PR description match what the diff actually does.

## 5. Process

- [ ] Batch fixes into one push where possible — external reviewers re-review
      every push.
- [ ] When an external reviewer finds a gap, add a test or a line to this
      checklist so the same class cannot recur.
