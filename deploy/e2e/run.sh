#!/usr/bin/env bash
# Starts the e2e stack, runs the e2e tests against it, and always tears the stack down (containers, networks, volumes).
#   deploy/e2e/run.sh [dotnet test args...]      e.g. deploy/e2e/run.sh --filter "FullyQualifiedName~SmokeTests"
# Exits with the test exit code; 2 when Docker is not reachable. Needs docker, python3 (stdlib only) and dotnet.
set -uo pipefail
cd "$(dirname "$0")/../.."

docker info >/dev/null 2>&1 || { echo "Docker is not reachable: start Colima, then run this again." >&2; exit 2; }

ENV_FILE=deploy/loadtest/loadtest.env
COMPOSE="docker compose -p bloom-e2e --env-file $ENV_FILE -f deploy/compose/docker-compose.yml -f deploy/loadtest/docker-compose.yml -f deploy/e2e/docker-compose.yml"
# Both profiles are named so `down` also removes anything a profile would have started; k6 and verify are never started by this script.
trap '$COMPOSE --profile loadtest --profile e2e-off down -v --remove-orphans' EXIT
trap 'exit 130' INT TERM # so Ctrl-C and kill still run the EXIT trap

env_of() { grep "^$1=" "$ENV_FILE" | cut -d= -f2-; }

# Waits (90 s) until the gateway answers GET /api/admin/launches with a non-5xx status for the seeded admin.
# RabbitMQ needs about 70 s after a create before it really accepts connections (deploy/loadtest/README.md), so `--wait` alone is not enough.
wait_ready() {
  LT_ORIGIN=$(env_of LT_ORIGIN) LT_ADMIN_EMAIL=$(env_of LT_ADMIN_EMAIL) LT_ADMIN_PASSWORD=$(env_of LT_ADMIN_PASSWORD) \
  LT_ADMIN_TOTP_BASE32=$(env_of LT_ADMIN_TOTP_BASE32) python3 -I - <<'PY'
import base64, hashlib, hmac, json, os, struct, sys, time, urllib.error, urllib.request

BASE, deadline = "http://127.0.0.1:8088", time.time() + 90

def call(method, path, body=None, token=None):
    h = {"Origin": os.environ["LT_ORIGIN"], "X-Forwarded-For": "100.127.255.1"}
    data = None
    if body is not None:
        data, h["Content-Type"] = json.dumps(body).encode(), "application/json"
    if token:
        h["Authorization"] = "Bearer " + token
    try:
        with urllib.request.urlopen(urllib.request.Request(BASE + path, data=data, headers=h, method=method), timeout=10) as r:
            return r.status, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.read()
    except OSError:
        return 0, b""

def totp(secret, now):  # RFC 6238: HMAC-SHA1, 30 s step, 6 digits
    h = hmac.new(base64.b32decode(secret), struct.pack(">Q", int(now // 30)), hashlib.sha1).digest()
    return "%06d" % ((struct.unpack(">I", h[h[19] & 15:][:4])[0] & 0x7FFFFFFF) % 1000000)

def sign_in():
    s, b = call("POST", "/api/auth/sign-in", {"email": os.environ["LT_ADMIN_EMAIL"], "password": os.environ["LT_ADMIN_PASSWORD"]})
    if s == 0 or s >= 500:
        return None  # not up yet
    if s != 200:
        sys.exit("admin sign-in refused: %d %s" % (s, b[:200]))  # a 4xx counts toward the lockout: do not retry
    s, b = call("POST", "/api/auth/staff/mfa", {"mfaChallengeId": json.loads(b)["mfaChallengeId"], "code": totp(os.environ["LT_ADMIN_TOTP_BASE32"], time.time())})
    if s == 200:
        return json.loads(b)["accessToken"]
    if s != 0 and s < 500:
        time.sleep(31 - time.time() % 30)  # the code was refused (a replay of an earlier step): the next step has a fresh one
    return None

token, status = None, 0
while time.time() < deadline:
    token = token or sign_in()
    if token:
        status, _ = call("GET", "/api/admin/launches", token=token)
        if 0 < status < 500:
            print("gateway ready: GET /api/admin/launches -> %d" % status)
            sys.exit(0)
    time.sleep(3)
sys.exit("gateway not ready after 90 s (signed in: %s, last status: %d)" % (bool(token), status))
PY
}

# Images are built one at a time: `up --build` builds them in parallel and they share the Dockerfile's BuildKit NuGet cache mount, so the
# restores race ("Could not find file ... /root/.nuget/packages/..."). The first build takes several minutes; later runs hit the layer cache.
BUILD_SERVICES=$($COMPOSE config --format json | python3 -I -c "import json, sys; print(*[n for n, s in json.load(sys.stdin)['services'].items() if 'build' in s])")
[ -n "$BUILD_SERVICES" ] || { echo "no service with a build section found" >&2; exit 1; }
for svc in $BUILD_SERVICES; do
  $COMPOSE build "$svc" || { echo "build of $svc failed" >&2; exit 1; }
done
# A worker may end unhealthy if RabbitMQ was not really ready: one more `up` fixes it (README).
$COMPOSE up -d --wait || { echo "up failed; retrying once (RabbitMQ needs about 70 s after a create)" >&2; $COMPOSE up -d --wait || exit 1; }
wait_ready || exit 1

BLOOM_E2E_URL=http://127.0.0.1:8088 dotnet test src/E2E/Bloom.E2E.Tests "$@"
exit $?
