# Skill: config-management — backup, diff, and rollback

## Capture a baseline

1. Identify the device, platform and CLI mode. Use `execute_operation` with
   `na_snippets` to list intents (`snippets_listVendorCommands`) and resolve
   each command (`snippets_resolveVendorCommand`) before using `device_connect`.
2. Capture `show_running_config` and, where available, `show_startup_config`.
   Check for truncation. Store the complete snapshot in the approved backup
   location with the device, timestamp and source. Verify it can be retrieved.
3. Keep each snapshot immutable. Record a hash of the original and a separate
   hash after excluding known volatile lines such as capture timestamps.
   Use the same normalization rules for both sides of a diff.
4. Protect raw snapshots. Redact passwords, SNMP communities and keys from
   output shared with users or attached to tickets.

## Plan and verify the change

- Compare the proposal with the fresh baseline. Use `show_candidate_config`
  and `show_config_diff` where available. Check which versions the device
  compares. Some platforms compare startup with running configuration.
- Select a recovery source before writing. Check `show_archive`, `show_rollback`
  or `show_commit_history`. If using `archive_config`, confirm the write and
  record the resulting checkpoint or file. Verify the source matches the baseline.
- On AOS-CX, EOS and NX-OS, check that the fixed checkpoint name
  `nashira-pre-change` is unused before archiving. Stop if it already exists.
- On RouterOS v7, use `show_running_config` for comparisons. Its export omits
  sensitive values and defaults. The seeded `save_config` writes an unencrypted
  binary backup. Use the site's protected backup process for recovery and keep
  passwords out of the catalog.
- On IOS and IOS XE, both `configure_replace` and `rollback_config` use
  `force` and apply immediately without an interactive prompt. Compare startup
  with the pre-change snapshot and review the running diff first. A stale
  startup can discard unrelated changes. Saving the failed change to startup
  removes that recovery option.
- Follow `change-management` for approval. For `commit_confirmed`, establish
  the deadline, confirmation command and recovery access in advance. Confirm
  only after checking connectivity, service health and the resulting diff.
- Each `device_connect` call closes its SSH session when the batch ends.
  Use an interactive session for changes that require the same session to
  review a candidate or confirm a timed commit, including IOS XR.
- Use `save_config` where available and required. Check its description first.
  It can commit pending changes or write a backup file. Preserve the rollback
  source until validation is complete.
- On `extreme_exos`, the SSH runner cannot answer the save prompt, so the
  catalog omits `save_config`. After validation, have the operator run
  `save configuration` interactively and confirm it before rebooting.
- Capture a new snapshot and compare it with the approved result. On failure,
  follow the config rollback runbook. Check whether `rollback_config` or
  `configure_replace` changes running state immediately or stages a candidate.
  Report the outcome only after re-reading the device and repeating health checks.
