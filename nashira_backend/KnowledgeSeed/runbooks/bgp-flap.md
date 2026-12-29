# Runbook: BGP flap

## Symptoms
- BGP session resets repeatedly; prefixes withdraw and re-advertise.
- Logs show `%BGP-5-ADJCHANGE` down/up pairs.

## Evidence to gather
1. `show_bgp_summary` / `show_bgp_neighbors` — peer state, uptime, prefixes, last reset reason.
   Check the output for CLI errors and verify the peer and address family even
   when the runner returns `ok: true`. The Comware entries query IPv4 unicast on Comware 7.
2. `show_logging` — BGP messages around the flap times.
3. `show_route_table` — whether the peer's prefixes are present.
4. `show_ntp` — check clock offsets before correlating logs across peers.
5. Interface counters on the peer link — errors, drops, flapping.

## Likely causes
- Link instability or interface errors.
- MTU mismatch on the peer link.
- BGP timers or hold-time too aggressive.
- Authentication mismatch.
- Route churn / max-prefix limit hit.
- Control-plane CPU or memory pressure.

## Remediation
- Fix the underlying link/MTU/timer issue; do not just clear the session.
- If max-prefix was hit, confirm the peer's advertised prefix count before raising the limit.
- After a change, verify the session stays up for at least one hold-time cycle and prefixes are present.

## Rollback
Restore the pre-change BGP configuration snapshot and re-verify the session.
