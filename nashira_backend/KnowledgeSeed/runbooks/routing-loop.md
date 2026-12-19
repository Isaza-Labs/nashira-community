# Runbook: Routing loop

## Symptoms
- TTL exceeded / traceroute loops between two or more hops.
- High CPU and interface utilization on the loop path.
- Intermittent or total loss for affected prefixes.

## Evidence to gather
1. `show_route_table` on each hop — next-hop for the affected prefix.
2. `show_bgp_summary` / `show_ospf_neighbors` — flapping or unexpected adjacencies.
3. `show_logging` — routing protocol messages.
4. `show_interfaces` — utilization and errors on the loop path.
5. Traceroute from both ends.

## Likely causes
- Static route pointing back into the path.
- Redistribution loop between routing protocols.
- Summarization or default route conflict.
- BGP next-hop resolution loop.

## Remediation
- Break the loop by correcting the next-hop or removing the offending route.
- Fix redistribution filters or summarization.
- Verify with traceroute and route table on every hop.

## Rollback
Restore the pre-change routing configuration snapshot.
