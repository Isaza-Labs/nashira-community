#!/usr/bin/env python3
"""Evaluate backend test results against tests/known-failures.json.

Exit status is 0 for a green verdict and 1 for a red verdict. All inputs are
treated as data: malformed known-failures files, malformed result files, and
inconsistent summaries fail closed.
"""

from __future__ import annotations

import argparse
import dataclasses
import datetime as _datetime
import json
import re
import shlex
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import xml.parsers.expat as expat
from collections import Counter, defaultdict
from pathlib import Path
from typing import Callable

KNOWN_FAILURES_SCHEMA_VERSION = 1
ALLOWED_KINDS = frozenset({"env", "missing-fixture", "flake"})
ALLOWED_ENVIRONMENTS = frozenset({"offline"})
ALLOWED_SIGNATURE_TYPES = frozenset({"substring", "regex"})
TOP_LEVEL_KEYS = frozenset({"schemaVersion", "minimumTotalTests", "entries"})
ENTRY_KEYS = frozenset(
    {
        "name",
        "environment",
        "kind",
        "signature",
        "signatureType",
        "reason",
        "trackingNote",
        "dateAdded",
        "expiry",
    }
)

MAX_RESULTS_FILE_BYTES = 128 * 1024 * 1024
METHOD_NAME_RE = re.compile(r"[A-Za-z_][A-Za-z0-9_.+]*")
PLACEHOLDER_RE = re.compile(r"\{(method|results_dir)\}")
ABORT_CRASH_RE = re.compile(
    r"(?i)(test run (?:was )?aborted|run was aborted|test execution was aborted"
    r"|test host(?:\s+process)?\b.*?\b(?:crashed|exited|terminated|aborted)"
    r"|testhost(?:\s+process)?\b.*?\b(?:crashed|exited|terminated|aborted)"
    r"|has crashed)",
    re.DOTALL,
)
SUMMARY_ERROR_RE = re.compile(r"(?i)(\berror\b|\babort(?:ed|ion)?\b|\bcrashed?\b)")
NON_NORMAL_TRX_COUNTERS = (
    "aborted",
    "inconclusive",
    "passedButRunAborted",
    "notRunnable",
    "disconnected",
    "warning",
    "completed",
    "inProgress",
    "pending",
)


class VerdictError(Exception):
    """Raised for malformed inputs; callers fail closed."""


@dataclasses.dataclass(frozen=True)
class KnownFailure:
    name: str
    environment: str
    kind: str
    signature: str
    signature_type: str
    reason: str
    tracking_note: str
    date_added: _datetime.date
    expiry: _datetime.date

    def matches(self, message: str) -> bool:
        if self.signature_type == "substring":
            return self.signature in message
        return re.search(self.signature, message) is not None


@dataclasses.dataclass(frozen=True)
class KnownFailures:
    minimum_total_tests: int
    entries: dict[str, KnownFailure]


@dataclasses.dataclass(frozen=True)
class TestOutcome:
    name: str
    outcome: str  # "passed", "failed", or "skipped"
    message: str = ""


@dataclasses.dataclass
class Verdict:
    red: bool
    total_tests: int
    minimum_total_tests: int
    known_failures: list[str]
    new_failures: list[str]
    signature_mismatches: list[str]
    unexpected_passes: list[str]
    flake_notes: list[str]
    expired: list[tuple[str, str]]
    red_reasons: list[str]


def _reject_duplicate_json_keys(pairs: list[tuple[str, object]]) -> dict[str, object]:
    result: dict[str, object] = {}
    for key, value in pairs:
        if key in result:
            raise VerdictError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def _non_empty_string(obj: dict, key: str, where: str) -> str:
    value = obj.get(key)
    if not isinstance(value, str) or not value.strip():
        raise VerdictError(f"{where}: '{key}' must be a non-empty string")
    return value


def _iso_date(value: str, key: str, where: str) -> _datetime.date:
    try:
        return _datetime.date.fromisoformat(value)
    except ValueError as exc:
        raise VerdictError(f"{where}: '{key}' must be an ISO date (YYYY-MM-DD)") from exc


