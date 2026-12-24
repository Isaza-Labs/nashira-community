# Vendor command seed catalogue

Each `<platform>.yaml` here seeds the `vendor_commands` table at boot, via
`VendorCommandSeeder`. That table is what
`GET /api/vendor-commands/resolve` (`snippets_resolveVendorCommand` in the
`na_snippets` spec) reads, so an empty directory means every resolve call
404s and the agent falls back to hardcoding one vendor's syntax into a
workflow — which is the exact failure the catalogue exists to prevent.

## What a row means

The key is `(intent, platform)`:

- **`intent`** is a stable, vendor-neutral name — `show_interfaces`,
  `show_bgp_summary`. It is what a workflow node asks for.
- **`platform`** is the Netmiko `device_type` already stored on
  `Device.Platform`, so resolving is a direct join rather than a mapping
  table nobody maintains. Canonical values live in
  `deploy/python/nashira_ssh_parsers.py` (`VENDOR_FAMILY`).

A workflow requesting `show_interfaces` resolves to `show interfaces` on
Cisco IOS and Junos, and `show interface` on SR Linux.

## Verification limits

**Unverified on hardware.** The new commands, including the six new catalogs
for Aruba AOS-CX, ArubaOS-Switch, Comware, RouterOS, Risecom ROS and ExtremeXOS, have
not been tested on physical devices. Check the model, release, enabled features
and CLI mode before use. The SSH runner can return `ok: true` for a CLI syntax
error. Inspect the output for errors and the expected fields before using it
as evidence. Verify the resulting device state after every write.

The table lists documentation used for spot checks. A mapping records the
command Nashira will seed. Its presence does not guarantee that the command
was checked against a manual or works on a particular device. A missing
mapping means only that the catalog omits that platform and intent pair.

The runner key `risecom_ros` targets **Raisecom ISCOM ROS 3.0** here. There
is no separate Risecom manual behind this catalog. Each entry cites a section
of one of the two Raisecom manuals below. Confirm the device family and release
before use. The catalog excludes ISCOM2026, which has different port statistics
syntax (sections 3.183–3.184). After `write`, check the CLI response and compare
`show startup-config` with the intended configuration.

