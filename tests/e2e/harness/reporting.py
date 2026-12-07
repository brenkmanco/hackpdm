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


def tier(level: int) -> Callable[[Any], Any]:
    """Tag a test class or test method with E2E tier 1..4."""
    if level not in VALID_TIERS:
        raise ValueError(f"E2E tier must be one of {sorted(VALID_TIERS)}, got {level!r}.")

    def _decorator(obj: Any) -> Any:
        setattr(obj, "_e2e_tier", level)
        return obj

    return _decorator


def feature(name: str) -> Callable[[Any], Any]:
    """Tag a test class or test method with an E2E feature identifier (e.g. 'F2')."""
    if not name or not isinstance(name, str):
        raise ValueError("Feature tag must be a non-empty string.")

    def _decorator(obj: Any) -> Any:
        setattr(obj, "_e2e_feature", name)
        return obj

    return _decorator


def get_test_tier(test: unittest.TestCase) -> int | None:
    method_name = getattr(test, "_testMethodName", None)
    if method_name:
        method = getattr(type(test), method_name, None)
        if method is not None and hasattr(method, "_e2e_tier"):
            return getattr(method, "_e2e_tier")
    return getattr(type(test), "_e2e_tier", None)


def get_test_feature(test: unittest.TestCase) -> str | None:
    method_name = getattr(test, "_testMethodName", None)
    if method_name:
        method = getattr(type(test), method_name, None)
        if method is not None and hasattr(method, "_e2e_feature"):
            return getattr(method, "_e2e_feature")
    return getattr(type(test), "_e2e_feature", None)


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
        ]
        if self.by_tier:
            lines.append("Per-tier breakdown:")
            for tier_key in sorted(self.by_tier):
                stats = self.by_tier[tier_key]
                lines.append(
                    f"  {tier_key}: total={stats['total']} passed={stats['passed']} "
                    f"failed={stats['failed']} skipped={stats['skipped']} errors={stats['errors']}"
                )
        if self.by_feature:
            lines.append("Per-feature breakdown:")
            for feat_key in sorted(self.by_feature):
                stats = self.by_feature[feat_key]
                lines.append(
                    f"  {feat_key}: total={stats['total']} passed={stats['passed']} "
                    f"failed={stats['failed']} skipped={stats['skipped']} errors={stats['errors']}"
                )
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

    def _elapsed(self, test: unittest.TestCase) -> float:
        t0 = self._start_times.pop(test.id(), None)
        return (time.perf_counter() - t0) if t0 is not None else 0.0

    def _record(self, test: unittest.TestCase, status: str, message: str = "") -> None:
        dur = self._elapsed(test)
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
            suffix = f" ({dur:.2f}s)"
            if message:
                first_line = message.strip().splitlines()[-1]
                suffix += f" - {first_line[:160]}"
            print(f"  {status.upper():7s} {tag} {test.id()}{suffix}", flush=True)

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
        loader = unittest.TestLoader()
        suite = loader.discover(
            start_dir=str(start_dir),
            pattern=pattern,
            top_level_dir=str(top_level_dir),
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
        for suite in self._suites:
            for case in self._iter_cases(suite):
                if tiers is not None:
                    case_tier = get_test_tier(case)
                    if case_tier not in tiers:
                        continue
                if features is not None:
                    case_feat = get_test_feature(case)
                    if case_feat not in features:
                        continue
                if name_filter and name_filter.lower() not in case.id().lower():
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
        passed = sum(1 for r in records if r.status == "passed")
        failed = sum(1 for r in records if r.status == "failed")
        skipped = sum(1 for r in records if r.status == "skipped")
        errors = sum(1 for r in records if r.status == "error")

        by_tier: dict[str, dict[str, int]] = {}
        by_feature: dict[str, dict[str, int]] = {}

        def _bump(bucket: dict[str, dict[str, int]], key: str, status: str) -> None:
            entry = bucket.setdefault(
                key, {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "errors": 0}
            )
            entry["total"] += 1
            if status == "passed":
                entry["passed"] += 1
            elif status == "failed":
                entry["failed"] += 1
            elif status == "skipped":
                entry["skipped"] += 1
            else:
                entry["errors"] += 1

        for rec in records:
            tier_key = f"Tier {rec.tier}" if rec.tier is not None else "Untagged"
            _bump(by_tier, tier_key, rec.status)
            if rec.feature:
                _bump(by_feature, rec.feature, rec.status)

        return E2ESuiteReport(
            suite=suite_name,
            started_at=started_at,
            duration_s=round(duration_s, 3),
            total=len(records),
            passed=passed,
            failed=failed,
            skipped=skipped,
            errors=errors,
            baseline_mode=baseline_mode,
            by_tier=by_tier,
            by_feature=by_feature,
            cases=records,
            metadata=metadata or {},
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
        duration_s = time.perf_counter() - t0
        return self.aggregate_report(
            suite_name=self.suite_name,
            records=result.records,
            started_at=started_at,
            duration_s=duration_s,
            baseline_mode=self.baseline_mode,
            metadata=metadata,
        )
