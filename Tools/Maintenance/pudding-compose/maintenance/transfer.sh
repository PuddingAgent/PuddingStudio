#!/usr/bin/env bash
# Local administrator helper for the PuddingStudio Docker Compose deployment.
set -euo pipefail
umask 077
cd -- "$(dirname -- "$0")/.."
if [[ $# -lt 2 || ! $1 =~ ^(export|preview|import|verify)$ || ! $2 =~ ^[A-Za-z0-9_-]+\.pcfg$ ]]; then
  echo "Usage: bash maintenance/transfer.sh export|preview|import|verify NAME.pcfg [options]" >&2
  exit 2
fi
action=$1
name=$2
shift 2
[[ $EUID == 0 && -f compose.yaml && -d state && ! -L state && -d backups && ! -L backups ]]
exec 9>maintenance/reset.lock
flock -n 9 || { echo 'Reset or transfer in progress' >&2; exit 1; }
tool="$PWD/maintenance/config-transfer"
creds=/run/credentials/pudding-credentials.service
test -s "$tool/PuddingConfigTransfer.dll"
test -s "$creds/pudding.key"
container=$(docker compose ps -q core)
image=$(docker inspect "$container" --format '{{.Image}}')
agent=${PUDDING_AGENT_DIR:-}
if [[ -z "$agent" ]]; then
  refs=(state/data/workspaces/default/agents/*)
  if [[ ${#refs[@]} -ne 1 || ! -d ${refs[0]} ]]; then
    echo 'Set PUDDING_AGENT_DIR to the destination agent directory name.' >&2
    exit 2
  fi
  agent=$(basename -- "${refs[0]}")
fi
[[ "$agent" != */* && "$agent" != . && "$agent" != .. && -s "state/data/agents/$agent/manifest.json" ]]
[[ ! -L maintenance/packages ]]
install -d -m 0700 maintenance/packages
file="$PWD/maintenance/packages/$name"
stage=$(mktemp -d "$PWD/maintenance/transport-XXXXXXXX")
trap 'rm -f -- "$stage/package.pcfg"; rmdir -- "$stage"' EXIT
chown 995:995 "$stage"
if [[ "$action" = export ]]; then
  [[ ! -e "$file" && ! -L "$file" ]]
else
  [[ -s "$file" && ! -L "$file" ]]
  install -m 0400 -o 995 -g 995 "$file" "$stage/package.pcfg"
fi
if [[ -t 0 ]]; then
  read -rs -p 'Transfer password (16+ characters): ' pass
  echo >&2
else
  IFS= read -r pass
  pass=${pass%$'\r'}
fi
[[ ${#pass} -ge 16 ]] || { echo "Password too short." >&2; exit 2; }
transfer(){
  local access=ro
  if [[ $1 = import ]]; then access=rw; fi
  printf '%s\n' "$pass" | docker run --rm -i --network none --user 995:995 --read-only \
    --cap-drop=ALL --security-opt no-new-privileges --tmpfs /tmp:rw,nosuid,nodev,mode=1777 \
    --env HOME=/tmp --env "CREDENTIALS_DIRECTORY=$creds" -v "$creds:$creds:ro" \
    -v "$tool:/transfer:ro" -v "$stage:/transport:rw" -v "$PWD/state:/var/lib/puddingstudio:$access" \
    --entrypoint dotnet "$image" /transfer/PuddingConfigTransfer.dll "$1" \
    /var/lib/puddingstudio/data "$agent" /transport/package.pcfg "${@:2}"
}
if [[ $action != import ]]; then
  transfer "$action" "$@"
  if [[ $action = export ]]; then
    install -m 0600 "$stage/package.pcfg" "$file"
    echo "Saved maintenance/packages/$name"
  fi
  exit 0
fi
transfer preview "$@"
backup=$(mktemp -d "$PWD/backups/transfer-XXXXXXXX")
echo "Cold backup: $backup/previous"
docker compose stop --timeout 45 core
if ! cp -a state "$backup/previous"; then
  docker compose start core
  exit 1
fi
if transfer import "$@" && docker compose up -d --no-build --wait --wait-timeout 100 core; then
  exit 0
fi
echo "Import failed, restoring previous state." >&2
docker compose stop --timeout 45 core
mv -T state "$backup/failed"
cp -a "$backup/previous" state
docker compose up -d --no-build --force-recreate --wait --wait-timeout 100 core
exit 1