| Platform | Command references |
|---|---|
| ExtremeXOS | [Port status](https://documentation.extremenetworks.com/exos_commands_32.4/GUID-CF09F1C4-D76D-482E-B76A-B23FF1058828.shtml), [receive errors](https://documentation.extremenetworks.com/exos_commands_32.2/GUID-F1FBC0DB-260C-4C59-B9EE-777EC423A677.shtml), [counters](https://documentation.extremenetworks.com/switchengine_commands_32.1/GUID-85E5AC3E-BE76-4BD4-B413-4D036FC2481D.shtml), [virtual routers](https://documentation.extremenetworks.com/exos_commands_32.4/GUID-30707CA5-8583-4CF8-90AC-CD854C83DE7D.shtml), [file listing](https://documentation.extremenetworks.com/exos_commands_31.3/GUID-0CD705E3-8F65-47F5-A419-452A0BE4F0C9.shtml), [boot selection](https://documentation.extremenetworks.com/exos_commands_31.3/GUID-53675F50-3059-4670-B833-FE9A964C92C6.shtml) and [saving configuration](https://documentation.extremenetworks.com/exos_30.6/GUID-BB723584-7FCF-4B29-90B3-E22C4290D4F1.shtml) |
| ArubaOS-Switch | [Interface counters and status](https://arubanetworking.hpe.com/techdocs/AOS-Switch/16.10/Aruba%203810M%265400R%20Management%20and%20Configuration%20Guide%20for%20ArubaOS-Switch%2016.10.pdf#page=237), [total and free memory](https://arubanetworking.hpe.com/techdocs/AOS-S/16.11/MCG/KB/content/kb/sh-sys-asi.htm), [BGP](https://arubanetworking.hpe.com/techdocs/AOS-S/16.11/MRG/KB/content/kb/dis-bgp-inf.htm), [broadcast storms](https://arubanetworking.hpe.com/techdocs/AOS-S/16.11/MCG/KB/content/kb/sho-fau-fin-bro-sto.htm), [power supplies](https://arubanetworking.hpe.com/techdocs/AOS-S/16.11/MCG/KB/content/kb/sho-sys-pow-sup.htm), [fans](https://arubanetworking.hpe.com/techdocs/AOS-S/16.11/MCG/KB/content/kb/sho-sys-fan.htm), [temperature](https://arubanetworking.hpe.com/techdocs/AOS-S/16.11/MCG/KB/content/kb/sho-sys.htm) |
| AOS-CX | [Configured users and groups](https://arubanetworking.hpe.com/techdocs/AOS-CX/10.18.xxxx/HTML/CLI_6200/user-and-group-commands/show-user-list.html), [EVPN](https://arubanetworking.hpe.com/techdocs/AOS-CX/10.17.1000/HTML/CLI_8100-8360/GUID-605D8108-5679-4A5C-8F6D-7ED8BE1EC72A.html), [port security](https://arubanetworking.hpe.com/techdocs/AOS-CX/10.13/HTML/security_6200-6300-6400/Content/Chp_Port_sec/Port_sec_cmds/sho-por-acc-por-sec-int-por-sta-fl-10.htm), [checkpoint creation](https://arubanetworking.hpe.com/techdocs/AOS-CX/10.15/HTML/fundamentals_5420-6200/Content/Chp_Cfg_FW_mgt/Chk_cmds/cop-run-con-st-con-che-che-nam.htm), [listing](https://arubanetworking.hpe.com/techdocs/AOS-CX/10.18.xxxx/HTML/CLI_8100-8360/checkpoint-commands/show-checkpoint.html) and [rollback](https://arubanetworking.hpe.com/techdocs/AOS-CX/10.18.xxxx/HTML/CLI_8100-8360/checkpoint-commands/checkpoint-rollback.html) |
| Arista EOS | [Environment and cooling](https://www.arista.com/en/um-eos/eos-environment-commands), [supervisor redundancy](https://www.arista.com/en/um-eos/eos-supervisor-redundancy), [checkpoint commands](https://www.arista.com/en/um-eos/eos-command-line-interface-cli) |
| Cisco NX-OS | [System QoS and policy maps](https://www.cisco.com/c/en/us/td/docs/dcn/nx-os/nexus9000/105x/command-reference/show/b_n9k_show_commands_1051/m_p_showcmds.html) |
| Cisco IOS and IOS XE | [Catalyst power supplies](https://www.cisco.com/c/en/us/td/docs/switches/lan/catalyst3750x_3560x/software/release/15-2_4_e/configurationguide/b_1524e_consolidated_3750x_3560x_cg/b_1524e_consolidated_3750x_3560x_cg_chapter_0111110.html), [IOS XE QoS](https://www.cisco.com/c/en/us/td/docs/switches/lan/catalyst9300/software/release/26-x/command_reference/b_26x_9300_cr/qos_commands.html), [forced configuration replacement](https://www.cisco.com/c/en/us/td/docs/ios-xml/ios/config-mgmt/configuration/xe-16-6/config-mgmt-xe-16-6-book/cm-config-rollback-confirmed-change.pdf#page=3) |
| Junos | [Viewing configuration](https://www.juniper.net/documentation/us/en/software/junos/cli-reference/topics/ref/command/show-configuration.html), [storm control profiles](https://www.juniper.net/documentation/us/en/software/junos/cli-reference/topics/ref/statement/storm-control-profiles-rate-limiting.html), [authentication order](https://www.juniper.net/documentation/us/en/software/junos/user-access/topics/topic-map/junos-os-authentication-order.html), [routing instances](https://networkingdocs.hpe.com/documentation/us/en/software/junos/cli-reference/topics/ref/command/show-route-instance.html), [SNMP counters](https://www.juniper.net/documentation/us/en/software/junos/cli-reference/topics/ref/command/show-snmp-statistics.html), [Routing Engine roles](https://www.juniper.net/documentation/us/en/software/junos/cli-reference/topics/ref/command/show-chassis-routing-engine.html) |
| Huawei VRP | [Diagnostic information](https://info.support.huawei.com/network/ptmngsys/Web/help/en/help.html), [file system](https://info.support.huawei.com/network/ptmngsys/Web/tsrev_s/en/content/s/28_edesk_system_software_upload_failure/edesk_system_software_upload_failure_edesk003.html), [AAA](https://info.support.huawei.com/network/ptmngsys/Web/tsrev_s/en/content/s/33_edesk_RADIUS_Authentication_Fails/edesk_RADIUS_Authentication_Fails_edesk001.html), [traffic policy definitions](https://info.support.huawei.com/network/ptmngsys/Web/tsrev_s/en/content/s/31_MQC_Configuration_Does_Not_Take_Effect/edesk_MQC_Configuration_Does_Not_Take_Effect_edesk001.html), [applied policies](https://info.support.huawei.com/network/ptmngsys/Web/tsrev_ar/en/content/ar/05_edesk_private_servers_global_address/edesk_private_servers_global_address_edesk004.html) |
| Cisco ASA | [File system](https://www.cisco.com/c/en/us/td/docs/security/asa/asa-cli-reference/S/asa-command-ref-S/show-f-to-show-ipu-commands.html), [SNMP statistics](https://www.cisco.com/c/en/us/td/docs/security/asa/asa-cli-reference/S/asa-command-ref-S/show-s-commands.html), [environment sensors](https://www.cisco.com/c/en/us/td/docs/security/asa/asa-cli-reference/S/asa-command-ref-S/show-d-to-show-e-commands.pdf#page=54) |
| Cisco IOS XR | [Interface policy statistics](https://www.cisco.com/c/en/us/td/docs/iosxr/cisco8000/qos/b-qos-cr-cisco8000/b-qos_chapter_010.html), [storage](https://www.cisco.com/c/en/us/td/docs/iosxr/asr9000/general-administration/command/b-general-administration-command-ios-xr-asr9000/mx-file-system-commands.html), [terminal diagnostics](https://www.cisco.com/c/en/us/td/docs/routers/xr12000/software/xr12k_r5-1/adv_system/command/reference/b_advsys_cr51xr12k.pdf#page=139) |
| FortiGate | [NTP synchronization and offset](https://community.fortinet.com/fortigate-3/troubleshooting-tip-ntp-synchronization-issue-97166), [traffic shaper statistics](https://community.fortinet.com/fortigate-3/technical-tip-monitoring-traffic-shaping-92855), [transceiver status](https://docs.fortinet.com/document/fortigate/7.4.4/administration-guide/620045) |
| MikroTik RouterOS | [Active sessions](https://help.mikrotik.com/docs/spaces/ROS/pages/8978504/User), [Ethernet diagnostics](https://manual.mikrotik.com/docs/wired-connections/ethernet/), [single sample over SSH](https://manual.mikrotik.com/docs/management-tools/ssh/), [exports and undo history](https://manual.mikrotik.com/docs/getting-started/configuration-management/), [binary backups](https://manual.mikrotik.com/docs/getting-started/configuration-management/backup/) |
| Risecom ROS (`risecom_ros`) | Raisecom ISCOM ROS 3.0 [Command Reference](https://www.svpro.ru/pdf/bib/RAISECOM%20Series%20Switch%20Command%20Reference%20Version%203.0.pdf) including [saving to flash, §3.294](https://www.svpro.ru/pdf/bib/RAISECOM%20Series%20Switch%20Command%20Reference%20Version%203.0.pdf#page=226), and [Configuration Guide, chapter 12](https://www.slideshare.net/slideshow/raisecom-switch-software-configuration-guidepdf/264988425) |
| Nokia SR Linux | [LAG and network-instance reports](https://documentation.nokia.com/srlinux/26-10/books/system-mgmt/pre-defined-show-reports.html), [datastores and checkpoints](https://documentation.nokia.com/srlinux/25-10/books/config-basics/configuration-management.html), [interface statistics](https://documentation.nokia.com/srlinux/25-7/books/interfaces/display-interface-statistics.html), [QoS](https://documentation.nokia.com/srlinux/26-10/books/qos/display-qos-statistics.html), [BGP neighbors](https://documentation.nokia.com/srlinux/26-3/books/advanced-solutions/acg2214-bgp-sr-prefix-sid.html) |
| Nokia SR OS | [BGP peers](https://documentation.nokia.com/sr/24-3/7750-sr/cli-books/clear-monitor-show-tools-commands/cmst-n-commands.html), [STP and redundancy synchronization](https://documentation.nokia.com/sr/25-3/7750-sr/cli-books/clear-monitor-show-tools-commands/cmst-s-commands-stee-4.html), [SAP QoS policies and assignments](https://documentation.nokia.com/sr/25-10/7750-sr/cli-books/clear-monitor-show-tools-commands/cmst-s-commands-s-pm-1.html), [port details](https://documentation.nokia.com/sr/23-10-3/cli-books/clear-monitor-show-tools-commands/cmst-p-commands.html), [optical diagnostics](https://documentation.nokia.com/sr/25-7/7750-sr/books/interface-configuration/digital-diagnostics-monitor.html) |
| Comware | [IRF](https://www.h3c.com/en/d_202001/1265202_294551_0.htm), [temperature](https://www.h3c.com/en/Support/Resource_Center/EN/Switches/Catalog/S6890/S6890/Technical_Documents/Diagnose___Maintain/Troubleshooting/H3C_S6890_TG-6W10/), [storage](https://www.h3c.com/en/d_202306/1874453_294551_0.htm), [AAA domains](https://www.h3c.com/en/d_202602/2759408_294551_0.htm), [QoS policies](https://www.h3c.com/en/d_202507/2600518_294551_0.htm), [configuration files](https://www.h3c.com/en/d_202503/2373150_294551_0.htm), [target configuration](https://www.h3c.com/en/d_202404/2100826_294551_0.htm), [diagnostic output](https://www.h3c.com/en/d_202511/2685499_294551_0.htm) |

## Schema

```yaml
platform: cisco_ios          # Netmiko device_type; matches Device.Platform
description: Free text describing the catalogue.
commands:
  - intent: show_version
    command: show version
    description: Software version, model, uptime and hardware summary.
    read_only: true          # default true; false marks a command that changes state
    parser_template: null    # optional TextFSM template name, only when the
                             # runner's built-in templates do not cover it
```

`read_only: false` is not a substitute for the SSH policy. `SshCommandPolicy`
classifies every command it is handed independently of this catalogue, and a
`save_config` entry is still a mutation there. The flag exists so a catalogue
entry that mutates cannot be treated as a `show` by the idempotency tier.

## Adding a platform

1. Drop a `<device_type>.yaml` here using the schema above.
2. Confirm the `device_type` is in `VENDOR_FAMILY` in
   `deploy/python/nashira_ssh_parsers.py`, or the SSH runner will connect
   as `generic_ssh` and parse nothing. That file is also where the vendor
   family lives — the catalogue deliberately does not repeat it, because a
   second copy would only drift from the one the runner reads.
3. If a command needs structured output the runner cannot parse, add the
   TextFSM template under `deploy/python/ntc_templates_extra/` and name it
   in `parser_template`.

Seeding is idempotent per `(intent, platform)` and includes soft-deleted
rows: an operator who removed an entry decided something, and a redeploy
does not quietly bring it back.
On existing installations, compare stored commands with the YAML when
upgrading. The seeder skips existing rows, including outdated commands.

## Capability matrix

All 18 catalogs provide `show_version`, `show_interfaces`, `show_route_table`,
interface errors and counters, and logging. The table lists additional configuration
reads and every write intent. Commands depend on the device model, software release,
enabled features and CLI mode. Check the command description before execution.

| Platform | Running config | Candidate | Diff | Commit history | Config write / rollback |
|---|---|---|---|---|---|
| `arista_eos` | ✓ | ✓ | ✓ | ✓ | `save_config`, `configure_replace`, `archive_config`, `rollback_config`, `commit_confirmed` |
| `aruba_aoscx` | ✓ | — | ✓ | — | `save_config`, `archive_config`, `rollback_config` |
| `aruba_osswitch` | ✓ | — | — | — | `save_config` |
| `cisco_asa` | ✓ | — | — | — | `save_config` |
| `cisco_ios` | ✓ | — | ✓ | — | `save_config`, `configure_replace`, `rollback_config`, `archive_config` |
| `cisco_nxos` | ✓ | — | ✓ | — | `save_config`, `rollback_config`, `archive_config` |
| `cisco_xe` | ✓ | — | ✓ | — | `save_config`, `configure_replace`, `rollback_config`, `archive_config` |
| `cisco_xr` | ✓ | ✓ | ✓ | ✓ | `commit_confirmed`, `rollback_config` |
| `extreme_exos` | ✓ | — | — | — | — |
| `fortinet` | ✓ | — | — | — | `save_config` |
| `hp_comware` | ✓ | ✓ | ✓ | ✓ | `save_config`, `commit_confirmed` |
| `huawei` | ✓ | ✓ | — | ✓ | `save_config` |
| `juniper_junos` | ✓ | ✓ | ✓ | ✓ | `commit_confirmed`, `rollback_config` |
| `linux` | — | — | — | — | — |
| `mikrotik_routeros` | ✓ | — | — | — | `save_config` |
| `nokia_srl` | ✓ | — | — | ✓ | `save_config`, `archive_config` |
| `nokia_sros` | ✓ | ✓ | ✓ | ✓ | `save_config`, `commit_confirmed`, `rollback_config` |
| `risecom_ros` | ✓ | — | — | — | `save_config` |

Use `snippets_listVendorCommands` to check coverage for a specific platform.
Switching intents include STP, EtherChannel, port security, storm control, QoS
and policy maps. Routing intents cover VRFs, BGP neighbors, EVPN and OSPF
interfaces. Operational checks include NTP, AAA, SNMP, HA, licenses, boot,
filesystems, transceivers, power, fans, temperature and technical support.
`show_power` checks device power supplies or sensors. Use `show_poe` for port
power on IOS, IOS XE and ArubaOS-Switch.

On ExtremeXOS, port status, receive errors and counters use `no-refresh` to
return a single sample. Check [transmit errors](https://documentation.extremenetworks.com/switchengine_commands_32.1/GUID-36E65883-564F-44BD-993F-65B51A183D41.shtml)
separately with `show ports txerrors no-refresh`.

The `extreme_exos` catalog omits `save_config` because the SSH runner cannot
answer the confirmation prompt. Unsaved changes are lost on reboot. After
validation, the operator must run `save configuration` interactively and
confirm the save. Check the boot configuration with `show_boot` before and
after saving.

On [IOS XR](https://www.cisco.com/c/en/us/td/docs/iosxr/asr9000/general-administration/command/b-general-administration-command-ios-xr-asr9000/m_yr_conf.html),
`show_config_diff` compares the candidate with the running configuration in
global configuration mode. In EXEC mode, use `show_rollback` to preview the
effect of undoing the latest commit. Check its ID again before `rollback_config`.

The SSH runner cannot answer interactive prompts. On Comware,
`configuration replace file` requires system view and asks whether to save the
current configuration. `archive configuration` asks for confirmation and
`display diagnostic-information` asks where to send the output. The catalog
omits these operations. Use `show_archive` or `show_commit_history` to inspect
available recovery points.

The Comware BGP entries query IPv4 unicast peers using
[Comware 7 syntax](https://www.h3c.com/en/d_202507/2578563_294551_0.htm).
[Older releases](https://www.h3c.com/en/d_200711/210910_294551_0.htm)
omit the `ipv4` keyword.

On Huawei VRP, `commit trial` and `rollback configuration last 1` can require
interactive confirmation. The [CloudEngine rollback example](https://www.scribd.com/document/925385666/Basic-Configuration)
shows the Y/N prompt. Use `show_commit_history` and `show_rollback` to inspect
changes, then perform recovery interactively. Use an interactive session for
`save_config` too if the device prompts on save.

On SR Linux, the runner defaults to `direct_exec: true`. Each command opens a
new SSH channel and ignores `setup_commands`. The catalog therefore omits
candidate inspection, diff, confirmed commit and checkpoint restore. Use one
interactive candidate session for recovery. `save_config` writes the running
configuration to startup without committing a candidate.

The SR Linux [IPv4 route summary](https://documentation.nokia.com/srlinux/26-3/books/pdf/Advanced_Configuration_Guide_26.3.pdf#page=29)
includes prefixes and next hops in the default network-instance. The
[system model](https://documentation.nokia.com/srlinux/25-10/books/data-model-reference/srl_nokia-system_0.html)
provides separate lists for commits, checkpoints and licenses. The catalog
queries only the validity flag for each license to avoid returning license data.

On SR Linux, `show_spanning_tree` requires 25.10 or later and queries management
STP instances under `system network-instance protocols mgmt-stp`. The
[25.10 system model](https://documentation.nokia.com/srlinux/25-10/books/data-model-reference/srl_nokia-system_0.html)
lists the 7220 IXR-D3 and IXR-D3L for this feature. The
[CLI wildcard](https://documentation.nokia.com/srlinux/25-10/books/system-mgmt/cli-interface.html)
matches all configured instance names.

On SR OS, `show service id <service-id> stp` requires a service ID, so the
catalog omits `show_spanning_tree`. Use `show_qos` for SAP ingress policies
and `show_policy_map` for the policy IDs assigned to each SAP.

On AOS-CX, EOS and NX-OS, `archive_config` and `rollback_config` share the fixed
checkpoint name `nashira-pre-change`. Check `show_archive` before creating it.
Stop if the name is in use. EOS overwrites an existing file of the same name.
Verify the checkpoint belongs to this change
before restoring it. The AOS-CX listing command requires 10.08 or later.

Before a write, verify the rollback source against the approved snapshot.
Some rollback commands stage a candidate that needs a separate commit.
For a timed commit, check the timeout and confirmation command before applying.
A backup file or checkpoint may contain secrets. Restrict access to it.

## Platforms not shipped here

The runner's `generic` platform has no catalog. For the following runner names,
select the corresponding catalog key after checking the device OS. The resolver
matches the platform string exactly and does not expand aliases.

| Runner name | Catalog key |
|---|---|
| `juniper` | `juniper_junos` |
| `aruba_os`, `hp_procurve` | `aruba_osswitch` |
| `huawei_vrp`, `huawei_vrpv8` | `huawei` |
