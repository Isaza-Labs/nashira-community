# Runbook: High CPU

## Evidence to gather
1. `show_cpu` — utilization and top processes.
2. `show_logging` — process crashes, routing churn, ARP storms.
3. `show_interfaces` / `show_interface_counters` — broadcast storms, errors.
4. `show_route_table` / `show_bgp_summary` — route churn or flapping.
5. `show_memory` — memory pressure and leaks.

## Likely causes
- Routing protocol churn (BGP/OSPF flaps).
- Broadcast storm or loop.
- Control-plane traffic (SNMP polling, SSH brute force).
- Process bug or memory leak.
- QoS/policy processing on a large policy.

## Remediation
- Stop the source of churn (fix the flapping peer/link, break the loop).
- Rate-limit control-plane traffic.
- Restart the offending process only if safe and approved.
- If a recent change caused it, roll back.

## Rollback
Restore the pre-change snapshot if a config change is implicated.
