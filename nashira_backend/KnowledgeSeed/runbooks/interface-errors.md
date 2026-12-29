# Runbook: Interface errors

## Symptoms
- CRC, input, output, or drop counters increasing on an interface.
- Users report loss, slowness, or intermittent connectivity on that port.

## Evidence to gather
1. `show_interface_errors` and `show_interface_counters` — which counter is moving.
2. Check speed, duplex and link state with `show_interfaces`. On ArubaOS-Switch
   use `show_interfaces_brief` for link state. RouterOS `show_interface_errors`
   covers Ethernet ports. Use `show_interface_counters` for other interfaces.
3. Use `show_transceiver` to check optical power and temperature where available.
   Compare readings with the module's published limits if thresholds are absent.
4. `show_logging` — link up/down and error messages.
5. `show_etherchannel` / `show_spanning_tree` — bundle or loop involvement.

## Likely causes
- Bad cable, connector, or optic.
- Speed/duplex mismatch.
- Dirty fiber or failing transceiver.
- Storm or loop causing drops.
- Port-security or storm-control action.

## Remediation
- Compare two timestamped counter samples over a known interval. Preserve the original counters.
- Replace cable/optic or move to a known-good port.
- Fix duplex/speed or storm-control settings.
- Before isolating a bundle member, confirm approval, minimum link count and spare capacity.

## Rollback
Restore the port configuration snapshot if a config change was made.