def load_known_failures(path: Path) -> KnownFailures:
    try:
        raw = path.read_text(encoding="utf-8")
    except OSError as exc:
        raise VerdictError(f"cannot read known-failures file: {path}") from exc
    try:
        data = json.loads(raw, object_pairs_hook=_reject_duplicate_json_keys)
    except json.JSONDecodeError as exc:
        raise VerdictError(
            f"known-failures file is not valid JSON: {exc.msg} at line {exc.lineno}"
        ) from exc
    if not isinstance(data, dict):
        raise VerdictError("known-failures file must contain a JSON object")

    unknown_top = sorted(set(data) - TOP_LEVEL_KEYS)
    if unknown_top:
        raise VerdictError(
            "known-failures file has unknown top-level keys: " + ", ".join(unknown_top)
        )
    missing_top = sorted(TOP_LEVEL_KEYS - set(data))
    if missing_top:
        raise VerdictError(
            "known-failures file is missing top-level keys: " + ", ".join(missing_top)
        )

    schema_version = data["schemaVersion"]
    if (
        isinstance(schema_version, bool)
        or not isinstance(schema_version, int)
        or schema_version != KNOWN_FAILURES_SCHEMA_VERSION
    ):
        raise VerdictError(
            f"unsupported schemaVersion (expected {KNOWN_FAILURES_SCHEMA_VERSION})"
        )

    minimum_total = data["minimumTotalTests"]
    if (
        isinstance(minimum_total, bool)
        or not isinstance(minimum_total, int)
        or minimum_total <= 0
    ):
        raise VerdictError("'minimumTotalTests' must be a positive integer")

    raw_entries = data["entries"]
    if not isinstance(raw_entries, list):
        raise VerdictError("'entries' must be a list")

    entries: dict[str, KnownFailure] = {}
    for index, raw_entry in enumerate(raw_entries):
        where = f"entries[{index}]"
        if not isinstance(raw_entry, dict):
            raise VerdictError(f"{where}: entry must be an object")
        unknown_keys = sorted(set(raw_entry) - ENTRY_KEYS)
        if unknown_keys:
            raise VerdictError(f"{where}: unknown keys: " + ", ".join(unknown_keys))
        missing_keys = sorted(ENTRY_KEYS - set(raw_entry))
        if missing_keys:
            raise VerdictError(f"{where}: missing keys: " + ", ".join(missing_keys))

        name = _non_empty_string(raw_entry, "name", where)
        if name in entries:
            raise VerdictError(f"{where}: duplicate test name '{name}'")

        environment = _non_empty_string(raw_entry, "environment", where)
        if environment not in ALLOWED_ENVIRONMENTS:
            raise VerdictError(f"{where}: unknown environment")

        kind = _non_empty_string(raw_entry, "kind", where)
        if kind not in ALLOWED_KINDS:
            raise VerdictError(
                f"{where}: unknown kind (allowed: {', '.join(sorted(ALLOWED_KINDS))})"
            )

        signature = _non_empty_string(raw_entry, "signature", where)
        signature_type = _non_empty_string(raw_entry, "signatureType", where)
        if signature_type not in ALLOWED_SIGNATURE_TYPES:
            raise VerdictError(
                f"{where}: unknown signatureType (allowed: {', '.join(sorted(ALLOWED_SIGNATURE_TYPES))})"
            )
        if signature_type == "regex":
            try:
                re.compile(signature)
            except re.error as exc:
                raise VerdictError(f"{where}: invalid regex signature") from exc

        reason = _non_empty_string(raw_entry, "reason", where)
        tracking_note = _non_empty_string(raw_entry, "trackingNote", where)
        date_added = _iso_date(
            _non_empty_string(raw_entry, "dateAdded", where), "dateAdded", where
        )
        expiry = _iso_date(
            _non_empty_string(raw_entry, "expiry", where), "expiry", where
        )
        if expiry < date_added:
            raise VerdictError(f"{where}: expiry is before dateAdded")

        entries[name] = KnownFailure(
            name=name,
            environment=environment,
            kind=kind,
            signature=signature,
            signature_type=signature_type,
            reason=reason,
            tracking_note=tracking_note,
            date_added=date_added,
            expiry=expiry,
        )

    return KnownFailures(minimum_total_tests=minimum_total, entries=entries)


def _local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _reject_xml_dtd_or_entities(data: bytes) -> None:
    parser = expat.ParserCreate()

    def reject(*_args):
        raise VerdictError("results file contains a DTD or entity declaration")

    parser.StartDoctypeDeclHandler = reject
    parser.EntityDeclHandler = reject
    parser.UnparsedEntityDeclHandler = reject
    try:
        parser.Parse(data, True)
    except VerdictError:
        raise
    except expat.ExpatError:
        pass


def _read_xml_root(path: Path) -> ET.Element:
    if not path.is_file():
        raise VerdictError(f"results file is missing: {path}")
    try:
        size = path.stat().st_size
    except OSError as exc:
        raise VerdictError(f"cannot read results file: {path}") from exc
    if size > MAX_RESULTS_FILE_BYTES:
        raise VerdictError(f"results file exceeds the size limit: {path}")
    try:
        data = path.read_bytes()
    except OSError as exc:
        raise VerdictError(f"cannot read results file: {path}") from exc
    if len(data) > MAX_RESULTS_FILE_BYTES:
        raise VerdictError(f"results file exceeds the size limit: {path}")
    _reject_xml_dtd_or_entities(data)
    try:
        return ET.fromstring(data)
    except ET.ParseError as exc:
        raise VerdictError(f"results file is not valid XML: {path}") from exc


