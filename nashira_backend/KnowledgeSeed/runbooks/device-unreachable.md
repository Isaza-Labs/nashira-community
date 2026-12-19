# Runbook: Device unreachable

## Evidence to gather
1. Ping/traceroute from a known point; check the management interface state.
2. `show_users` / `show_logging` if any session is still possible.
3. Inventory: last seen, site, role, management IP.
4. Upstream device: ARP/MAC for the management IP, interface state, routing.
5. If console access works, check device power supplies with `show_power` and
   cooling with `show_fan` and `show_temperature`. Otherwise check the site's
   power monitor or, for a PoE-powered device, `show_poe` on its upstream switch.

## Likely causes
- Device powered off or crashed.
- Management interface down or misconfigured.
- Routing/ACL/AAA blocking management access.
- Upstream link or port down.
- HA failover in progress.

## Remediation
- Confirm power and console access; check the upstream port and ARP.
- If a recent change touched management access, roll back.
- If HA, verify the peer is active and the failover completed.

## Rollback
Restore the last known-good management configuration snapshot.
