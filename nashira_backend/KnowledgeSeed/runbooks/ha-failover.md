# Runbook: HA failover

## Evidence to gather
1. Use `show_ha_status` to check peer health. On SR OS this reports standby
   and synchronization status. Verify the active role separately on both peers.
2. Check `show_logging` for the failover reason and synchronization events.
3. Peer link and heartbeat interface state.
4. Config sync status between peers.
5. Check power, fans and temperature on the failed unit with `show_environment`
   or the separate `show_power`, `show_fan` and `show_temperature` intents.

## Likely causes
- Peer link or heartbeat failure.
- Config out of sync.
- Hardware fault (power, fan, PSU).
- Software crash or upgrade.
- Manual failover.

## Remediation
- Confirm the standby is healthy and synced before failing back.
- Fix the peer link or config sync issue.
- Replace faulty hardware.
- Fail back only inside a maintenance window with approval.

## Rollback
If failback fails, verify peer health, synchronization and active role before using the approved recovery path. Escalate if the active role is ambiguous.