def _trx_message(element: ET.Element) -> str:
    error_infos = [
        child for child in element.iter() if _local_name(child.tag) == "ErrorInfo"
    ]
    if len(error_infos) > 1:
        raise VerdictError("TRX failed result has multiple ErrorInfo elements")
    if not error_infos:
        return ""
    error_info = error_infos[0]
    messages = [
        child for child in error_info.iter() if _local_name(child.tag) == "Message"
    ]
    if len(messages) > 1:
        raise VerdictError("TRX failed result ErrorInfo has multiple Message elements")
    stacks = [
        child for child in error_info.iter() if _local_name(child.tag) == "StackTrace"
    ]
    message = (messages[0].text or "").strip() if messages else ""
    stack = (stacks[0].text or "").strip() if stacks else ""
    return message or stack


def _trx_outcome(raw_outcome: str, name: str) -> str:
    if raw_outcome == "Passed":
        return "passed"
    if raw_outcome in {"Failed", "Error", "Timeout"}:
        return "failed"
    if raw_outcome == "NotExecuted":
        return "skipped"
    raise VerdictError(f"TRX result has an invalid outcome for {name}")


def _trx_counter(counters: ET.Element, key: str, required: bool = False) -> int:
    raw = counters.attrib.get(key)
    if raw is None:
        if required:
            raise VerdictError(f"TRX summary is missing the {key} counter")
        return 0
    try:
        value = int(raw)
    except ValueError as exc:
        raise VerdictError(f"TRX summary has a non-integer {key} counter") from exc
    if value < 0:
        raise VerdictError(f"TRX summary has a negative {key} counter")
    return value


def _validate_trx_summary(
    root: ET.Element, results: list[TestOutcome], raw_counts: Counter
) -> None:
    summaries = [e for e in root.iter() if _local_name(e.tag) == "ResultSummary"]
    if len(summaries) != 1:
        raise VerdictError("TRX must contain exactly one ResultSummary")
    summary = summaries[0]
    outcome = summary.attrib.get("outcome", "").strip()
    if outcome not in {"Completed", "Failed"}:
        raise VerdictError(f"TRX ResultSummary outcome is not normal: {outcome or 'missing'}")

    for output in summary:
        if _local_name(output.tag) != "Output":
            continue
        for child in output.iter():
            if _local_name(child.tag) == "StdErr":
                stderr_text = "".join(child.itertext()).strip()
                if stderr_text:
                    raise VerdictError("TRX ResultSummary contains StdErr output")
        if any(_local_name(child.tag) == "ErrorInfo" for child in output.iter()):
            raise VerdictError("TRX ResultSummary shows a crash, abort, or error")
        all_text = " ".join(text for text in output.itertext() if text)
        if ABORT_CRASH_RE.search(all_text):
            raise VerdictError("TRX ResultSummary shows a crash, abort, or error")
        non_stdout = [output.text or ""]
        for child in output:
            if _local_name(child.tag) != "StdOut":
                non_stdout.extend(text for text in child.itertext() if text)
        if SUMMARY_ERROR_RE.search(" ".join(non_stdout)):
            raise VerdictError("TRX ResultSummary shows a crash, abort, or error")

    counters_elements = [
        child for child in summary if _local_name(child.tag) == "Counters"
    ]
    if len(counters_elements) != 1:
        raise VerdictError("TRX ResultSummary must contain exactly one Counters element")
    counters = counters_elements[0]

    total = _trx_counter(counters, "total", required=True)
    executed = _trx_counter(counters, "executed", required=True)
    passed = _trx_counter(counters, "passed", required=True)
    failed = _trx_counter(counters, "failed", required=True)

    if total != len(results):
        raise VerdictError("TRX total counter does not match the result rows")
    if passed != raw_counts["Passed"]:
        raise VerdictError("TRX passed counter does not match the result rows")
    if failed != raw_counts["Failed"]:
        raise VerdictError("TRX failed counter does not match the result rows")
    if _trx_counter(counters, "error") != raw_counts["Error"]:
        raise VerdictError("TRX error counter does not match the result rows")
    if _trx_counter(counters, "timeout") != raw_counts["Timeout"]:
        raise VerdictError("TRX timeout counter does not match the result rows")

    for key in NON_NORMAL_TRX_COUNTERS:
        if _trx_counter(counters, key) != 0:
            raise VerdictError(f"TRX summary reports a nonzero {key} counter")

    skipped = raw_counts["NotExecuted"]
    not_executed = _trx_counter(counters, "notExecuted")
    if not_executed not in {0, skipped}:
        raise VerdictError("TRX notExecuted counter does not match the result rows")

    expected_executed = (
        raw_counts["Passed"]
        + raw_counts["Failed"]
        + raw_counts["Error"]
        + raw_counts["Timeout"]
    )
    if executed != expected_executed:
        raise VerdictError("TRX executed counter does not match the result rows")
    if total != executed + skipped:
        raise VerdictError("TRX total counter does not match executed plus skipped rows")

    failed_total = raw_counts["Failed"] + raw_counts["Error"] + raw_counts["Timeout"]
    expected_outcome = "Failed" if failed_total > 0 else "Completed"
    if outcome != expected_outcome:
        raise VerdictError("TRX ResultSummary outcome is inconsistent with the result rows")


