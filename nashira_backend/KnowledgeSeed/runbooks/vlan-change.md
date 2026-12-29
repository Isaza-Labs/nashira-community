# Runbook: VLAN change

## Pre-checks
1. Snapshot the target device config.
2. Confirm the VLAN id is unused or already exists as expected (`show_vlans`; `show_vlan_interfaces` where VLAN interfaces are used).
3. Confirm trunk/access ports and the uplink carry the VLAN (`show_vlans`, `show_etherchannel`).
4. Check spanning-tree state for the VLAN (`show_spanning_tree`).
5. Confirm the change window and approval.

## Apply
- Create/modify the VLAN and assign ports.
- On trunk links, add the VLAN to the allowed list.
- Activate the approved change. Preserve the rollback source until checks pass.

## Post-checks
- `show_vlans` shows the VLAN and expected ports.
- `show_mac_table` learns MACs in the VLAN.
- `show_spanning_tree` is stable; no topology change storm.
- Connectivity test from a host in the VLAN.
- After validation, confirm any pending commit and save as required by the platform.

## Rollback
Restore the previous port assignments and trunk lists. Delete the VLAN only if this change created it and no other service uses it. Repeat the connectivity checks.
