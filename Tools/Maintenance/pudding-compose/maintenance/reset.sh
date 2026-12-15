#!/usr/bin/env bash
# Restore the clean, initialized snapshot. Preserve the previous state for recovery.
set -euo pipefail
umask 077
cd -- "$(dirname -- "$0")/.."
if [[ $# != 1 || $1 != --confirm ]]; then
  echo "Usage: bash maintenance/reset.sh --confirm" >&2
  echo "This restores the initial admin password and replaces active data. The current state is backed up." >&2
  exit 2
fi
[[ $EUID == 0 && -f compose.yaml && -d state && ! -L state && -d backups && ! -L backups ]]
exec 9>maintenance/reset.lock
flock -n 9 || { echo "Reset already in progress" >&2; exit 1; }
[[ -d backups/initialized && ! -L backups/initialized ]]
test -s backups/initialized/data/secrets/keyvault.master
test -s backups/initialized/data/secrets/bootstrap.credentials.enc
test -s /run/credentials/pudding-credentials.service/pudding.key
docker compose config --quiet
snapshot=$(mktemp -d "backups/reset-$(date -u +%Y%m%dT%H%M%SZ)-XXXXXXXX")
cp -a backups/initialized "$snapshot/next"
docker compose stop --timeout 45 core
echo "Previous data: $snapshot/previous"
mv -T state "$snapshot/previous"
if mv -T "$snapshot/next" state && docker compose up -d --force-recreate --no-build --wait --wait-timeout 100 core; then
  echo "Reset complete. Change the initial password before using the public login."
  exit 0
fi
echo "Reset failed. Restoring previous data." >&2
docker compose stop --timeout 45 core
if [[ -d state ]]; then mv -T state "$snapshot/failed"; fi
mv -T "$snapshot/previous" state
docker compose up -d --force-recreate --no-build --wait --wait-timeout 100 core
exit 1