def _trx_section(root: ET.Element, name: str) -> ET.Element:
    sections = [child for child in root if _local_name(child.tag) == name]
    if len(sections) != 1:
        raise VerdictError(f"TRX must contain exactly one {name} element")
    return sections[0]


def _validate_trx_completeness(root: ET.Element) -> None:
    definitions = [
        child
        for child in _trx_section(root, "TestDefinitions")
        if _local_name(child.tag) == "UnitTest"
    ]
    if not definitions:
        raise VerdictError("TRX TestDefinitions contains no definitions")
    definition_ids: list[str] = []
    for unit in definitions:
        unit_id = unit.attrib.get("id", "").strip()
        if not unit_id:
            raise VerdictError("TRX TestDefinition is missing an id")
        definition_ids.append(unit_id)
    if len(set(definition_ids)) != len(definition_ids):
        raise VerdictError("TRX TestDefinitions has duplicate definition ids")

    entries = [
        child
        for child in _trx_section(root, "TestEntries")
        if _local_name(child.tag) == "TestEntry"
    ]
    if not entries:
        raise VerdictError("TRX TestEntries contains no entries")
    entry_exec_ids: list[str] = []
    for entry in entries:
        test_id = entry.attrib.get("testId", "").strip()
        execution_id = entry.attrib.get("executionId", "").strip()
        if not test_id or not execution_id:
            raise VerdictError("TRX TestEntry is missing testId or executionId")
        entry_exec_ids.append(execution_id)
    if len(set(entry_exec_ids)) != len(entry_exec_ids):
        raise VerdictError("TRX TestEntries has duplicate execution ids")

    result_elements = [
        child
        for child in _trx_section(root, "Results")
        if _local_name(child.tag) == "UnitTestResult"
    ]
    if not result_elements:
        raise VerdictError("TRX Results contains no results")
    result_test_ids: list[str] = []
    result_exec_ids: list[str] = []
    for result in result_elements:
        test_id = result.attrib.get("testId", "").strip()
        execution_id = result.attrib.get("executionId", "").strip()
        if not test_id or not execution_id:
            raise VerdictError("TRX UnitTestResult is missing testId or executionId")
        result_test_ids.append(test_id)
        result_exec_ids.append(execution_id)
    if len(set(result_exec_ids)) != len(result_exec_ids):
        raise VerdictError("TRX Results has duplicate execution ids")

    missing_results = sorted(set(definition_ids) - set(result_test_ids))
    if missing_results:
        raise VerdictError(f"TRX definition has no result: {missing_results[0]}")
    unknown_definitions = sorted(set(result_test_ids) - set(definition_ids))
    if unknown_definitions:
        raise VerdictError(
            f"TRX result has no matching definition: {unknown_definitions[0]}"
        )
    entries_without_results = sorted(set(entry_exec_ids) - set(result_exec_ids))
    if entries_without_results:
        raise VerdictError(
            f"TRX TestEntry has no matching result: {entries_without_results[0]}"
        )
    results_without_entries = sorted(set(result_exec_ids) - set(entry_exec_ids))
    if results_without_entries:
        raise VerdictError(
            f"TRX result has no matching TestEntry: {results_without_entries[0]}"
        )


XUNIT_FAIL_RUN_INFO_RE = re.compile(
    r"^\[xUnit\.net(?:\s+[^\]]*)?\]\s+(.*) \[FAIL\]$", re.DOTALL
)


def _validate_trx_run_infos(root: ET.Element, results: list[TestOutcome]) -> None:
    failed_names = {result.name for result in results if result.outcome == "failed"}
    for element in root.iter():
        if _local_name(element.tag) != "RunInfo":
            continue
        outcome = element.attrib.get("outcome", "").strip().lower()
        if outcome == "aborted":
            raise VerdictError("TRX contains an aborted run info")
        text = " ".join(
            (child.text or "")
            for child in element
            if _local_name(child.tag) == "Text"
        ).strip()
        if ABORT_CRASH_RE.search(text):
            raise VerdictError("TRX contains an aborted or crashed test host message")
        if outcome in {"error", "failed"}:
            label = "Error" if outcome == "error" else "Failed"
            match = XUNIT_FAIL_RUN_INFO_RE.match(text)
            if match is None:
                raise VerdictError(
                    f"TRX contains a {label} run info that is not an xUnit failure notification"
                )
            if match.group(1) not in failed_names:
                raise VerdictError(
                    f"TRX {label} run info does not match a recorded test failure"
                )


