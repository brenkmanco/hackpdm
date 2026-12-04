"""Reusable E2E test harness modules for HackPDM."""

from tests.e2e.harness.client_driver import (
    AutomationBridgeClient,
    AutomationCommandError,
    AutomationProtocolError,
    DesktopClientProcess,
    HeadlessDisplayUnavailableError,
    ResponsivenessMetrics,
    ShutdownMetrics,
)
from tests.e2e.harness.config import E2EConfig
from tests.e2e.harness.docker_stack import EphemeralOdooStack
from tests.e2e.harness.odoo_rpc import (
    AuthenticatedSession,
    OdooJsonRpcClient,
    OdooRpcFault,
)
from tests.e2e.harness.reporting import (
    E2ERunner,
    E2ESuiteReport,
    E2ETestCaseResult,
    TestRegistry,
    feature,
    tier,
)
from tests.e2e.harness.seed_e2e import SeededUser, SeededVault, seed_vault

__all__ = [
    "AuthenticatedSession",
    "AutomationBridgeClient",
    "AutomationCommandError",
    "AutomationProtocolError",
    "DesktopClientProcess",
    "E2EConfig",
    "E2ERunner",
    "E2ESuiteReport",
    "E2ETestCaseResult",
    "EphemeralOdooStack",
    "HeadlessDisplayUnavailableError",
    "OdooJsonRpcClient",
    "OdooRpcFault",
    "ResponsivenessMetrics",
    "SeededUser",
    "SeededVault",
    "ShutdownMetrics",
    "TestRegistry",
    "feature",
    "seed_vault",
    "tier",
]
