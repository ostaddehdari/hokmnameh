#!/usr/bin/env bash
# Suitable for cron/systemd timer; delivers a redacted alert on failure.
set -euo pipefail
BASE="${BASE:-http://127.0.0.1:5080/hokmnameh}"
ENVIRONMENT="${HOKM_ENVIRONMENT:-unknown}"
[[ "$ENVIRONMENT" =~ ^[a-z0-9_-]{1,32}$ ]] || { echo 'Invalid HOKM_ENVIRONMENT' >&2; exit 2; }

probe() {
  local result
  result="$(curl --disable --fail --silent --max-time 5 --globoff --proto '=http,https' \
    --output /dev/null --write-out '%{http_code}' "$1" 2>/dev/null)" &&
    [[ "$result" =~ ^2[0-9]{2}$ ]]
}

check='api-liveness'
status='failed'
if probe "$BASE/health/live"; then
  check='database-readiness'
  if probe "$BASE/health/ready"; then
    exit 0
  fi
fi

webhook="${HOKM_ALERT_WEBHOOK_URL:-}"
[ -n "$webhook" ] || { echo "HOKMNAMEH_ALERT_UNDELIVERED check=$check reason=receiver-missing" >&2; exit 2; }
if [[ "$webhook" =~ [[:space:][:cntrl:]] || "$webhook" == *\"* || "$webhook" == *\\* ]]; then
  echo "HOKMNAMEH_ALERT_UNDELIVERED check=$check reason=receiver-policy" >&2
  exit 2
fi
protocol='=https'
receiver_options=()
if [[ "$ENVIRONMENT" == ci && "$webhook" =~ ^http://127\.0\.0\.1:[0-9]{1,5}/ ]]; then
  protocol='=http'
  receiver_options=(--noproxy '*')
elif [[ "$webhook" != https://* ]]; then
  echo "HOKMNAMEH_ALERT_UNDELIVERED check=$check reason=receiver-policy" >&2
  exit 2
fi
occurred_at="$(date -u +%FT%TZ)"
payload="$(printf '{\"service\":\"hokmnameh-api\",\"environment\":\"%s\",\"check\":\"%s\",\"status\":\"%s\",\"occurred_at\":\"%s\"}' "$ENVIRONMENT" "$check" "$status" "$occurred_at")"
# Read the receiver URL from stdin rather than exposing it in curl's argv.
# Forbid config metacharacters above and never print curl's diagnostic text.
if code="$(printf 'url = "%s"\n' "$webhook" | curl --disable --config - --fail --silent --max-time 5 --globoff \
    --proto "$protocol" "${receiver_options[@]}" -H 'Content-Type: application/json' --data "$payload" \
    --output /dev/null --write-out '%{http_code}' 2>/dev/null)" && [[ "$code" =~ ^2[0-9]{2}$ ]]; then
  echo "HOKMNAMEH_ALERT_DELIVERED check=$check environment=$ENVIRONMENT" >&2
  exit 1
fi
echo "HOKMNAMEH_ALERT_UNDELIVERED check=$check reason=delivery-failed" >&2
exit 2