def _parse_trx(root: ET.Element) -> list[TestOutcome]:
    _validate_trx_completeness(root)
    results: list[TestOutcome] = []
    raw_counts: Counter = Counter()
    for element in root.iter():
        if _local_name(element.tag) != "UnitTestResult":
            continue
        name = element.attrib.get("testName", "").strip()
        if not name:
            raise VerdictError("TRX result is missing a testName")
        raw_outcome = element.attrib.get("outcome", "").strip()
        outcome = _trx_outcome(raw_outcome, name)
        raw_counts[raw_outcome] += 1
        message = _trx_message(element) if outcome == "failed" else ""
        if outcome == "failed" and not message:
            message = f"test outcome was {raw_outcome or 'missing'}"
        results.append(TestOutcome(name=name, outcome=outcome, message=message))
    _validate_trx_summary(root, results, raw_counts)
    _validate_trx_run_infos(root, results)
    return results


def _junit_name(element: ET.Element) -> str:
    name = element.attrib.get("name", "").strip()
    classname = element.attrib.get("classname", "").strip()
    if not name:
        raise VerdictError("JUnit testcase is missing a name")
    if classname and not name.startswith(classname + "."):
        return f"{classname}.{name}"
    return name


def _junit_case_kind(element: ET.Element) -> tuple[bool, bool, bool]:
    tags = [_local_name(child.tag) for child in element]
    failure_count = tags.count("failure")
    error_count = tags.count("error")
    has_failure = failure_count > 0
    has_error = error_count > 0
    has_skipped = "skipped" in tags
    if has_skipped and (has_failure or has_error):
        raise VerdictError("JUnit testcase has contradictory skipped and failure/error elements")
    if has_failure and has_error:
        raise VerdictError("JUnit testcase has contradictory failure and error elements")
    if failure_count + error_count > 1:
        raise VerdictError("JUnit testcase has multiple failure or error elements")
    return has_failure, has_error, has_skipped


def _junit_case_outcome(element: ET.Element) -> TestOutcome:
    name = _junit_name(element)
    has_failure, has_error, has_skipped = _junit_case_kind(element)
    if has_skipped:
        return TestOutcome(name=name, outcome="skipped")
    if has_failure or has_error:
        messages = []
        for child in element:
            if _local_name(child.tag) not in {"failure", "error"}:
                continue
            message = (child.attrib.get("message") or "").strip()
            text = (child.text or "").strip()
            if message or text:
                messages.append(message or text)
        return TestOutcome(
            name=name,
            outcome="failed",
            message="\n".join(messages) or "JUnit failure without message",
        )
    return TestOutcome(name=name, outcome="passed")


def _junit_suite_stats(element: ET.Element) -> tuple[int, int, int, int]:
    tests = failures = errors = skipped = 0
    for child in element:
        local = _local_name(child.tag)
        if local == "testcase":
            has_failure, has_error, has_skipped = _junit_case_kind(child)
            tests += 1
            failures += int(has_failure)
            errors += int(has_error)
            skipped += int(has_skipped)
        elif local == "testsuite":
            child_tests, child_failures, child_errors, child_skipped = _junit_suite_stats(child)
            tests += child_tests
            failures += child_failures
            errors += child_errors
            skipped += child_skipped
    return tests, failures, errors, skipped


def _junit_counter(element: ET.Element, key: str) -> int | None:
    raw = element.attrib.get(key)
    if raw is None:
        return None
    try:
        value = int(raw)
    except ValueError as exc:
        raise VerdictError(f"JUnit suite has a non-integer {key} counter") from exc
    if value < 0:
        raise VerdictError(f"JUnit suite has a negative {key} counter")
    return value


def _validate_junit_counters(root: ET.Element) -> None:
    for element in root.iter():
        if _local_name(element.tag) not in {"testsuites", "testsuite"}:
            continue
        attrs = {
            key: _junit_counter(element, key)
            for key in ("tests", "failures", "errors", "skipped")
        }
        if all(value is None for value in attrs.values()):
            continue
        tests, failures, errors, skipped = _junit_suite_stats(element)
        actual = {"tests": tests, "failures": failures, "errors": errors, "skipped": skipped}
        for key, expected in attrs.items():
            if expected is not None and expected != actual[key]:
                raise VerdictError(f"JUnit suite {key} counter does not match its testcases")


