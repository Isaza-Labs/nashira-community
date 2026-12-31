import contextlib
import datetime
import importlib.util
import io
import json
import shlex
import sys
import tempfile
import unittest
from collections import Counter
from pathlib import Path
from unittest import mock
from xml.sax.saxutils import escape

SCRIPT = Path(__file__).resolve().parents[1] / "regression-verdict.py"
SPEC = importlib.util.spec_from_file_location("regression_verdict", SCRIPT)
rv = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = rv
SPEC.loader.exec_module(rv)

TODAY = datetime.date(2026, 12, 30)
OUTCOME_MAP = {"passed": "Passed", "failed": "Failed", "skipped": "NotExecuted"}


def xml_attr(value):
    return escape(str(value), {'"': "&quot;", "'": "&apos;"})


def make_entry(name, **overrides):
    entry = {
        "name": name,
        "environment": "offline",
        "kind": "env",
        "signature": "boom",
        "signatureType": "substring",
        "reason": "environment gap",
        "trackingNote": "remove when fixed",
        "dateAdded": "2026-12-30",
        "expiry": "2027-06-30",
    }
    entry.update(overrides)
    return entry


def make_known_failures(entries, minimum_total=1):
    return {
        "schemaVersion": 1,
        "minimumTotalTests": minimum_total,
        "entries": entries,
    }


def trx_xml(
    results,
    *,
    summary_outcome=None,
    counters=None,
    extra_counters=None,
    run_infos=(),
    include_summary=True,
    summary_output=None,
    include_definitions=True,
    include_entries=True,
    extra_definition_ids=(),
    extra_entries=(),
    omit_entry_indexes=(),
):
    parts = [
        '<?xml version="1.0" encoding="utf-8"?>',
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">',
        "<Results>",
    ]
    raw_counts = Counter()
    result_ids = []
    for index, (name, outcome, message) in enumerate(results):
        test_id = f"test-{index}"
        execution_id = f"exec-{index}"
        result_ids.append((test_id, execution_id))
        raw_outcome = OUTCOME_MAP.get(outcome, outcome)
        raw_counts[raw_outcome] += 1
        test_name_attr = "" if name is None else f' testName="{xml_attr(name)}"'
        parts.append(
            f'<UnitTestResult testId="{xml_attr(test_id)}" '
            f'executionId="{xml_attr(execution_id)}"{test_name_attr} '
            f'outcome="{xml_attr(raw_outcome)}">'
        )
        if message:
            parts.append(
                "<Output><ErrorInfo>"
                f"<Message>{escape(message)}</Message>"
                "</ErrorInfo></Output>"
            )
        parts.append("</UnitTestResult>")
    parts.append("</Results>")

    if include_definitions:
        parts.append("<TestDefinitions>")
        for test_id, _ in result_ids:
            parts.append(f'<UnitTest id="{xml_attr(test_id)}" />')
        for definition_id in extra_definition_ids:
            parts.append(f'<UnitTest id="{xml_attr(definition_id)}" />')
        parts.append("</TestDefinitions>")

    if include_entries:
        parts.append("<TestEntries>")
        for index, (test_id, execution_id) in enumerate(result_ids):
            if index in omit_entry_indexes:
                continue
            parts.append(
                f'<TestEntry testId="{xml_attr(test_id)}" '
                f'executionId="{xml_attr(execution_id)}" />'
            )
        extra_test_id = result_ids[0][0] if result_ids else "extra-definition"
        for execution_id in extra_entries:
            parts.append(
                f'<TestEntry testId="{xml_attr(extra_test_id)}" '
                f'executionId="{xml_attr(execution_id)}" />'
            )
        parts.append("</TestEntries>")

    if run_infos:
        parts.append("<RunInfos>")
        for outcome, text in run_infos:
            parts.append(
                f'<RunInfo outcome="{xml_attr(outcome)}">'
                f"<Text>{escape(text)}</Text>"
                "</RunInfo>"
            )
        parts.append("</RunInfos>")

    if include_summary:
        passed = raw_counts["Passed"]
        failed = raw_counts["Failed"]
        error = raw_counts["Error"]
        timeout = raw_counts["Timeout"]
        skipped = raw_counts["NotExecuted"]
        executed = passed + failed + error + timeout
        if summary_outcome is None:
            summary_outcome = "Failed" if failed + error + timeout > 0 else "Completed"
        counter_values = {
            "total": len(results),
            "executed": executed,
            "passed": passed,
            "failed": failed,
            "error": error,
            "timeout": timeout,
            "aborted": 0,
            "inconclusive": 0,
            "passedButRunAborted": 0,
            "notRunnable": 0,
            "notExecuted": 0,
            "disconnected": 0,
            "warning": 0,
            "completed": 0,
            "inProgress": 0,
            "pending": 0,
        }
        if counters:
            counter_values.update(counters)
        counter_attrs = "".join(
            f' {key}="{xml_attr(value)}"'
            for key, value in counter_values.items()
            if value is not None
        )
        extra_attrs = ""
        if extra_counters is not None:
            extra_attrs = "".join(
                f' {key}="{xml_attr(value)}"'
                for key, value in extra_counters.items()
            )
        output_xml = (
            f"<Output>{summary_output}</Output>"
            if summary_output is not None
            else ""
        )
        parts.append(
            f'<ResultSummary outcome="{xml_attr(summary_outcome)}">'
            f"<Counters{counter_attrs} />"
            + (f"<Counters{extra_attrs} />" if extra_counters is not None else "")
            + output_xml
            + "</ResultSummary>"
        )
    parts.append("</TestRun>")
    return "".join(parts)


def junit_xml(results, *, suite_attrs=None, root_attrs=None, extra_cases=()):
    parts = ['<?xml version="1.0" encoding="utf-8"?>', "<testsuites"]
    if root_attrs:
        parts.append(
            "".join(
                f' {key}="{xml_attr(value)}"' for key, value in root_attrs.items()
            )
        )
    parts.append(">")
    counts = Counter()
    cases = []
    for name, outcome, message in results:
        classname, _, method = name.rpartition(".")
        if not classname:
            classname, method = "", name
        cases.append(
            f'<testcase classname="{xml_attr(classname)}" name="{xml_attr(method)}">'
        )
        if outcome == "failed":
            counts["failures"] += 1
            cases.append(
                f'<failure message="{xml_attr(message)}">stack</failure>'
            )
        elif outcome == "error":
            counts["errors"] += 1
            cases.append(f'<error message="{xml_attr(message)}">stack</error>')
        elif outcome == "skipped":
            counts["skipped"] += 1
            cases.append("<skipped />")
        cases.append("</testcase>")
    attrs = {
        "name": "suite",
        "tests": len(results) + len(extra_cases),
        "failures": counts["failures"],
        "errors": counts["errors"],
        "skipped": counts["skipped"],
    }
    if suite_attrs:
        attrs.update(suite_attrs)
    suite_attr_text = "".join(
        f' {key}="{xml_attr(value)}"'
        for key, value in attrs.items()
        if value is not None
    )
    parts.append(f"<testsuite{suite_attr_text}>")
    parts.extend(cases)
    parts.extend(extra_cases)
    parts.append("</testsuite></testsuites>")
    return "".join(parts)


