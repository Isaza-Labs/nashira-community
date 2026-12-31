# Backend regression check

The backend regression workflow runs the offline backend test suite on pull
requests and on pushes to `main`. It writes TRX and JUnit result files, then
runs `scripts/regression-verdict.py` against `tests/known-failures.json` to
decide whether the run is green or red.

## Known failures

`tests/known-failures.json` records failures that are understood and tracked
by exact test name, including theory arguments. Tests are never skipped or
filtered out to hide a failure, so an unexpected pass remains visible.

The file has a `schemaVersion`, a `minimumTotalTests` baseline, and an
`entries` list. Each entry has:

| Field | Meaning |
|---|---|
| `name` | Exact test name as it appears in the TRX results, including theory arguments. |
| `environment` | Environment where the failure is recorded. This workflow uses `offline`. |
| `kind` | `env`, `missing-fixture`, or `flake`. |
| `signature` | Stable substring or regular expression of the failure message. |
| `signatureType` | `substring` or `regex`. |
| `reason` | Why the failure is expected in this environment. |
| `trackingNote` | How the failure is tracked and what must happen to retire it. |
| `dateAdded` | ISO date (`YYYY-MM-DD`) when the entry was added. |
| `expiry` | ISO date (`YYYY-MM-DD`) when the entry should be reviewed. |

The verdict is red when:

- a failure is not listed;
- a listed failure has a different signature;
- a listed test is skipped or missing from the results;
- a listed name matches more than one result row;
- the run is aborted, crashed, or has an unexpected run-level error;
- the results are missing, malformed, or inconsistent with the summary or JUnit
  results;
- the test command exits abnormally or disagrees with the recorded failures; or
- the total test count drops below `minimumTotalTests` or reaches zero.

A listed `env` or `missing-fixture` test that passes is reported as an
unexpected pass and is ready to retire. An entry past its `expiry` date is
reported. Expiry is currently report-only.

Each listed entry must match exactly one result row. If a listed name matches
more than one row, including truncated display names shared by several tests,
the run is red as ambiguous. A rerun must also return exactly one row for the
target. Unlisted duplicate names are not rejected; any failure among them is
still a new failure.

Listed flakes get one targeted rerun. The rerun runs the test method, so all
theory cases of that method run; the verdict still requires the exact test
name to be present in the rerun. Passing on the rerun stays green with a flake
note; failing twice is red.

When JUnit results are supplied, the primary result file must be TRX. The
verdict checks that the JUnit failing tests and known-failure signatures agree
with TRX without running another rerun.

## Adding an entry

Add an entry only for a failure that reproduces in the target environment.
Use the exact test name from the result file, never a whole test class. Pick
the narrowest stable signature that identifies the expected failure, and set
an expiry date for reviewing the entry. Keep the reason and tracking note
specific enough for someone else to verify or retire the entry.

Do not edit the workflow to skip or filter the test. Do not add an entry for a
failure that has not been reproduced in the environment where the workflow
runs.

The seeded list must be confirmed on the first real hosted run. Adjust it
only from failures that reproduce there, using exact names and messages from
that run.

## Retiring an entry

Fix the cause and remove the entry in the same change. If a listed `env` or
`missing-fixture` test starts passing, the verdict reports it as an unexpected
pass so the entry can be removed. Renewing an expired entry requires a new
expiry date and an updated reason.