def _parse_junit(root: ET.Element) -> list[TestOutcome]:
    results = [
        _junit_case_outcome(element)
        for element in root.iter()
        if _local_name(element.tag) == "testcase"
    ]
    _validate_junit_counters(root)
    return results


def parse_results_file(path: Path, expected_kind: str | None = None) -> list[TestOutcome]:
    root = _read_xml_root(path)
    root_name = _local_name(root.tag)
    if root_name == "TestRun":
        kind = "trx"
        results = _parse_trx(root)
    elif root_name in {"testsuites", "testsuite"}:
        kind = "junit"
        results = _parse_junit(root)
    else:
        raise VerdictError(f"unrecognized results format in {path}")
    if expected_kind is not None and kind != expected_kind:
        raise VerdictError(f"results file is not {expected_kind.upper()} format: {path}")
    return results


def _normalize_test_name(name: str) -> str:
    def decode(match: re.Match[str]) -> str:
        code = int(match.group(1), 16)
        if code < 0x20 or 0x7F <= code <= 0x9F or code in {0x2028, 0x2029}:
            return chr(code)
        return match.group(0)

    decoded = re.sub(r"\\u([0-9a-fA-F]{4})", decode, name)
    parts: list[str] = []
    for char in decoded:
        code = ord(char)
        if code < 0x20 or 0x7F <= code <= 0x9F or code in {0x2028, 0x2029}:
            parts.append(f"\\u{code:04x}")
        else:
            parts.append(char)
    return "".join(parts)


def _failure_multiset(results: list[TestOutcome]) -> Counter[str]:
    return Counter(
        _normalize_test_name(result.name)
        for result in results
        if result.outcome == "failed"
    )


def _outcomes_by_normalized_name(
    results: list[TestOutcome],
) -> dict[str, list[str]]:
    outcomes: dict[str, list[str]] = defaultdict(list)
    for result in results:
        outcomes[_normalize_test_name(result.name)].append(result.outcome)
    return outcomes


def validate_junit_consistency(
    trx_results: list[TestOutcome],
    junit_results: list[TestOutcome],
    known: KnownFailures,
) -> None:
    if _failure_multiset(trx_results) != _failure_multiset(junit_results):
        raise VerdictError("JUnit and TRX failing tests differ")

    trx_outcomes = _outcomes_by_normalized_name(trx_results)
    junit_outcomes = _outcomes_by_normalized_name(junit_results)
    known_by_normalized: dict[str, KnownFailure] = {}
    for entry in known.entries.values():
        normalized = _normalize_test_name(entry.name)
        if normalized in known_by_normalized and known_by_normalized[normalized].name != entry.name:
            raise VerdictError("known-failure entries collide after name normalization")
        known_by_normalized[normalized] = entry
        listed_trx = trx_outcomes.get(normalized, [])
        listed_junit = junit_outcomes.get(normalized, [])
        if not listed_trx or not listed_junit:
            raise VerdictError(
                f"listed test is missing from TRX or JUnit results: {entry.name}"
            )
        if sorted(listed_trx) != sorted(listed_junit):
            raise VerdictError(
                f"listed test outcome differs between TRX and JUnit: {entry.name}"
            )

    for result in junit_results:
        if result.outcome != "failed":
            continue
        entry = known.entries.get(result.name) or known_by_normalized.get(
            _normalize_test_name(result.name)
        )
        if entry is None:
            # The multiset check above ensures TRX has the same unlisted
            # failure, which evaluate() reports as a new failure.
            continue
        if not entry.matches(result.message):
            raise VerdictError(f"JUnit failure signature does not match: {result.name}")


def _method_name(test_name: str) -> str:
    method = test_name.split("(", 1)[0]
    if METHOD_NAME_RE.fullmatch(method) is None:
        raise VerdictError("derived method name contains unsafe characters")
    return method


