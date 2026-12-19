# Runbook: ACL change

## Pre-checks
1. Snapshot the device config.
2. Read the current ACL and its bindings in `show_running_config`.
3. Identify every affected interface and direction. Record baseline rule hit
   counts from the device's ACL statistics where available.
4. Confirm the change window, approval and recovery access.

## Apply
- Add or modify entries in the approved order and check the default action.
- Apply to the correct interface and direction.
- Activate the approved change. Preserve the rollback source until checks pass.

## Post-checks
- Verify the ACL content and bindings in `show_running_config`.
- Test permitted and denied traffic from both sides.
- Check rule hit counts against the baseline and logs for unexpected denies.
- After validation, confirm any pending commit and save as required by the platform.

## Rollback
Restore the original rules, order and bindings from the snapshot. Repeat the traffic tests.
