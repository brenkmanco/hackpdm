#!/usr/bin/env bash
# Local version of .github/workflows/odoo-integration.yml: PostgreSQL 15 + Odoo 16.0,
# addon tests, HackPDM.Tests, and desktop client smoke-test mode.
# Usage: Odoo/ci/run_local_smoke.sh [--tests-only | --smoke-only]
# Env: ODOO_PORT (8069), KEEP (0), NO_BUILD (0), SMOKE_THEMES ("NavyBlue:Fancy Light:Modern Light:Compact")
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"

MODE="${1:-all}"
ODOO_PORT="${ODOO_PORT:-8069}"
NET=hackpdm-smoke
PG=hackpdm-smoke-pg
ODOO=hackpdm-smoke-odoo
ODOO_IMAGE=hackpdm-odoo:16.0
export ODOO_DB=hackpdm_ci ODOO_USER=admin ODOO_PASSWORD=admin
export ODOO_URL="http://localhost:${ODOO_PORT}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
RESULTS="$ROOT/TestResults"
mkdir -p "$RESULTS"

log() {
	printf '\n\033[1m== %s\033[0m\n' "$*"
}

rm_containers() {
	docker rm -f "$ODOO" "$PG" >/dev/null 2>&1 || true
	docker network rm "$NET" >/dev/null 2>&1 || true
}

wait_until() {
	local attempts="$1"
	local delay="$2"
	shift 2
	for _ in $(seq 1 "$attempts"); do
		"$@" >/dev/null 2>&1 && return 0
		sleep "$delay"
	done
	return 1
}

cleanup() {
	local code=$?
	if [[ "${KEEP:-0}" != 1 ]]; then
		log "Removing containers"
		rm_containers
	else
		log "KEEP=1: Odoo left running at $ODOO_URL (docker rm -f $ODOO $PG; docker network rm $NET)"
	fi
	exit "$code"
}
trap cleanup EXIT

docker info >/dev/null 2>&1 || {
	echo "docker is not reachable (is your user in the docker group? log out/in after adding it)"
	exit 2
}

log "Building Odoo image"
docker build -q -t "$ODOO_IMAGE" Odoo/ci >/dev/null

log "Starting PostgreSQL"
rm_containers
docker network create "$NET" >/dev/null
docker run -d --name "$PG" --network "$NET" \
	-e POSTGRES_USER=odoo -e POSTGRES_PASSWORD=odoo -e POSTGRES_DB=postgres \
	postgres:15 >/dev/null
wait_until 60 1 docker exec "$PG" pg_isready -U odoo || {
	docker exec "$PG" pg_isready -U odoo
	exit 1
}

ODOO_ENV=(-e HOST="$PG" -e USER=odoo -e PASSWORD=odoo -v "$ROOT/Odoo/addons:/mnt/extra-addons:ro")

run_odoo_oneshot() {
	docker run --rm --network "$NET" "${ODOO_ENV[@]}" "$ODOO_IMAGE" odoo "$@"
}

log "Installing hackpdm addon into $ODOO_DB"
run_odoo_oneshot -d "$ODOO_DB" -i hackpdm --without-demo=all --stop-after-init >"$RESULTS/odoo-install.log" 2>&1 || {
	tail -50 "$RESULTS/odoo-install.log"
	exit 1
}
state=$(docker exec "$PG" psql -U odoo -d "$ODOO_DB" -tAc "select state from ir_module_module where name = 'hackpdm'")
echo "hackpdm module state: $state"
[[ "$state" == installed ]]

log "Running the hackpdm addon's server tests"
run_odoo_oneshot -d "${ODOO_DB}_tests" -i hackpdm --without-demo=all \
	--test-enable --test-tags /hackpdm --stop-after-init >"$RESULTS/odoo-tests.log" 2>&1 || {
	grep -E "FAIL|ERROR" "$RESULTS/odoo-tests.log" | tail -40
	echo "addon tests failed (see $RESULTS/odoo-tests.log)"
	exit 1
}
for suite in TestSafeguards TestServerFunctions; do
	grep -q "Starting $suite" "$RESULTS/odoo-tests.log" || {
		echo "addon tests $suite did not run"
		exit 1
	}
