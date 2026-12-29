# Skill: change-management — windows, approvals, evidence

## Before execution

1. Record the change request, owner, reason, devices, proposed diff and success
   criteria. Use the site's change system to verify the maintenance window,
   freeze status and required approvals. Stop if authorization is missing.
2. Assess the blast radius. Include dependent sites, routing peers, redundant
   paths and management access. Identify an independent recovery path.
3. Obtain approval for the exact diff and rollback plan. Record the approver,
   time and scope. Respect separation of duties and request fresh approval if
   the scope changes. Follow the platform's confirmation rules for writes.
4. Follow `config-management` to capture a fresh snapshot. Compare it with the
   approved baseline, check current health and validate the proposal. Stop on
   unexpected drift or failed pre-checks.

## Execution and recovery

- Apply the smallest approved step and repeat the health checks before expanding
  to more devices. Stop on unexpected changes or loss of access.
- On failed post-checks, follow the approved rollback plan. If the result of
  a command is unknown, check live state before retrying or rolling back.
  Escalate if safe recovery cannot be verified.
- Record whether the change completed, failed or was rolled back. Never report
  success solely because the command was accepted.

## Evidence

Attach the request ID, requester, approver, executor, window, timestamps, device
and site, redacted diff, pre- and post-checks, snapshot references and hashes,
and any rollback or escalation events to the change record. Note missing
evidence explicitly.