def run_rerun_command(template: str, test_name: str) -> TestOutcome:
    """Run one targeted rerun and return the result for the exact test name."""
    method = _method_name(test_name)
    with tempfile.TemporaryDirectory(prefix="regression-rerun-") as tmp:
        results_dir = Path(tmp)
        try:
            tokens = shlex.split(template)
        except ValueError as exc:
            raise VerdictError("rerun command could not be parsed") from exc
        if not tokens:
            raise VerdictError("rerun command is empty")
        replacements = {
            "method": method,
            "results_dir": str(results_dir),
        }
        expanded = [
            PLACEHOLDER_RE.sub(lambda match: replacements[match.group(1)], token)
            for token in tokens
        ]
        try:
            completed = subprocess.run(
                expanded,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                check=False,
                timeout=600,
            )
        except ValueError as exc:
            raise VerdictError("rerun command contains invalid arguments") from exc
        except subprocess.TimeoutExpired as exc:
            raise VerdictError("rerun command timed out") from exc
        except OSError as exc:
            raise VerdictError("could not start the rerun command") from exc

        returncode = completed.returncode
        if returncode not in {0, 1}:
            raise VerdictError(f"rerun command exited with code {returncode}")

        trx_files = sorted(results_dir.rglob("*.trx"))
        if len(trx_files) != 1:
            raise VerdictError("rerun did not produce exactly one TRX file")
        retried = parse_results_file(trx_files[0], expected_kind="trx")

        exact = [result for result in retried if result.name == test_name]
        if len(exact) > 1:
            raise VerdictError("rerun returned multiple rows for the listed test")

        failed = [result for result in retried if result.outcome == "failed"]
        if returncode == 0 and failed:
            raise VerdictError("rerun command exited 0 but recorded failures")
        if returncode == 1 and not failed:
            raise VerdictError("rerun command exited 1 but recorded no failures")

        if any(result.name != test_name for result in failed):
            raise VerdictError("rerun recorded another failing test")

        if not exact:
            raise VerdictError("rerun results did not include the listed test")
        if any(result.outcome == "failed" for result in exact):
            return TestOutcome(test_name, "failed", "rerun failed")
        if any(result.outcome == "skipped" for result in exact):
            return TestOutcome(test_name, "skipped")
        return TestOutcome(test_name, "passed")


def evaluate(
    results: list[TestOutcome],
    known: KnownFailures,
    today: _datetime.date,
    rerun: Callable[[KnownFailure], TestOutcome] | None = None,
    test_exit_code: int | None = None,
) -> Verdict:
    red_reasons: list[str] = []
    new_failures: list[str] = []
    signature_mismatches: list[str] = []
    known_observed: list[str] = []
    unexpected_passes: list[str] = []
    flake_notes: list[str] = []
    expired: list[tuple[str, str]] = []

    total_tests = len(results)
    if total_tests == 0:
        red_reasons.append("results file contains zero tests")
    elif total_tests < known.minimum_total_tests:
        red_reasons.append(
            f"total test count {total_tests} is below the minimum {known.minimum_total_tests}"
        )

    if test_exit_code is None:
        red_reasons.append("test exit code is missing")
    elif test_exit_code not in {0, 1}:
        red_reasons.append(
            f"test command exited with code {test_exit_code}; only 0 and 1 are normal"
        )

    by_name: dict[str, list[TestOutcome]] = defaultdict(list)
    for result in results:
        by_name[result.name].append(result)

    failed_any = any(result.outcome == "failed" for result in results)
    if test_exit_code == 0 and failed_any:
        red_reasons.append("test command exited with code 0 but failing tests were recorded")
    if test_exit_code is not None and test_exit_code != 0 and not failed_any:
        red_reasons.append(
            f"test command exited with code {test_exit_code} but no failing test was recorded"
        )

    for entry in known.entries.values():
        if today > entry.expiry:
            expired.append((entry.name, entry.expiry.isoformat()))

    for name, occurrences in by_name.items():
        entry = known.entries.get(name)
        failed = [item for item in occurrences if item.outcome == "failed"]
        skipped = [item for item in occurrences if item.outcome == "skipped"]
        passed = [item for item in occurrences if item.outcome == "passed"]

        if entry is None:
            for _ in failed:
                new_failures.append(name)
            continue

        ambiguous = len(occurrences) > 1
        if ambiguous:
            red_reasons.append(
                f"listed test name matches multiple result rows: {name}"
            )
        if skipped:
            red_reasons.append(f"listed test was skipped: {name}")

        matched = 0
        mismatched = 0
        for occurrence in failed:
            if entry.matches(occurrence.message):
                matched += 1
            else:
                mismatched += 1
                signature_mismatches.append(name)

        if entry.kind == "flake":
            if failed:
                if not ambiguous and mismatched == 0 and not skipped:
                    if rerun is None:
                        red_reasons.append(
                            f"flake {name} failed and no rerun command was provided"
                        )
                    else:
                        try:
                            retry = rerun(entry)
                        except VerdictError as exc:
                            red_reasons.append(f"flake {name} rerun failed: {exc}")
                        else:
                            if retry.outcome == "passed":
                                flake_notes.append(
                                    f"{name}: failed first run, passed on rerun"
                                )
                            elif retry.outcome == "failed":
                                red_reasons.append(f"flake {name} failed twice")
                            elif retry.outcome == "skipped":
                                red_reasons.append(f"flake {name} was skipped on rerun")
                            else:
                                red_reasons.append(f"flake {name} had an invalid rerun outcome")
            elif not skipped and passed and not ambiguous:
                flake_notes.append(f"{name}: listed flake passed without rerun")
        else:
            if matched > 0:
                known_observed.append(name)
            if passed and not failed and not skipped and not ambiguous:
                unexpected_passes.append(name)

    for name in known.entries:
        if name not in by_name:
            red_reasons.append(f"listed test is missing from results: {name}")

    red = bool(new_failures or signature_mismatches or red_reasons)
    return Verdict(
        red=red,
        total_tests=total_tests,
        minimum_total_tests=known.minimum_total_tests,
        known_failures=sorted(known_observed),
        new_failures=sorted(new_failures),
        signature_mismatches=sorted(signature_mismatches),
        unexpected_passes=sorted(unexpected_passes),
        flake_notes=flake_notes,
        expired=sorted(expired),
        red_reasons=red_reasons,
    )