done
! grep -E "^.* (ERROR|CRITICAL) .*(FAIL|ERROR):" "$RESULTS/odoo-tests.log" || exit 1
grep -E "tests? .*(passed|failed)|of [0-9]+ tests" "$RESULTS/odoo-tests.log" | tail -2 || true

log "Starting Odoo on $ODOO_URL"
docker run -d --name "$ODOO" --network "$NET" -p "${ODOO_PORT}:8069" "${ODOO_ENV[@]}" "$ODOO_IMAGE" \
	odoo -d "$ODOO_DB" --db-filter="^${ODOO_DB}\$" >/dev/null
wait_until 60 2 curl -fsS "$ODOO_URL/web/health" || {
	docker logs "$ODOO" | tail -100
	exit 1
}

log "Seeding smoke data"
python3 Odoo/ci/seed_smoke_data.py "$ODOO_URL" "$ODOO_DB" "$ODOO_USER" "$ODOO_PASSWORD"

status=0
if [[ "$MODE" != --smoke-only ]]; then
	log "Running HackPDM.Tests against Odoo"
	dotnet test Src/HackPDM.Tests/HackPDM.Tests.csproj --logger "console;verbosity=minimal" || status=1
fi

if [[ "$MODE" != --tests-only ]]; then
	if [[ "${NO_BUILD:-0}" != 1 ]]; then
		log "Building desktop client"
		dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-desktop -p:Platform=x64 -c Debug -v q -nologo
	fi
	log "Client smoke test"
	export HACKPDM_SMOKE_TEST=1 \
		HACKPDM_ODOO_ADDRESS=localhost \
		HACKPDM_ODOO_PORT="$ODOO_PORT" \
		HACKPDM_ODOO_DB="$ODOO_DB" \
		HACKPDM_ODOO_USER="$ODOO_USER" \
		HACKPDM_ODOO_PASSWORD="$ODOO_PASSWORD" \
		HACKPDM_SMOKE_DIRECTORY=Parts \
		HACKPDM_SMOKE_MIN_ENTRIES=3 \
		HACKPDM_SMOKE_REPORT="$RESULTS/smoke-report.json" \
		HACKPDM_SMOKE_SCREENSHOT="$RESULTS/dependency-graph.png" \
		HACKPDM_SMOKE_TIMEOUT=240
	APP=(dotnet Src/HackPDM/bin/x64/Debug/net10.0-desktop/HackPDM.dll)
	run_smoke() {
		local theme="$1"
		local tag="${1:+-${1//:/-}}"
		local code
		local smoke_home
		tag="${tag,,}"
		smoke_home=$(mktemp -d)
		export HACKPDM_CONFIG_DIR="$smoke_home/config" \
			HACKPDM_DATA_DIR="$smoke_home/data" \
			HACKPDM_CREDENTIAL_STORE=file \
			HACKPDM_SMOKE_THEME="$theme" \
			HACKPDM_SMOKE_REPORT="$RESULTS/smoke-report$tag.json"
		local runner=(env "DISPLAY=${DISPLAY:-:0}" timeout 300)
		if command -v xvfb-run >/dev/null; then
			runner=(timeout 300 xvfb-run -a -s "-screen 0 1600x1000x24")
		else
			echo "(xvfb-run not installed: using DISPLAY=${DISPLAY:-:0}, a window will open)"
		fi
		set +e
		"${runner[@]}" "${APP[@]}" 2>&1 | tee "$RESULTS/smoke$tag.log"
		code=${PIPESTATUS[0]}
		rm -rf "$smoke_home"
		set -e
		echo "smoke${theme:+ ($theme)} exit code: $code"
		[[ "$code" == 0 ]] || status=1
	}
	run_smoke ""
	if [[ -f "$RESULTS/smoke-report.json" ]]; then
		cat "$RESULTS/smoke-report.json"
	fi
	for theme in ${SMOKE_THEMES-NavyBlue:Fancy Light:Modern Light:Compact}; do
		log "Client smoke test, started as $theme"
		run_smoke "$theme"
	done
fi

docker logs "$ODOO" >"$RESULTS/odoo-server.log" 2>&1 || true
log "Done (status $status). Logs in $RESULTS"
exit "$status"
