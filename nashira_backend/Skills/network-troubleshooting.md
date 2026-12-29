# Skill: network-troubleshooting — evidence-first diagnosis

Start with read-only evidence. Record the symptom, affected devices and time range.
Use `search_knowledge` to find the matching runbook. Read the full procedure with
`get_knowledge_article` using the returned ID or slug, then check for recent changes.

## Order of evidence

1. **Reachability** — is the device up? Ping/traceroute from a known point, management
   interface state, last seen in inventory.
2. **Interface health** — `show_interface_errors`, `show_interface_counters`,
   `show_interfaces`: CRC/input errors, drops, duplex/speed mismatch, flapping.
3. **Layer 2** — `show_mac_table`, `show_vlans`, `show_spanning_tree`,
   `show_etherchannel`, `show_lldp_neighbors`, `show_port_security`,
   `show_storm_control`.
4. **Layer 3** — `show_route_table`, `show_arp`, `show_vrf`, `show_bgp_summary` /
   `show_bgp_neighbors`, `show_ospf_neighbors` / `show_ospf_interface`.
5. **System** — `show_cpu`, `show_memory`, `show_temperature`, `show_power`,
   `show_fan`, `show_logging`, `show_ntp`, `show_license`, `show_filesystem`.
6. **Telemetry** — syslog, NetFlow top talkers, SNMP counters, interface graphs.

## Common patterns

| Symptom | First checks |
|---|---|
| Link down / flapping | interface errors, transceiver, `show_logging`, cable/optics |
| BGP neighbor not up | `show_bgp_neighbors`, `show_logging`, `show_route_table`, NTP/clock, ACLs |
| OSPF adjacency stuck | `show_ospf_interface`, MTU, area, authentication, `show_logging` |
| High CPU | `show_cpu`, `show_logging`, process list, control-plane traffic |
| Slow / lossy | interface counters, QoS, `show_policy_map`, storm control, NetFlow |
| Device unreachable | management interface, `show_users`, AAA, routing to management, power |
| HA failover | `show_ha_status`, `show_logging`, peer link, config sync |

## Rules

- Read-only first. Do not change anything until the evidence points at a cause.
- Name the device, interface, and exact counter or log line in the diagnosis.
- Resolve each intent for the target platform. If unavailable, report the missing
  check and use another supported source of evidence.
- Inspect the output for CLI errors even when the runner returns `ok: true`.
  Use `show_power` for device power and `show_poe` for power supplied to ports.
- Capture the command and redact sensitive output before sharing it. Load
  `change-management` and `config-management` before remediation that changes state.
