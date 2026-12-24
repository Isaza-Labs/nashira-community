# Runbook: Firewall policy change

## Pre-checks
1. Snapshot the firewall config.
2. Read the current rules in `show_running_config` or use `show_policy_map`
   if it returns firewall rules on this platform. Record hit counts separately
   from the firewall's policy statistics.
3. Identify source, destination, service, and the policy order.
4. Confirm the change window, approval and recovery access.

## Apply
- Add/modify the rule in the correct position.
- Keep the rule narrow (specific source/destination/service).
- Commit/activate the policy.

## Post-checks
- Verify the rule is present and ordered correctly.
- Confirm expected traffic passes and unexpected traffic is still denied.
- Check logs for denies and session table for the new flow.
- After validation, confirm any pending commit and save as required by the platform.

## Rollback
Restore the original rules and order from the snapshot. Repeat the traffic tests.
