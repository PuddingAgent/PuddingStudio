#!/bin/sh
# Rendered by Bundle.ps1. Install only for the current user.
set -eu
umask 077
token='' data='' uninstall=no
while [ "$#" -gt 0 ]; do
    case "$1" in
        --data-dir) data=$2; shift 2 ;;
        --token) token=$2; shift 2 ;;
        --uninstall) uninstall=yes; shift ;;
        *) echo "Expected --token KEY or --uninstall, optionally --data-dir DIR." >&2; exit 2 ;;
    esac
done
test "$(uname -sm)" = 'Linux x86_64'
if [ -n "$data" ]; then data=$(realpath -m -- "$data"); fi
key=$(printf '%s' "$data" | sha256sum | cut -c1-16)
base="$HOME/.local/share/pudding-noded/$key"
units="$HOME/.config/systemd/user"
if [ "$uninstall" = yes ]; then
    service=$(cat "$base/service")
    printf '%s\n' "$service" | grep -Eq '^pudding-noded-[0-9a-f]{16}$'
    systemctl --user disable --now "$service.service"
    rm -f -- "$units/$service.service"
    systemctl --user daemon-reload
    root=$(cat "$base/data-dir")
    test -n "$root" && test "$root" != /
    rm -f -- "$root/node.json"
    rm -rf -- "$base"
    echo "Removed $service. Workspaces and receipts retained at $root."
    exit 0
fi
test -n "$token" || { echo "Missing --token" >&2; exit 2; }
systemctl --user show-environment >/dev/null
test ! -e "$base" || { echo "Instance already installed. Use --data-dir for an additional node." >&2; exit 1; }
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
curl --proto '=https' --proto-redir '=https' -fsSL '__ORIGIN__/node/pudding-noded-linux-x64.tar.gz' -o "$tmp/package"
printf '%s  %s\n' '__SHA256__' "$tmp/package" | sha256sum -c -
mkdir "$tmp/bin"
tar -xzf "$tmp/package" -C "$tmp/bin"
chmod 700 "$tmp/bin/pudding-noded"
if [ -n "$data" ]; then set -- --data-dir "$data"; else set --; fi
"$tmp/bin/pudding-noded" --instance "$@" > "$tmp/info"
root=$(sed -n 1p "$tmp/info")
service=$(sed -n 2p "$tmp/info")
printf '%s\n' "$service" | grep -Eq '^pudding-noded-[0-9a-f]{16}$'
case "$base$root" in *[!a-zA-Z0-9_./-]*) echo "Unsupported service path" >&2; exit 2 ;; esac
test ! -e "$units/$service.service"
mkdir -p "$units" "$(dirname "$base")"
mkdir "$base"
if ! printf '%s\n' "$token" | "$tmp/bin/pudding-noded" --data-dir "$root" --endpoint '__ENDPOINT__' --transport '__TRANSPORT__' --token-stdin --enroll-only; then
    rmdir "$base"
    exit 1
fi
unset token
mv "$tmp/bin" "$base/bin"
printf '%s\n' "$service" > "$base/service"
printf '%s\n' "$root" > "$base/data-dir"
cat > "$units/$service.service" <<UNIT
[Unit]
Description=Pudding worker $service
After=network-online.target
[Service]
ExecStart=$base/bin/pudding-noded --data-dir $root
Restart=on-failure
RestartSec=10
KillMode=control-group
Delegate=yes
UMask=0077
[Install]
WantedBy=default.target
UNIT
systemctl --user daemon-reload
systemctl --user enable --now "$service.service"
echo "Installed $service at $root"