def _escape_controls(value: str) -> str:
    escaped: list[str] = []
    for char in value:
        code = ord(char)
        if char == "\n":
            escaped.append("\\n")
        elif char == "\r":
            escaped.append("\\r")
        elif char == "\t":
            escaped.append("\\t")
        elif code < 0x20 or 0x7F <= code <= 0x9F or code in {0x2028, 0x2029}:
            escaped.append(f"\\x{code:02x}")
        else:
            escaped.append(char)
    return "".join(escaped)


def _emit(out, line: str) -> None:
    print(_escape_controls(line), file=out)


def print_summary(verdict: Verdict, out=None) -> None:
    out = out or sys.stdout
    _emit(out, f"Verdict: {'RED' if verdict.red else 'GREEN'}")
    _emit(
        out,
        f"Total tests: {verdict.total_tests} (minimum {verdict.minimum_total_tests})",
    )
    if verdict.red_reasons:
        _emit(out, "Reasons:")
        for reason in verdict.red_reasons:
            _emit(out, f"  - {reason}")
    if verdict.new_failures:
        _emit(out, "New failures:")
        for name in verdict.new_failures:
            _emit(out, f"  - {name}")
    if verdict.signature_mismatches:
        _emit(out, "Signature mismatches:")
        for name in verdict.signature_mismatches:
            _emit(out, f"  - {name}")
    if verdict.known_failures:
        _emit(out, f"Known failures ({len(verdict.known_failures)}):")
        for name in verdict.known_failures:
            _emit(out, f"  - {name}")
    if verdict.unexpected_passes:
        _emit(out, "Unexpected passes (ready to retire):")
        for name in verdict.unexpected_passes:
            _emit(out, f"  - {name}")
    if verdict.flake_notes:
        _emit(out, "Flake notes:")
        for note in verdict.flake_notes:
            _emit(out, f"  - {note}")
    if verdict.expired:
        _emit(out, "Expired known failures (report only):")
        for name, expiry in verdict.expired:
            _emit(out, f"  - {name} (expired {expiry})")


def _parse_exit_code(value: str | None) -> int:
    if value is None or value.strip() == "":
        raise VerdictError("test exit code is required")
    try:
        return int(value.strip())
    except ValueError as exc:
        raise VerdictError("test exit code must be an integer") from exc


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results", required=True, type=Path)
    parser.add_argument("--junit-results", type=Path, default=None)
    parser.add_argument("--known-failures", required=True, type=Path)
    parser.add_argument("--rerun-command", default=None)
    parser.add_argument("--test-exit-code", default=None)
    parser.add_argument(
        "--today",
        default=None,
        help="Override the date used for expiry checks (YYYY-MM-DD).",
    )
    args = parser.parse_args(argv)

    try:
        today = (
            _datetime.date.fromisoformat(args.today)
            if args.today
            else _datetime.date.today()
        )
        known = load_known_failures(args.known_failures)
        results = parse_results_file(
            args.results,
            expected_kind="trx" if args.junit_results is not None else None,
        )
        if args.junit_results is not None:
            junit_results = parse_results_file(args.junit_results, expected_kind="junit")
            if not junit_results:
                raise VerdictError("JUnit results file contains zero tests")
            if len(junit_results) != len(results):
                raise VerdictError("JUnit and TRX test counts differ")
            validate_junit_consistency(results, junit_results, known)
        test_exit_code = _parse_exit_code(args.test_exit_code)
        rerun = None
        if args.rerun_command:
            rerun = lambda entry: run_rerun_command(args.rerun_command, entry.name)
        verdict = evaluate(
            results,
            known,
            today,
            rerun=rerun,
            test_exit_code=test_exit_code,
        )
    except (VerdictError, ValueError) as exc:
        _emit(sys.stdout, "Verdict: RED")
        _emit(sys.stdout, "Reasons:")
        _emit(sys.stdout, f"  - {exc}")
        return 1

    print_summary(verdict)
    return 1 if verdict.red else 0


if __name__ == "__main__":
    sys.exit(main())
