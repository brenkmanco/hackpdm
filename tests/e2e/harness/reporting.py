"""Tier/feature tagging, unittest integration, and JSON/console E2E reporting."""

from __future__ import annotations

from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
import json
from pathlib import Path
import time
from typing import Any, Callable, Iterable
import unittest


VALID_TIERS = frozenset({1, 2, 3, 4})
_STATUS_BUCKET_KEY = {"passed": "passed", "failed": "failed", "skipped": "skipped"}


def _tag_decorator(attr: str, value: Any) -> Callable[[Any], Any]:
    def _decorator(obj: Any) -> Any:
        setattr(obj, attr, value)
        return obj

    return _decorator


def tier(level: int) -> Callable[[Any], Any]:
    """Tag a test class or test method with E2E tier 1..4."""
    if level not in VALID_TIERS:
        raise ValueError(f"E2E tier must be one of {sorted(VALID_TIERS)}, got {level!r}.")
    return _tag_decorator("_e2e_tier", level)


def feature(name: str) -> Callable[[Any], Any]:
    """Tag a test class or test method with an E2E feature identifier (e.g. 'F2')."""
    if not name or not isinstance(name, str):
        raise ValueError("Feature tag must be a non-empty string.")
    return _tag_decorator("_e2e_feature", name)


def _get_test_attr(test: unittest.TestCase, attr: str) -> Any:
    method_name = getattr(test, "_testMethodName", None)
    if method_name:
        method = getattr(type(test), method_name, None)
        if method is not None and hasattr(method, attr):
            return getattr(method, attr)
    return getattr(type(test), attr, None)


def get_test_tier(test: unittest.TestCase) -> int | None:
    return _get_test_attr(test, "_e2e_tier")


def get_test_feature(test: unittest.TestCase) -> str | None:
    return _get_test_attr(test, "_e2e_feature")


def _format_breakdown(title: str, bucket: dict[str, dict[str, int]]) -> list[str]:
    if not bucket:
        return []
    lines = [f"{title}:"]
    for key in sorted(bucket):
        s = bucket[key]
        lines.append(
            f"  {key}: total={s['total']} passed={s['passed']} "
            f"failed={s['failed']} skipped={s['skipped']} errors={s['errors']}"
        )
    return lines


@dataclass
class E2ETestCaseResult:
    id: str
    status: str  # passed | failed | skipped | error
    duration_s: float
    tier: int | None = None
    feature: str | None = None
    message: str = ""


@dataclass
class E2ESuiteReport:
    suite: str
    started_at: str
    duration_s: float
    total: int
    passed: int
    failed: int
    skipped: int
    errors: int
    baseline_mode: bool = False
    by_tier: dict[str, dict[str, int]] = field(default_factory=dict)
    by_feature: dict[str, dict[str, int]] = field(default_factory=dict)
    cases: list[E2ETestCaseResult] = field(default_factory=list)
    metadata: dict[str, Any] = field(default_factory=dict)

    @property
    def ok(self) -> bool:
        return self.failed == 0 and self.errors == 0

    def to_dict(self) -> dict[str, Any]:
        payload = asdict(self)
        payload["ok"] = self.ok
        return payload

    def write_json(self, path: str | Path) -> Path:
        out_path = Path(path)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(self.to_dict(), indent=2), encoding="utf-8")
        return out_path

    def format_console_summary(self) -> str:
        lines = [
            f"=== E2E Report ({self.suite}) ===",
            f"Total: {self.total} | Passed: {self.passed} | Failed: {self.failed} "
            f"| Skipped: {self.skipped} | Errors: {self.errors} | Duration: {self.duration_s:.2f}s"
            + (" [BASELINE MODE]" if self.baseline_mode else ""),
            *_format_breakdown("Per-tier breakdown", self.by_tier),
            *_format_breakdown("Per-feature breakdown", self.by_feature),
        ]
        return "\n".join(lines)


