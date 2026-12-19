# Runbook: Config rollback

## When to use

Use the approved recovery plan after a change causes an outage, unexpected
configuration drift or failed post-checks.

## Steps

1. Confirm the affected device and approved pre-change snapshot. Check the
   recovery session and any pending automatic rollback timer.
2. Capture `show_running_config`. Compare it with the snapshot and identify
   unrelated changes. Stop and escalate if a full restore would overwrite them.
3. Resolve `show_rollback`, `show_archive` or `show_commit_history` where
   supported. Verify the exact checkpoint, revision or file before writing.
   Startup config and the most recent checkpoint can both change during a run.
   On AOS-CX, EOS and NX-OS, verify that `nashira-pre-change` belongs to this
   change. On EOS, `configure_replace` reads startup config while
   `rollback_config` restores the named checkpoint.
4. Skip manual recovery if automatic rollback already restored the baseline.
   Otherwise, follow the approved recovery plan.
   - On SR Linux, use one interactive CLI session. Enter candidate mode, load
     the verified checkpoint, review the diff and commit only if it matches
     the plan. The default SSH runner opens a new channel for each command.
   - On Huawei VRP, use an interactive session for the rollback confirmation.
     The runner cannot answer the Y/N prompt.
   - On Junos and SR OS MD-CLI, review the staged diff before committing.
   - On IOS XR, preview the inverse diff with `show_rollback`. Verify the
     latest commit ID still matches the approved change immediately before
     running `rollback_config` in EXEC mode. Stop if another commit intervened.
   - For immediate replacement or checkpoint restore, verify the source first.
5. Read the running configuration again. Compare normalized contents with the
   baseline and verify management access, affected traffic and protocol health.
   Check persistence separately where the device uses a startup configuration.
6. Preserve the original snapshot and capture a new one. Record the recovery
   source, redacted diff, health checks and outcome. Escalate remaining failures.
