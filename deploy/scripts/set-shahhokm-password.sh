#!/usr/bin/env bash
# Run on the server as the owner of the existing, protected .env.
# Never use bash -x or redirect this command to a shared log.
set +x
set -euo pipefail
umask 077
cd "$(dirname "$0")/../.."
[[ -f .env && ! -L .env ]] || { echo 'Expected existing regular .env' >&2; exit 1; }
[[ "$(stat -c '%u' .env)" == "$(id -u)" ]] || { echo 'Run as .env owner' >&2; exit 1; }
[[ "$(stat -c '%a' .env)" == 600 ]] || { echo '.env must be mode 0600' >&2; exit 1; }
command -v openssl >/dev/null
password="$(openssl rand -hex 32)"
[[ "$password" =~ ^[0-9a-f]{64}$ ]]
digest="$(printf '%s' "$password" | openssl dgst -sha256 -r | awk '{print $1}')"
[[ "$digest" =~ ^[0-9a-f]{64}$ ]]
tmp="$(mktemp .env.shahhokm.XXXXXX)"
trap 'rm -f -- "$tmp"' EXIT
# Replace only these two keys, including existing duplicates.
awk '!/^[[:space:]]*(export[[:space:]]+)?HOKM_SHAHHOKM_(USERNAME|PASSWORD_SHA256)[[:space:]]*=/' .env > "$tmp"
printf '\nHOKM_SHAHHOKM_USERNAME=dastan\nHOKM_SHAHHOKM_PASSWORD_SHA256=%s\n' "$digest" >> "$tmp"
chmod 600 "$tmp"
mv -f -- "$tmp" .env
printf 'Username: dastan\nPassword (save privately): %s\n' "$password"
printf 'Activate with the updated API deployment; restarting the API invalidates its in-memory admin sessions.\n'
unset password digest