class VerdictTestCase(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def write_known(self, entries, minimum_total=1):
        path = self.root / "known-failures.json"
        path.write_text(
            json.dumps(make_known_failures(entries, minimum_total)), encoding="utf-8"
        )
        return path

    def write_trx(self, results, name="results.trx", **kwargs):
        path = self.root / name
        path.write_text(trx_xml(results, **kwargs), encoding="utf-8")
        return path

    def write_junit(self, results, name="results.xml", **kwargs):
        path = self.root / name
        path.write_text(junit_xml(results, **kwargs), encoding="utf-8")
        return path

    def evaluate(self, results, entries, minimum_total=1, test_exit_code=None, **kwargs):
        known_path = self.write_known(entries, minimum_total)
        known = rv.load_known_failures(known_path)
        if test_exit_code is None:
            test_exit_code = 1 if any(r.outcome == "failed" for r in results) else 0
        return rv.evaluate(
            results,
            known,
            TODAY,
            test_exit_code=test_exit_code,
            **kwargs,
        )

    def run_cli(self, args):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            code = rv.main(args)
        return code, output.getvalue()

    def test_unlisted_failure_is_red_and_named(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.NewFailure", "failed", "boom")], []
        )
        self.assertTrue(verdict.red)
        self.assertEqual(["Ns.Class.NewFailure"], verdict.new_failures)

    def test_listed_failure_with_matching_signature_is_green(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "prefix boom suffix")],
            [make_entry("Ns.Class.Known")],
        )
        self.assertFalse(verdict.red)
        self.assertEqual(["Ns.Class.Known"], verdict.known_failures)
        self.assertEqual([], verdict.new_failures)

    def test_listed_failure_with_different_signature_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "something else")],
            [make_entry("Ns.Class.Known")],
        )
        self.assertTrue(verdict.red)
        self.assertEqual(["Ns.Class.Known"], verdict.signature_mismatches)

    def test_regex_signature_matches_middle_of_message(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "prefix error code 42 suffix")],
            [
                make_entry(
                    "Ns.Class.Known",
                    signature=r"error code \d+",
                    signatureType="regex",
                )
            ],
        )
        self.assertFalse(verdict.red)
        self.assertEqual(["Ns.Class.Known"], verdict.known_failures)

    def test_regex_signature_non_match_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "prefix error code x suffix")],
            [
                make_entry(
                    "Ns.Class.Known",
                    signature=r"error code \d+",
                    signatureType="regex",
                )
            ],
        )
        self.assertTrue(verdict.red)
        self.assertEqual(["Ns.Class.Known"], verdict.signature_mismatches)

    def test_listed_env_pass_is_unexpected_pass_not_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "passed", "")],
            [make_entry("Ns.Class.Known", kind="env")],
        )
        self.assertFalse(verdict.red)
        self.assertEqual(["Ns.Class.Known"], verdict.unexpected_passes)

    def test_listed_missing_fixture_pass_is_unexpected_pass_not_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "passed", "")],
            [make_entry("Ns.Class.Known", kind="missing-fixture")],
        )
        self.assertFalse(verdict.red)
        self.assertEqual(["Ns.Class.Known"], verdict.unexpected_passes)

    def test_listed_test_skipped_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "skipped", "")],
            [make_entry("Ns.Class.Known")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("skipped" in reason for reason in verdict.red_reasons))

    def test_listed_test_missing_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Other", "passed", "")],
            [make_entry("Ns.Class.Known")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("missing" in reason for reason in verdict.red_reasons))

    def test_flake_pass_on_rerun_is_green_with_note(self):
        calls = []

        def rerun(entry):
            calls.append(entry.name)
            return rv.TestOutcome(entry.name, "passed")

        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "failed", "boom")],
            [make_entry("Ns.Class.Flake", kind="flake")],
            rerun=rerun,
        )
        self.assertFalse(verdict.red)
        self.assertEqual(["Ns.Class.Flake"], calls)
        self.assertEqual(
            ["Ns.Class.Flake: failed first run, passed on rerun"], verdict.flake_notes
        )

    def test_flake_fails_twice_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "failed", "boom")],
            [make_entry("Ns.Class.Flake", kind="flake")],
            rerun=lambda entry: rv.TestOutcome(entry.name, "failed", "boom"),
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("failed twice" in reason for reason in verdict.red_reasons))

    def test_flake_without_rerun_command_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "failed", "boom")],
            [make_entry("Ns.Class.Flake", kind="flake")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("no rerun command" in reason for reason in verdict.red_reasons))

    def test_flake_pass_first_run_is_green_with_note(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "passed", "")],
            [make_entry("Ns.Class.Flake", kind="flake")],
        )
        self.assertFalse(verdict.red)
        self.assertEqual(
            ["Ns.Class.Flake: listed flake passed without rerun"], verdict.flake_notes
        )

    def test_flake_with_different_signature_does_not_rerun(self):
        calls = []

        def rerun(entry):
            calls.append(entry.name)
            return rv.TestOutcome(entry.name, "passed")

        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "failed", "other message")],
            [make_entry("Ns.Class.Flake", kind="flake")],
            rerun=rerun,
        )
        self.assertTrue(verdict.red)
        self.assertEqual([], calls)
        self.assertEqual(["Ns.Class.Flake"], verdict.signature_mismatches)

    def test_flake_rerun_skipped_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "failed", "boom")],
            [make_entry("Ns.Class.Flake", kind="flake")],
            rerun=lambda entry: rv.TestOutcome(entry.name, "skipped"),
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("skipped on rerun" in reason for reason in verdict.red_reasons))

    def test_flake_rerun_exception_is_red(self):
        def rerun(entry):
            raise rv.VerdictError("rerun broke")

        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Flake", "failed", "boom")],
            [make_entry("Ns.Class.Flake", kind="flake")],
            rerun=rerun,
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("rerun failed" in reason for reason in verdict.red_reasons))

    def test_expired_entry_reported_not_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "boom")],
            [
                make_entry(
                    "Ns.Class.Known", dateAdded="2025-12-30", expiry="2026-01-01"
                )
            ],
        )
        self.assertFalse(verdict.red)
        self.assertEqual([("Ns.Class.Known", "2026-01-01")], verdict.expired)

    def test_zero_results_is_red(self):
        verdict = self.evaluate([], [], test_exit_code=0)
        self.assertTrue(verdict.red)
        self.assertTrue(any("zero tests" in reason for reason in verdict.red_reasons))

    def test_below_minimum_total_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.A", "passed", "")],
            [],
            minimum_total=2,
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("below the minimum" in reason for reason in verdict.red_reasons))

    def test_nonzero_exit_without_failures_is_red(self):
        for exit_code in (1, 2, 137):
            with self.subTest(exit_code=exit_code):
                verdict = self.evaluate(
                    [rv.TestOutcome("Ns.Class.A", "passed", "")],
                    [],
                    test_exit_code=exit_code,
                )
                self.assertTrue(verdict.red)
                self.assertTrue(
                    any("no failing test" in reason for reason in verdict.red_reasons)
                )

    def test_exit_137_with_known_failure_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "boom")],
            [make_entry("Ns.Class.Known")],
            test_exit_code=137,
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("137" in reason for reason in verdict.red_reasons))

    def test_exit_0_with_recorded_failure_is_red(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "boom")],
            [make_entry("Ns.Class.Known")],
            test_exit_code=0,
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("exited with code 0" in reason for reason in verdict.red_reasons))

    def test_exit_1_with_known_failures_is_green(self):
        verdict = self.evaluate(
            [rv.TestOutcome("Ns.Class.Known", "failed", "boom")],
            [make_entry("Ns.Class.Known")],
            test_exit_code=1,
        )
        self.assertFalse(verdict.red)

    def test_missing_exit_code_is_red(self):
        known_path = self.write_known([])
        known = rv.load_known_failures(known_path)
        verdict = rv.evaluate(
            [rv.TestOutcome("Ns.Class.A", "passed", "")],
            known,
            TODAY,
            test_exit_code=None,
        )
        self.assertTrue(verdict.red)
        self.assertTrue(any("exit code is missing" in reason for reason in verdict.red_reasons))

    def test_cli_empty_exit_code_is_red(self):
        results = self.write_trx([("Ns.Class.A", "passed", "")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("test exit code is required", output)

    def test_cli_missing_exit_code_is_red(self):
        results = self.write_trx([("Ns.Class.A", "passed", "")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("test exit code is required", output)

    def test_cli_non_integer_exit_code_is_red(self):
        results = self.write_trx([("Ns.Class.A", "passed", "")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "abc",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("must be an integer", output)

    def test_cli_exit_137_is_red(self):
        results = self.write_trx([("Ns.Class.A", "passed", "")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "137",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("only 0 and 1 are normal", output)
        self.assertIn("137", output)

    def test_missing_results_file_is_red(self):
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(self.root / "missing.trx"),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("missing", output)

    def test_unparsable_results_xml_is_red(self):
        results = self.root / "results.trx"
        results.write_text("<not xml", encoding="utf-8")
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)

    def test_unrecognized_results_format_is_red(self):
        results = self.root / "results.xml"
        results.write_text("<other />", encoding="utf-8")
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("unrecognized results format", output)

    def test_xml_dtd_and_entity_rejected(self):
        valid = trx_xml([("Ns.Class.A", "passed", "")])
        for declaration in (
            '<!DOCTYPE TestRun [<!ENTITY xxe "boom">]>',
            '<!DOCTYPE TestRun SYSTEM "http://example.invalid/results.dtd">',
        ):
            with self.subTest(declaration=declaration):
                results = self.root / "results.trx"
                payload = valid.replace("<TestRun ", declaration + "<TestRun ", 1)
                results.write_text(payload, encoding="utf-8")
                with self.assertRaisesRegex(
                    rv.VerdictError, "DTD or entity declaration"
                ):
                    rv.parse_results_file(results)

    def test_xml_dtd_in_utf16_rejected(self):
        valid = trx_xml([("Ns.Class.A", "passed", "")]).replace(
            'encoding="utf-8"', 'encoding="utf-16"'
        )
        payload = valid.replace("<TestRun ", "<!DOCTYPE TestRun><TestRun ", 1)
        results = self.root / "results.trx"
        results.write_bytes(payload.encode("utf-16"))
        with self.assertRaisesRegex(rv.VerdictError, "DTD or entity declaration"):
            rv.parse_results_file(results)

    def test_xml_literal_doctype_text_is_allowed(self):
        valid = trx_xml([("Ns.Class.A", "passed", "")])
        payload = valid.replace(
            "</UnitTestResult>",
            "<Output><StdOut><![CDATA[<!DOCTYPE html>]]></StdOut></Output>"
            "</UnitTestResult>",
            1,
        )
        results = self.root / "results.trx"
        results.write_text(payload, encoding="utf-8")
        parsed = rv.parse_results_file(results)
        self.assertEqual(1, len(parsed))
        self.assertEqual("passed", parsed[0].outcome)

        message_results = self.write_trx(
            [("Ns.Class.A", "failed", "<!DOCTYPE html> failure")]
        )
        parsed = rv.parse_results_file(message_results)
        self.assertEqual("failed", parsed[0].outcome)
        self.assertIn("<!DOCTYPE html>", parsed[0].message)

    def test_results_file_size_limit_rejected(self):
        results = self.root / "results.trx"
        results.write_text(trx_xml([("Ns.Class.A", "passed", "")]), encoding="utf-8")
        with mock.patch.object(rv, "MAX_RESULTS_FILE_BYTES", 10):
            with self.assertRaises(rv.VerdictError):
                rv.parse_results_file(results)

    def test_malformed_known_failures_json_is_red(self):
        results = self.write_trx([("Ns.Class.A", "passed", "")])
        known_path = self.root / "known-failures.json"
        known_path.write_text("{not json", encoding="utf-8")
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("not valid JSON", output)

    def test_duplicate_json_keys_top_level_rejected(self):
        path = self.root / "known-failures.json"
        path.write_text(
            '{"schemaVersion": 1, "minimumTotalTests": 1, "minimumTotalTests": 2, "entries": []}',
            encoding="utf-8",
        )
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(path)

    def test_duplicate_json_keys_entry_rejected(self):
        path = self.root / "known-failures.json"
        entry = make_entry("Ns.Class.Known")
        text = json.dumps(make_known_failures([entry]))
        text = text.replace('"reason": "environment gap"', '"reason": "a", "reason": "b"')
        path.write_text(text, encoding="utf-8")
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(path)

    def test_unknown_kind_rejected(self):
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(
                self.write_known([make_entry("Ns.Class.Known", kind="mystery")])
            )

    def test_duplicate_names_rejected(self):
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(
                self.write_known(
                    [make_entry("Ns.Class.Known"), make_entry("Ns.Class.Known")]
                )
            )

    def test_missing_field_rejected(self):
        entry = make_entry("Ns.Class.Known")
        del entry["reason"]
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(self.write_known([entry]))

    def test_unknown_field_rejected(self):
        entry = make_entry("Ns.Class.Known")
        entry["extra"] = "value"
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(self.write_known([entry]))

    def test_invalid_regex_rejected(self):
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(
                self.write_known(
                    [
                        make_entry(
                            "Ns.Class.Known",
                            signature="(",
                            signatureType="regex",
                        )
                    ]
                )
            )

    def test_unknown_environment_rejected(self):
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(
                self.write_known([make_entry("Ns.Class.Known", environment="postgres")])
            )

    def test_expiry_before_date_added_rejected(self):
        with self.assertRaises(rv.VerdictError):
            rv.load_known_failures(
                self.write_known(
                    [
                        make_entry(
                            "Ns.Class.Known",
                            dateAdded="2026-12-30",
                            expiry="2026-12-29",
                        )
                    ]
                )
            )

    def test_cli_green_and_red_exit_codes(self):
        known_path = self.write_known([make_entry("Ns.Class.Known")])
        results = self.write_trx([("Ns.Class.Known", "failed", "boom")])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)

        results = self.write_trx([("Ns.Class.New", "failed", "boom")])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("Ns.Class.New", output)

    def test_cli_does_not_print_failure_messages(self):
        sentinel = "SECRET_SENTINEL_abc123"
        known_path = self.write_known([])
        results = self.write_trx([("Ns.Class.New", "failed", sentinel)])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Ns.Class.New", output)
        self.assertNotIn(sentinel, output)

    def test_summary_escapes_control_characters_and_prefixes_names(self):
        name = 'Ns.Class.Method(arg: "x")\n::error::injected\r\x1b[31m'
        verdict = self.evaluate(
            [rv.TestOutcome(name, "failed", "boom")],
            [],
        )
        self.assertTrue(verdict.red)
        output = io.StringIO()
        rv.print_summary(verdict, out=output)
        text = output.getvalue()
        lines = text.splitlines()
        self.assertFalse(any(line.startswith("::") for line in lines))
        self.assertIn('  - Ns.Class.Method(arg: "x")\\n::error::injected\\r\\x1b[31m', text)

    def test_junit_results_are_parsed(self):
        results = self.write_junit(
            [
                ('Ns.Class.Known(arg: "read")', "failed", "boom"),
                ("Ns.Class.Skipped", "skipped", ""),
                ("Ns.Class.Passed", "passed", ""),
            ]
        )
        parsed = rv.parse_results_file(results)
        self.assertEqual(3, len(parsed))
        by_name = {item.name: item for item in parsed}
        self.assertEqual("failed", by_name['Ns.Class.Known(arg: "read")'].outcome)
        self.assertEqual("boom", by_name['Ns.Class.Known(arg: "read")'].message)
        self.assertEqual("skipped", by_name["Ns.Class.Skipped"].outcome)
        self.assertEqual("passed", by_name["Ns.Class.Passed"].outcome)

    def test_junit_error_is_parsed_as_failure(self):
        results = self.write_junit([("Ns.Class.Error", "error", "junit error")])
        parsed = rv.parse_results_file(results)
        self.assertEqual(1, len(parsed))
        self.assertEqual("failed", parsed[0].outcome)
        self.assertEqual("junit error", parsed[0].message)

    def test_junit_contradictory_skipped_and_failure_rejected(self):
        results = self.root / "results.xml"
        results.write_text(
            '<testsuites><testsuite name="s" tests="1" failures="1" errors="0" skipped="1">'
            '<testcase classname="Ns.Class" name="Bad">'
            '<failure message="boom" /><skipped />'
            "</testcase></testsuite></testsuites>",
            encoding="utf-8",
        )
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_junit_contradictory_failure_and_error_rejected(self):
        results = self.root / "results.xml"
        results.write_text(
            '<testsuites><testsuite name="s" tests="1" failures="1" errors="1" skipped="0">'
            '<testcase classname="Ns.Class" name="Bad">'
            '<failure message="boom" /><error message="other" />'
            "</testcase></testsuite></testsuites>",
            encoding="utf-8",
        )
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_junit_counter_mismatch_rejected(self):
        results = self.write_junit(
            [("Ns.Class.A", "passed", "")],
            suite_attrs={"tests": 2},
        )
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_junit_multiple_failure_or_error_elements_rejected(self):
        cases = (
            (
                '<failure message="first" /><failure message="second" />',
                'failures="1" errors="0"',
            ),
            (
                '<error message="first" /><error message="second" />',
                'failures="0" errors="1"',
            ),
        )
        for elements, counters in cases:
            with self.subTest(elements=elements):
                results = self.root / "results.xml"
                results.write_text(
                    f'<testsuites><testsuite name="s" tests="1" {counters} skipped="0">'
                    '<testcase classname="Ns.Class" name="Multi">'
                    f"{elements}"
                    "</testcase></testsuite></testsuites>",
                    encoding="utf-8",
                )
                with self.assertRaisesRegex(
                    rv.VerdictError, "multiple failure or error elements"
                ):
                    rv.parse_results_file(results)

    def test_trx_quoted_theory_name_round_trips(self):
        name = 'Ns.Class.Method(arg: "read", path: "a&b<c>")'
        results = self.write_trx([(name, "passed", "")])
        parsed = rv.parse_results_file(results)
        self.assertEqual(1, len(parsed))
        self.assertEqual(name, parsed[0].name)

    def test_trx_skips_are_parsed(self):
        results = self.write_trx(
            [
                ("Ns.Class.Passed", "passed", ""),
                ("Ns.Class.Skipped", "skipped", ""),
            ]
        )
        parsed = rv.parse_results_file(results)
        self.assertEqual(["passed", "skipped"], [item.outcome for item in parsed])

    def test_trx_unknown_outcome_rejected(self):
        results = self.write_trx([("Ns.Class.Bad", "Aborted", "")])
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_trx_missing_test_name_rejected(self):
        results = self.write_trx([(None, "passed", "")])
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_trx_missing_summary_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            include_summary=False,
        )
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_trx_duplicate_counters_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            extra_counters={"total": 1},
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "exactly one Counters element"
        ):
            rv.parse_results_file(results)

    def test_trx_not_executed_counter_equal_skips_allowed(self):
        results = self.write_trx(
            [("Ns.Class.Skipped", "skipped", "")],
            counters={"notExecuted": 1},
        )
        parsed = rv.parse_results_file(results)
        self.assertEqual(1, len(parsed))
        self.assertEqual("skipped", parsed[0].outcome)

    def test_trx_summary_aborted_rejected(self):
        for outcome in ("Aborted", "Error"):
            with self.subTest(outcome=outcome):
                results = self.write_trx(
                    [("Ns.Class.A", "passed", "")],
                    summary_outcome=outcome,
                )
                with self.assertRaisesRegex(
                    rv.VerdictError, "ResultSummary outcome is not normal"
                ):
                    rv.parse_results_file(results)

    def test_trx_summary_output_crash_or_abort_rejected(self):
        for summary_output in (
            "<ErrorInfo><Message>Test host process crashed.</Message></ErrorInfo>",
            "<StdOut>Test run was aborted.</StdOut>",
        ):
            with self.subTest(summary_output=summary_output):
                results = self.write_trx(
                    [("Ns.Class.A", "passed", "")],
                    summary_output=summary_output,
                )
                with self.assertRaisesRegex(
                    rv.VerdictError, "ResultSummary shows a crash, abort, or error"
                ):
                    rv.parse_results_file(results)

    def test_trx_summary_stderr_turns_green_control_red(self):
        known_path = self.write_known([make_entry("Ns.Class.Known")])
        base = self.write_trx([("Ns.Class.Known", "failed", "boom")])
        code, output = self.run_cli(
            [
                "--results",
                str(base),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)

        for index, stderr_text in enumerate(
            (
                "Test host process was killed by signal 9.",
                "Segmentation fault (core dumped)",
            )
        ):
            with self.subTest(stderr_text=stderr_text):
                results = self.write_trx(
                    [("Ns.Class.Known", "failed", "boom")],
                    name=f"stderr-{index}.trx",
                    summary_output=f"<StdErr>{escape(stderr_text)}</StdErr>",
                )
                code, output = self.run_cli(
                    [
                        "--results",
                        str(results),
                        "--known-failures",
                        str(known_path),
                        "--test-exit-code",
                        "1",
                    ]
                )
                self.assertEqual(1, code)
                self.assertIn("Verdict: RED", output)
                self.assertIn("TRX ResultSummary contains StdErr output", output)

    def test_trx_summary_stdout_allowed(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            summary_output="<StdOut>ordinary output</StdOut>",
        )
        parsed = rv.parse_results_file(results)
        self.assertEqual(1, len(parsed))

    def test_trx_missing_test_definitions_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            include_definitions=False,
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "exactly one TestDefinitions element"
        ):
            rv.parse_results_file(results)

    def test_trx_missing_test_entries_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            include_entries=False,
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "exactly one TestEntries element"
        ):
            rv.parse_results_file(results)

    def test_trx_definition_without_result_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            extra_definition_ids=("orphan-definition",),
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "TRX definition has no result: orphan-definition"
        ):
            rv.parse_results_file(results)

    def test_trx_entry_without_result_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            extra_entries=("orphan-execution",),
        )
        with self.assertRaisesRegex(
            rv.VerdictError,
            "TRX TestEntry has no matching result: orphan-execution",
        ):
            rv.parse_results_file(results)

    def test_trx_result_without_entry_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", ""), ("Ns.Class.B", "passed", "")],
            omit_entry_indexes=(0,),
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "TRX result has no matching TestEntry: exec-0"
        ):
            rv.parse_results_file(results)

    def test_trx_crash_detection_turns_green_control_red(self):
        known_path = self.write_known([make_entry("Ns.Class.Known")])
        base = self.write_trx([("Ns.Class.Known", "failed", "boom")])
        args = [
            "--results",
            str(base),
            "--known-failures",
            str(known_path),
            "--test-exit-code",
            "1",
        ]
        code, output = self.run_cli(args)
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)

        crashed = self.write_trx(
            [("Ns.Class.Known", "failed", "boom")],
            name="crashed.trx",
            summary_output="<ErrorInfo><Message>Test host process crashed.</Message></ErrorInfo>",
        )
        code, output = self.run_cli(
            [
                "--results",
                str(crashed),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("TRX ResultSummary shows a crash, abort, or error", output)

        warning = self.write_trx(
            [("Ns.Class.Known", "failed", "boom")],
            name="warning.trx",
            run_infos=[
                (
                    "Warning",
                    "Test host process for source(s) 'suite.dll' exited with error: connection lost.",
                )
            ],
        )
        code, output = self.run_cli(
            [
                "--results",
                str(warning),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("TRX contains an aborted or crashed test host message", output)

    def test_trx_summary_completed_with_failures_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "failed", "boom")],
            summary_outcome="Completed",
        )
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(results)

    def test_trx_counter_mismatch_rejected(self):
        for counters in (
            {"total": 2},
            {"passed": 0},
            {"executed": 0},
            {"aborted": 1},
            {"notExecuted": 5},
        ):
            with self.subTest(counters=counters):
                results = self.write_trx(
                    [("Ns.Class.A", "passed", "")],
                    counters=counters,
                )
                with self.assertRaises(rv.VerdictError):
                    rv.parse_results_file(results)

    def test_trx_error_and_timeout_rows_on_unlisted_test_are_red(self):
        for outcome in ("Error", "Timeout"):
            with self.subTest(outcome=outcome):
                results = self.write_trx(
                    [("Ns.Class.Failure", outcome, "boom")]
                )
                parsed = rv.parse_results_file(results)
                self.assertEqual(1, len(parsed))
                self.assertEqual("failed", parsed[0].outcome)
                known_path = self.write_known([])
                known = rv.load_known_failures(known_path)
                verdict = rv.evaluate(
                    parsed, known, TODAY, test_exit_code=1
                )
                self.assertTrue(verdict.red)
                self.assertEqual(["Ns.Class.Failure"], verdict.new_failures)

    def test_trx_run_info_abort_or_crash_rejected(self):
        for outcome in ("Error", "Warning"):
            for text in (
                "The active test run was aborted.",
                "Test host process exited with code 1",
                "testhost crashed unexpectedly",
                "Test host process for source(s) 'suite.dll' exited with error: connection lost.",
                "Test host process for source(s) 'suite.dll' crashed.",
                "Test host process for source(s) 'suite.dll' terminated.",
                "Test host process for source(s) 'suite.dll' aborted.",
            ):
                with self.subTest(outcome=outcome, text=text):
                    results = self.write_trx(
                        [("Ns.Class.A", "passed", "")],
                        run_infos=[(outcome, text)],
                    )
                    with self.assertRaisesRegex(
                        rv.VerdictError,
                        "aborted or crashed|not an xUnit failure notification",
                    ):
                        rv.parse_results_file(results)

    def test_trx_run_info_duplicate_id_warning_allowed(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            run_infos=[
                (
                    "Warning",
                    "[xUnit.net 00:00:01.00] Ns.Class: Skipping test case with duplicate ID 'abc'",
                )
            ],
        )
        parsed = rv.parse_results_file(results)
        self.assertEqual(1, len(parsed))

    def test_trx_run_info_error_non_xunit_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            run_infos=[("Error", "some run-level error")],
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "not an xUnit failure notification"
        ):
            rv.parse_results_file(results)

    def test_trx_aborted_run_info_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            run_infos=[("Aborted", "run stopped")],
        )
        with self.assertRaisesRegex(rv.VerdictError, "aborted run info"):
            rv.parse_results_file(results)

    def test_trx_run_info_error_xunit_unrecorded_test_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            run_infos=[("Error", "[xUnit.net 00:00:01]     Ns.Class.Other [FAIL]")],
        )
        with self.assertRaisesRegex(
            rv.VerdictError, "does not match a recorded test failure"
        ):
            rv.parse_results_file(results)

    def test_trx_run_info_ordinary_failure_warning_allowed(self):
        for outcome in ("Error", "Failed"):
            for text in (
                "[xUnit.net] Ns.Class.A [FAIL]",
                "[xUnit.net 00:00:01.23]     Ns.Class.A [FAIL]",
            ):
                with self.subTest(outcome=outcome, text=text):
                    results = self.write_trx(
                        [("Ns.Class.A", "failed", "boom")],
                        run_infos=[(outcome, text)],
                    )
                    parsed = rv.parse_results_file(results)
                    self.assertEqual(1, len(parsed))

    def test_trx_run_info_failed_non_xunit_rejected(self):
        results = self.write_trx(
            [("Ns.Class.A", "passed", "")],
            run_infos=[("Failed", "Test adapter initialization failed.")],
        )
        with self.assertRaisesRegex(
            rv.VerdictError,
            "Failed run info that is not an xUnit failure notification",
        ):
            rv.parse_results_file(results)

    def test_trx_multiple_error_infos_rejected_as_ambiguous(self):
        valid = trx_xml([("Ns.Class.Known", "failed", "boom")])
        payload = valid.replace(
            "<ErrorInfo><Message>boom</Message></ErrorInfo>",
            "<ErrorInfo><Message>boom</Message></ErrorInfo>"
            "<ErrorInfo><Message>other</Message></ErrorInfo>",
            1,
        )
        results = self.root / "results.trx"
        results.write_text(payload, encoding="utf-8")
        known_path = self.write_known([make_entry("Ns.Class.Known")])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("multiple ErrorInfo elements", output)

    def test_trx_multiple_error_messages_rejected_as_ambiguous(self):
        valid = trx_xml([("Ns.Class.Known", "failed", "boom")])
        payload = valid.replace(
            "<ErrorInfo><Message>boom</Message></ErrorInfo>",
            "<ErrorInfo><Message>other</Message><Message>boom</Message></ErrorInfo>",
            1,
        )
        results = self.root / "results.trx"
        results.write_text(payload, encoding="utf-8")
        known_path = self.write_known([make_entry("Ns.Class.Known")])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("multiple Message elements", output)

    def test_duplicate_names_one_failing_unlisted_is_red(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome("Ns.Class.Dup", "passed", ""),
                rv.TestOutcome("Ns.Class.Dup", "failed", "boom"),
            ],
            [],
        )
        self.assertTrue(verdict.red)
        self.assertEqual(["Ns.Class.Dup"], verdict.new_failures)

    def test_duplicate_names_unlisted_all_pass_is_green(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome("Ns.Class.Dup", "passed", ""),
                rv.TestOutcome("Ns.Class.Dup", "passed", ""),
            ],
            [],
        )
        self.assertFalse(verdict.red)

    def test_duplicate_names_listed_one_failure_one_pass_is_red_ambiguous(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome("Ns.Class.Dup", "passed", ""),
                rv.TestOutcome("Ns.Class.Dup", "failed", "boom"),
            ],
            [make_entry("Ns.Class.Dup")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(
            any("multiple result rows" in reason for reason in verdict.red_reasons)
        )
        self.assertEqual(["Ns.Class.Dup"], verdict.known_failures)

    def test_duplicate_names_listed_all_pass_is_red_ambiguous(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome("Ns.Class.Dup", "passed", ""),
                rv.TestOutcome("Ns.Class.Dup", "passed", ""),
            ],
            [make_entry("Ns.Class.Dup")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(
            any("multiple result rows" in reason for reason in verdict.red_reasons)
        )
        self.assertEqual([], verdict.unexpected_passes)

    def test_duplicate_names_listed_one_matching_one_mismatching_is_red(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome("Ns.Class.Dup", "failed", "boom"),
                rv.TestOutcome("Ns.Class.Dup", "failed", "different"),
            ],
            [make_entry("Ns.Class.Dup")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(
            any("multiple result rows" in reason for reason in verdict.red_reasons)
        )
        self.assertEqual(["Ns.Class.Dup"], verdict.signature_mismatches)
        self.assertEqual(["Ns.Class.Dup"], verdict.known_failures)

    def test_duplicate_names_listed_any_skipped_is_red(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome("Ns.Class.Dup", "failed", "boom"),
                rv.TestOutcome("Ns.Class.Dup", "skipped", ""),
            ],
            [make_entry("Ns.Class.Dup")],
        )
        self.assertTrue(verdict.red)
        self.assertTrue(
            any("multiple result rows" in reason for reason in verdict.red_reasons)
        )
        self.assertTrue(any("skipped" in reason for reason in verdict.red_reasons))

    def test_different_theory_argument_of_listed_method_is_red(self):
        verdict = self.evaluate(
            [
                rv.TestOutcome('Ns.Class.Method(arg: "a")', "failed", "boom"),
                rv.TestOutcome('Ns.Class.Method(arg: "b")', "failed", "boom"),
            ],
            [make_entry('Ns.Class.Method(arg: "a")')],
        )
        self.assertTrue(verdict.red)
        self.assertEqual(['Ns.Class.Method(arg: "b")'], verdict.new_failures)
        self.assertEqual(['Ns.Class.Method(arg: "a")'], verdict.known_failures)

    def test_rerun_command_runs_and_reads_exact_test(self):
        fake = self.root / "fake_rerun.py"
        marker = self.root / "method.txt"
        fake.write_text(
            "import pathlib, sys\n"
            "results_dir = pathlib.Path(sys.argv[1])\n"
            f"pathlib.Path({str(marker)!r}).write_text(sys.argv[2], encoding='utf-8')\n"
            "results_dir.mkdir(parents=True, exist_ok=True)\n"
            "(results_dir / 'rerun.trx').write_text(\n"
            "    '<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">'\n"
            "    '<Results><UnitTestResult testId=\"test-1\" executionId=\"exec-1\" testName=\"Ns.Class.Method(arg: &quot;read&quot;)\" outcome=\"Passed\" />'\n"
            "    '</Results>'\n"
            "    '<TestDefinitions><UnitTest id=\"test-1\" /></TestDefinitions>'\n"
            "    '<TestEntries><TestEntry testId=\"test-1\" executionId=\"exec-1\" /></TestEntries>'\n"
            "    '<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" '\n"
            "    'passed=\"1\" failed=\"0\" error=\"0\" timeout=\"0\" aborted=\"0\" inconclusive=\"0\" '\n"
            "    'passedButRunAborted=\"0\" notRunnable=\"0\" notExecuted=\"0\" disconnected=\"0\" '\n"
            "    'warning=\"0\" completed=\"0\" inProgress=\"0\" pending=\"0\" /></ResultSummary>'\n"
            "    '</TestRun>', encoding='utf-8')\n",
            encoding="utf-8",
        )
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        outcome = rv.run_rerun_command(template, 'Ns.Class.Method(arg: "read")')
        self.assertEqual("passed", outcome.outcome)
        self.assertEqual("Ns.Class.Method", marker.read_text(encoding="utf-8"))

    def test_rerun_command_placeholders_only_substitute_method_and_results_dir(self):
        fake = self.root / "fake_record.py"
        marker = self.root / "argv.txt"
        fake.write_text(
            "import pathlib, sys\n"
            f"pathlib.Path({str(marker)!r}).write_text('|'.join(sys.argv[1:]), encoding='utf-8')\n"
            "results_dir = pathlib.Path(sys.argv[1])\n"
            "(results_dir / 'rerun.trx').write_text(\n"
            "    '<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">'\n"
            "    '<Results><UnitTestResult testId=\"test-1\" executionId=\"exec-1\" testName=\"Ns.Class.Method(arg: &quot;{method}&quot;)\" outcome=\"Passed\" />'\n"
            "    '</Results>'\n"
            "    '<TestDefinitions><UnitTest id=\"test-1\" /></TestDefinitions>'\n"
            "    '<TestEntries><TestEntry testId=\"test-1\" executionId=\"exec-1\" /></TestEntries>'\n"
            "    '<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" '\n"
            "    'passed=\"1\" failed=\"0\" error=\"0\" timeout=\"0\" aborted=\"0\" inconclusive=\"0\" '\n"
            "    'passedButRunAborted=\"0\" notRunnable=\"0\" notExecuted=\"0\" disconnected=\"0\" '\n"
            "    'warning=\"0\" completed=\"0\" inProgress=\"0\" pending=\"0\" /></ResultSummary>'\n"
            "    '</TestRun>', encoding='utf-8')\n",
            encoding="utf-8",
        )
        test_name = 'Ns.Class.Method(arg: "{method}")'
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method} {name}"
        )
        outcome = rv.run_rerun_command(template, test_name)
        self.assertEqual("passed", outcome.outcome)
        recorded = marker.read_text(encoding="utf-8").split("|")
        self.assertEqual("Ns.Class.Method", recorded[1])
        self.assertIn("{name}", recorded)

    def test_rerun_command_unsafe_method_name_rejected(self):
        template = f"{shlex.quote(sys.executable)} -c pass {{results_dir}} {{method}}"
        with mock.patch.object(rv.subprocess, "run") as run_mock:
            with self.assertRaisesRegex(rv.VerdictError, "unsafe characters"):
                rv.run_rerun_command(template, "Ns.Class.Method~Bad()")
            self.assertFalse(run_mock.called)

    def test_rerun_command_method_name_trailing_newline_rejected(self):
        template = f"{shlex.quote(sys.executable)} -c pass {{results_dir}} {{method}}"
        for test_name in (
            "Ns.Class.Method\n",
            "Ns.Class.Method\n(arg: 1)",
        ):
            with self.subTest(test_name=test_name):
                with mock.patch.object(rv.subprocess, "run") as run_mock:
                    with self.assertRaisesRegex(rv.VerdictError, "unsafe characters"):
                        rv.run_rerun_command(template, test_name)
                    self.assertFalse(run_mock.called)

    def test_rerun_command_unbalanced_quotes_is_verdict_error(self):
        template = f"{shlex.quote(sys.executable)} 'unterminated"
        with mock.patch.object(rv.subprocess, "run") as run_mock:
            with self.assertRaisesRegex(rv.VerdictError, "could not be parsed"):
                rv.run_rerun_command(template, "Ns.Class.Method")
            self.assertFalse(run_mock.called)

    def test_rerun_command_subprocess_value_error_is_verdict_error(self):
        template = f"{shlex.quote(sys.executable)} -c pass {{results_dir}} {{method}}"
        with mock.patch.object(
            rv.subprocess, "run", side_effect=ValueError("embedded null byte")
        ):
            with self.assertRaisesRegex(rv.VerdictError, "invalid arguments"):
                rv.run_rerun_command(template, "Ns.Class.Method")

    def test_rerun_command_without_trx_raises(self):
        fake = self.root / "fake_no_trx.py"
        fake.write_text("import sys\n", encoding="utf-8")
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        with self.assertRaises(rv.VerdictError):
            rv.run_rerun_command(template, "Ns.Class.Method")

    def test_rerun_command_multiple_trx_files_raises(self):
        fake = self.root / "fake_two_trx.py"
        fake.write_text(
            "import pathlib, sys\n"
            "results_dir = pathlib.Path(sys.argv[1])\n"
            "trx = ('<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">'\n"
            "       '<Results><UnitTestResult testId=\"test-1\" executionId=\"exec-1\" testName=\"Ns.Class.Method\" outcome=\"Passed\" /></Results>'\n"
            "       '<TestDefinitions><UnitTest id=\"test-1\" /></TestDefinitions>'\n"
            "       '<TestEntries><TestEntry testId=\"test-1\" executionId=\"exec-1\" /></TestEntries>'\n"
            "       '<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" '\n"
            "       'failed=\"0\" error=\"0\" timeout=\"0\" /></ResultSummary></TestRun>')\n"
            "(results_dir / 'a.trx').write_text(trx, encoding='utf-8')\n"
            "(results_dir / 'b.trx').write_text(trx, encoding='utf-8')\n",
            encoding="utf-8",
        )
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        with self.assertRaises(rv.VerdictError):
            rv.run_rerun_command(template, "Ns.Class.Method")

    def test_rerun_command_nonzero_other_code_raises(self):
        fake = self.root / "fake_exit_137.py"
        fake.write_text("import sys\nsys.exit(137)\n", encoding="utf-8")
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        with self.assertRaises(rv.VerdictError):
            rv.run_rerun_command(template, "Ns.Class.Method")

    def test_rerun_command_exit_mismatch_raises(self):
        fake = self.root / "fake_mismatch.py"
        fake.write_text(
            "import pathlib, sys\n"
            "results_dir = pathlib.Path(sys.argv[1])\n"
            "trx = ('<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">'\n"
            "       '<Results><UnitTestResult testId=\"test-1\" executionId=\"exec-1\" testName=\"Ns.Class.Method\" outcome=\"Failed\">'\n"
            "       '<Output><ErrorInfo><Message>boom</Message></ErrorInfo></Output></UnitTestResult></Results>'\n"
            "       '<TestDefinitions><UnitTest id=\"test-1\" /></TestDefinitions>'\n"
            "       '<TestEntries><TestEntry testId=\"test-1\" executionId=\"exec-1\" /></TestEntries>'\n"
            "       '<ResultSummary outcome=\"Failed\"><Counters total=\"1\" executed=\"1\" passed=\"0\" '\n"
            "       'failed=\"1\" error=\"0\" timeout=\"0\" /></ResultSummary></TestRun>')\n"
            "(results_dir / 'rerun.trx').write_text(trx, encoding='utf-8')\n",
            encoding="utf-8",
        )
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        with self.assertRaises(rv.VerdictError):
            rv.run_rerun_command(template, "Ns.Class.Method")

    def test_rerun_command_other_failing_test_raises(self):
        fake = self.root / "fake_other_failure.py"
        fake.write_text(
            "import pathlib, sys\n"
            "results_dir = pathlib.Path(sys.argv[1])\n"
            "trx = ('<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">'\n"
            "       '<Results>'\n"
            "       '<UnitTestResult testId=\"test-1\" executionId=\"exec-1\" testName=\"Ns.Class.Method\" outcome=\"Passed\" />'\n"
            "       '<UnitTestResult testId=\"test-2\" executionId=\"exec-2\" testName=\"Ns.Class.Other\" outcome=\"Failed\">'\n"
            "       '<Output><ErrorInfo><Message>boom</Message></ErrorInfo></Output></UnitTestResult>'\n"
            "       '</Results>'\n"
            "       '<TestDefinitions><UnitTest id=\"test-1\" /><UnitTest id=\"test-2\" /></TestDefinitions>'\n"
            "       '<TestEntries><TestEntry testId=\"test-1\" executionId=\"exec-1\" />'\n"
            "       '<TestEntry testId=\"test-2\" executionId=\"exec-2\" /></TestEntries>'\n"
            "       '<ResultSummary outcome=\"Failed\"><Counters total=\"2\" executed=\"2\" passed=\"1\" '\n"
            "       'failed=\"1\" error=\"0\" timeout=\"0\" /></ResultSummary></TestRun>')\n"
            "(results_dir / 'rerun.trx').write_text(trx, encoding='utf-8')\n"
            "sys.exit(1)\n",
            encoding="utf-8",
        )
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        with self.assertRaises(rv.VerdictError):
            rv.run_rerun_command(template, "Ns.Class.Method")

    def test_rerun_command_exact_name_missing_raises(self):
        fake = self.root / "fake_missing_exact.py"
        fake.write_text(
            "import pathlib, sys\n"
            "results_dir = pathlib.Path(sys.argv[1])\n"
            "trx = ('<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">'\n"
            "       '<Results><UnitTestResult testId=\"test-1\" executionId=\"exec-1\" testName=\"Ns.Class.Other\" outcome=\"Passed\" /></Results>'\n"
            "       '<TestDefinitions><UnitTest id=\"test-1\" /></TestDefinitions>'\n"
            "       '<TestEntries><TestEntry testId=\"test-1\" executionId=\"exec-1\" /></TestEntries>'\n"
            "       '<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" '\n"
            "       'failed=\"0\" error=\"0\" timeout=\"0\" /></ResultSummary></TestRun>')\n"
            "(results_dir / 'rerun.trx').write_text(trx, encoding='utf-8')\n",
            encoding="utf-8",
        )
        template = (
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            "{results_dir} {method}"
        )
        with self.assertRaises(rv.VerdictError):
            rv.run_rerun_command(template, "Ns.Class.Method")

    def write_cli_rerun_fake(self):
        marker = self.root / "rerun_count.txt"
        self.cli_rerun_marker = marker
        fake = self.root / "fake_cli_rerun.py"
        fake.write_text(
            "import pathlib, sys\n"
            f"marker = pathlib.Path({str(marker)!r})\n"
            "with marker.open('a', encoding='utf-8') as handle:\n"
            "    handle.write('run\\n')\n"
            + '''from xml.sax.saxutils import escape
results_dir = pathlib.Path(sys.argv[1])
method = sys.argv[2]
scenario = sys.argv[3]
target = 'Ns.Class.Flake(arg: "x")'
def attr(value):
    return escape(value, {'"': '&quot;', "'": '&apos;'})
def write_trx(rows):
    counts = {'Passed': 0, 'Failed': 0, 'NotExecuted': 0}
    parts = [
        '<?xml version="1.0" encoding="utf-8"?>',
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>',
    ]
    result_ids = []
    for index, (name, outcome, message) in enumerate(rows):
        test_id = f'test-{index}'
        execution_id = f'exec-{index}'
        result_ids.append((test_id, execution_id))
        counts[outcome] = counts.get(outcome, 0) + 1
        parts.append(
            f'<UnitTestResult testId="{test_id}" executionId="{execution_id}" '
            f'testName="{attr(name)}" outcome="{outcome}">'
        )
        if message:
            parts.append(
                f'<Output><ErrorInfo><Message>{escape(message)}</Message></ErrorInfo></Output>'
            )
        parts.append('</UnitTestResult>')
    parts.append('</Results>')
    parts.append('<TestDefinitions>')
    for test_id, _ in result_ids:
        parts.append(f'<UnitTest id="{test_id}" />')
    parts.append('</TestDefinitions>')
    parts.append('<TestEntries>')
    for test_id, execution_id in result_ids:
        parts.append(
            f'<TestEntry testId="{test_id}" executionId="{execution_id}" />'
        )
    parts.append('</TestEntries>')
    passed = counts.get('Passed', 0)
    failed = counts.get('Failed', 0)
    skipped = counts.get('NotExecuted', 0)
    executed = passed + failed
    summary = 'Failed' if failed else 'Completed'
    parts.append(
        f'<ResultSummary outcome="{summary}"><Counters total="{len(rows)}" '
        f'executed="{executed}" passed="{passed}" failed="{failed}" error="0" '
        f'timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" '
        f'notRunnable="0" notExecuted="{skipped}" disconnected="0" warning="0" '
        f'completed="0" inProgress="0" pending="0" /></ResultSummary></TestRun>'
    )
    (results_dir / 'rerun.trx').write_text(''.join(parts), encoding='utf-8')
if scenario == 'pass':
    write_trx([(target, 'Passed', '')])
    sys.exit(0)
if scenario == 'fail':
    write_trx([(target, 'Failed', 'boom')])
    sys.exit(1)
if scenario == 'skip':
    write_trx([(target, 'NotExecuted', '')])
    sys.exit(0)
if scenario == 'junit_only':
    (results_dir / 'rerun.xml').write_text(
        '<testsuites><testsuite name="s" tests="1" failures="0" errors="0" skipped="0">'
        '<testcase classname="Ns.Class" name="Flake" /></testsuite></testsuites>',
        encoding='utf-8',
    )
    sys.exit(0)
if scenario == 'exit1_passes':
    write_trx([(target, 'Passed', '')])
    sys.exit(1)
if scenario == 'exit137_pass':
    write_trx([(target, 'Passed', '')])
    sys.exit(137)
if scenario == 'sibling_pass':
    write_trx([('Ns.Class.Flake(arg: "y")', 'Passed', '')])
    sys.exit(0)
if scenario == 'duplicate':
    write_trx([(target, 'Failed', 'boom'), (target, 'Passed', '')])
    sys.exit(1)
raise SystemExit(2)
''',
            encoding="utf-8",
        )
        return fake

    def run_cli_flake(self, scenario, *, with_junit=False):
        fake = self.write_cli_rerun_fake()
        target = 'Ns.Class.Flake(arg: "x")'
        known_path = self.write_known([make_entry(target, kind="flake")])
        trx = self.write_trx([(target, "failed", "boom")])
        args = [
            "--results",
            str(trx),
            "--known-failures",
            str(known_path),
            "--test-exit-code",
            "1",
            "--rerun-command",
            f"{shlex.quote(sys.executable)} {shlex.quote(str(fake))} "
            f"{{results_dir}} {{method}} {scenario}",
        ]
        if with_junit:
            junit = self.write_junit([(target, "failed", "boom")])
            args.extend(["--junit-results", str(junit)])
        return self.run_cli(args)

    def test_cli_flake_rerun_passes(self):
        code, output = self.run_cli_flake("pass")
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)
        self.assertIn("failed first run, passed on rerun", output)

    def test_cli_flake_rerun_red_scenarios(self):
        cases = (
            ("fail", "failed twice"),
            ("skip", "skipped on rerun"),
            ("junit_only", "exactly one TRX file"),
            ("exit1_passes", "exited 1 but recorded no failures"),
            ("exit137_pass", "exited with code 137"),
            ("sibling_pass", "did not include the listed test"),
            ("duplicate", "multiple rows for the listed test"),
        )
        for scenario, expected in cases:
            with self.subTest(scenario=scenario):
                code, output = self.run_cli_flake(scenario)
                self.assertEqual(1, code)
                self.assertIn("Verdict: RED", output)
                self.assertIn(expected, output)

    def test_cli_flake_with_junit_failure_reruns_once(self):
        code, output = self.run_cli_flake("pass", with_junit=True)
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)
        self.assertEqual(
            ["run"],
            self.cli_rerun_marker.read_text(encoding="utf-8").splitlines(),
        )

    def test_checked_in_known_failures_file_loads(self):
        path = Path(__file__).resolve().parents[2] / "tests" / "known-failures.json"
        known = rv.load_known_failures(path)
        self.assertNotIn(
            "nashira_backend.Tests.Security.Integrations.HiddenConnectionReadsTests."
            "A_hidden_integration_does_not_shadow_a_visible_one_by_name",
            known.entries,
        )

    def test_parse_results_file_expected_kind_rejects_mismatch(self):
        trx = self.write_trx([("Ns.Class.A", "passed", "")])
        with self.assertRaises(rv.VerdictError):
            rv.parse_results_file(trx, expected_kind="junit")

    def test_cli_junit_results_missing_is_red(self):
        trx = self.write_trx([("Ns.Class.A", "passed", "")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(self.root / "missing.xml"),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)

    def test_cli_junit_results_parses_and_matches_count(self):
        trx = self.write_trx([("Ns.Class.A", "passed", "")])
        junit = self.write_junit([("Ns.Class.A", "passed", "")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)

    def test_cli_junit_count_mismatch_is_red(self):
        trx = self.write_trx([("Ns.Class.A", "passed", "")])
        junit = self.write_junit(
            [("Ns.Class.A", "passed", ""), ("Ns.Class.B", "passed", "")]
        )
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("counts differ", output)

    def test_cli_junit_requires_trx_results(self):
        results = self.write_junit([("Ns.Class.A", "passed", "")])
        junit = self.write_junit([("Ns.Class.A", "passed", "")], name="second.xml")
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(results),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("not TRX format", output)

    def test_cli_junit_failure_matches_trx_known_failure(self):
        name = "Ns.Class.Known"
        trx = self.write_trx([(name, "failed", "boom")])
        junit = self.write_junit([(name, "failed", "boom")])
        known_path = self.write_known([make_entry(name)])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)

    def test_cli_junit_different_failing_tests_red(self):
        trx = self.write_trx([("Ns.Class.A", "failed", "boom")])
        junit = self.write_junit([("Ns.Class.B", "failed", "boom")])
        known_path = self.write_known([])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("failing tests differ", output)

    def test_cli_junit_failure_signature_mismatch_red(self):
        name = "Ns.Class.Known"
        trx = self.write_trx([(name, "failed", "boom")])
        junit = self.write_junit([(name, "failed", "different")])
        known_path = self.write_known([make_entry(name)])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("JUnit failure signature does not match", output)

    def test_cli_junit_normalizes_escaped_control_characters(self):
        raw_name = 'Ns.Class.Method(arg: "a\x7f")'
        junit_name = 'Ns.Class.Method(arg: "a\\u007f")'
        trx = self.write_trx([(raw_name, "failed", "boom")])
        junit = self.write_junit([(junit_name, "failed", "boom")])
        known_path = self.write_known([make_entry(raw_name)])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "1",
            ]
        )
        self.assertEqual(0, code)
        self.assertIn("Verdict: GREEN", output)

    def test_cli_junit_listed_pass_in_trx_skipped_in_junit_is_red(self):
        name = "Ns.Class.Known"
        trx = self.write_trx([(name, "passed", "")])
        junit = self.write_junit([(name, "skipped", "")])
        known_path = self.write_known([make_entry(name)])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("listed test outcome differs between TRX and JUnit", output)
        self.assertNotIn("Unexpected passes", output)

    def test_cli_junit_listed_skipped_in_trx_pass_in_junit_is_red(self):
        name = "Ns.Class.Known"
        trx = self.write_trx([(name, "skipped", "")])
        junit = self.write_junit([(name, "passed", "")])
        known_path = self.write_known([make_entry(name)])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("listed test outcome differs between TRX and JUnit", output)

    def test_cli_junit_listed_missing_from_junit_is_red(self):
        name = "Ns.Class.Known"
        trx = self.write_trx(
            [(name, "passed", ""), ("Ns.Class.Other", "passed", "")]
        )
        junit = self.write_junit(
            [("Ns.Class.Other", "passed", ""), ("Ns.Class.Replacement", "passed", "")]
        )
        known_path = self.write_known([make_entry(name)])
        code, output = self.run_cli(
            [
                "--results",
                str(trx),
                "--junit-results",
                str(junit),
                "--known-failures",
                str(known_path),
                "--test-exit-code",
                "0",
            ]
        )
        self.assertEqual(1, code)
        self.assertIn("Verdict: RED", output)
        self.assertIn("listed test is missing from TRX or JUnit results", output)


if __name__ == "__main__":
    unittest.main()