class _RecordingTestResult(unittest.TestResult):
    def __init__(self, stream_verbose: bool = True) -> None:
        super().__init__()
        self.stream_verbose = stream_verbose
        self.records: list[E2ETestCaseResult] = []
        self._start_times: dict[str, float] = {}

    def startTest(self, test: unittest.TestCase) -> None:
        super().startTest(test)
        self._start_times[test.id()] = time.perf_counter()

    def _record(self, test: unittest.TestCase, status: str, message: str = "") -> None:
        t0 = self._start_times.pop(test.id(), None)
        dur = (time.perf_counter() - t0) if t0 is not None else 0.0
        t_lvl = get_test_tier(test)
        feat = get_test_feature(test)
        self.records.append(
            E2ETestCaseResult(
                id=test.id(),
                status=status,
                duration_s=round(dur, 4),
                tier=t_lvl,
                feature=feat,
                message=message,
            )
        )
        if self.stream_verbose:
            tag = f"[T{t_lvl or '?'}{'/' + feat if feat else ''}]"
            detail = f" - {message.strip().splitlines()[-1][:160]}" if message else ""
            print(f"  {status.upper():7s} {tag} {test.id()} ({dur:.2f}s){detail}", flush=True)

    def addSuccess(self, test: unittest.TestCase) -> None:
        super().addSuccess(test)
        self._record(test, "passed")

    def addFailure(self, test: unittest.TestCase, err) -> None:
        super().addFailure(test, err)
        self._record(test, "failed", self._exc_info_to_string(err, test))

    def addError(self, test: unittest.TestCase, err) -> None:
        super().addError(test, err)
        self._record(test, "error", self._exc_info_to_string(err, test))

    def addSkip(self, test: unittest.TestCase, reason: str) -> None:
        super().addSkip(test, reason)
        self._record(test, "skipped", reason)


class TestRegistry:
    """Collects and filters unittest TestCases by E2E tier, feature, and substring."""

    def __init__(self) -> None:
        self._suites: list[unittest.TestSuite] = []

    def discover(self, start_dir: Path, top_level_dir: Path, pattern: str = "test_*.py") -> None:
        if not start_dir.is_dir():
            return
        suite = unittest.TestLoader().discover(
            start_dir=str(start_dir), pattern=pattern, top_level_dir=str(top_level_dir)
        )
        self._suites.append(suite)

    def add_suite(self, suite: unittest.TestSuite) -> None:
        self._suites.append(suite)

    @staticmethod
    def _iter_cases(suite: unittest.TestSuite) -> Iterable[unittest.TestCase]:
        for item in suite:
            if isinstance(item, unittest.TestSuite):
                yield from TestRegistry._iter_cases(item)
            else:
                yield item

    def filtered_suite(
        self,
        tiers: set[int] | None = None,
        features: set[str] | None = None,
        name_filter: str | None = None,
    ) -> unittest.TestSuite:
        out = unittest.TestSuite()
        needle = name_filter.lower() if name_filter else None
        for suite in self._suites:
            for case in self._iter_cases(suite):
                if tiers is not None and get_test_tier(case) not in tiers:
                    continue
                if features is not None and get_test_feature(case) not in features:
                    continue
                if needle and needle not in case.id().lower():
                    continue
                out.addTest(case)
        return out


class E2ERunner:
    """Executes filtered unittest suites or manual self-check steps and builds E2ESuiteReport."""

    def __init__(self, suite_name: str, baseline_mode: bool = False, verbose: bool = True) -> None:
        self.suite_name = suite_name
        self.baseline_mode = baseline_mode
        self.verbose = verbose

    @staticmethod
    def aggregate_report(
        suite_name: str,
        records: list[E2ETestCaseResult],
        started_at: str,
        duration_s: float,
        baseline_mode: bool = False,
        metadata: dict[str, Any] | None = None,
    ) -> E2ESuiteReport:
        totals = {"passed": 0, "failed": 0, "skipped": 0, "errors": 0}
        by_tier: dict[str, dict[str, int]] = {}
        by_feature: dict[str, dict[str, int]] = {}

        def _bump(bucket: dict[str, dict[str, int]], key: str, status_key: str) -> None:
            entry = bucket.setdefault(
                key, {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "errors": 0}
            )
            entry["total"] += 1
            entry[status_key] += 1

        for rec in records:
            status_key = _STATUS_BUCKET_KEY.get(rec.status, "errors")
            totals[status_key] += 1
            _bump(by_tier, f"Tier {rec.tier}" if rec.tier is not None else "Untagged", status_key)
            if rec.feature:
                _bump(by_feature, rec.feature, status_key)

        return E2ESuiteReport(
            suite=suite_name,
            started_at=started_at,
            duration_s=round(duration_s, 3),
            total=len(records),
            baseline_mode=baseline_mode,
            by_tier=by_tier,
            by_feature=by_feature,
            cases=records,
            metadata=metadata or {},
            **totals,
        )

    def run_suite(
        self,
        suite: unittest.TestSuite,
        metadata: dict[str, Any] | None = None,
    ) -> E2ESuiteReport:
        started_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        t0 = time.perf_counter()
        result = _RecordingTestResult(stream_verbose=self.verbose)
        suite.run(result)
        return self.aggregate_report(
            suite_name=self.suite_name,
            records=result.records,
            started_at=started_at,
            duration_s=time.perf_counter() - t0,
            baseline_mode=self.baseline_mode,
            metadata=metadata,
        )
