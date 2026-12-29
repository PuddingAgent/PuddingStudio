#!/bin/bash
# Offline system service, rendered by Bundle.ps1. Only the unit and its boot link live in /etc.
set -euo pipefail
umask 077
die() { echo "$*" >&2; exit 1; }
[[ $# -ge 2 && $2 =~ ^[a-z][a-z0-9-]{0,30}$ ]] ||
    die 'Usage: systemd.sh prepare|install|uninstall INSTANCE [SERVICE_USER]'
action=$1
name=$2
volume=/raid10
parent=$volume/pudding-node
base=$parent/$name
data=$base/data
unit=pudding-noded-$name.service
file=/etc/systemd/system/$unit
archive=$base/pudding-noded-linux-x64.tar.gz
marker="# Pudding node at $base"

check_disk() {
    df -Pk / "$volume" || die "Cannot inspect $volume"
    mountpoint -q "$volume" && [[ $(stat -c %d "$volume") != "$(stat -c %d /)" ]] ||
        die "A separate $volume mount is required"
    [[ $(df -Pk "$volume" | awk 'END {print $4}') -ge $1 ]] || die "Insufficient free space on $volume"
}

# Recheck on every start, including after a reboot. Never redirect output into a missing mount.
if [[ $action == run ]]; then
    check_disk 131072
    [[ $EUID != 0 ]] || die 'Refusing to run a node as root'
    log=$data/service.log
    if [[ -f $log && $(stat -c %s "$log") -ge 1048576 ]]; then mv -fT "$log" "$log.1"; fi
    exec "$base/bin/pudding-noded" --data-dir "$data" >>"$log" 2>&1
fi

[[ $EUID == 0 && $(uname -sm) == 'Linux x86_64' ]] || die 'Requires root on Linux x64'
if [[ $action == uninstall ]]; then check_disk 0; else check_disk 524288; fi
# Refuse to trust a redirected path or a service location writable by the worker.
check_owner() {
    [[ -d $1 && ! -L $1 && $(stat -c %u "$1") == 0 && $((8#$(stat -c %a "$1") & 0022)) == 0 ]] ||
        die "Expected a root-owned directory without group/other write permission: $1"
}
check_owner "$volume"
if [[ $action == prepare ]]; then
    if [[ ! -e $parent ]]; then mkdir -m 755 "$parent"; fi
    check_owner "$parent"
    mkdir -m 755 "$base"
    echo "Upload systemd.sh and the Linux archive to $base"
    exit 0
fi
check_owner "$parent"
check_owner "$base"
cd "$base"
if [[ $action == uninstall ]]; then
    [[ -f $file && ! -L $file && $(head -n1 "$file") == "$marker" ]] || die 'Unrecognized service'
    [[ -d $data && ! -L $data ]] || die 'Unexpected data path'
    systemctl disable --now "$unit"
    rm -- "$file"
    systemctl daemon-reload
    rm -f -- "$data/node.json" "$archive" "$base/systemd.sh"
    rm -rf --one-file-system -- "$base/bin"
    echo "Removed $unit. Retained workspaces, logs and receipts at $data. Revoke the node in Studio."
    exit 0
fi

[[ $action == install && $# == 3 && $3 =~ ^[a-z_][a-z0-9_-]*$ ]] || die 'Specify a dedicated service account'
account=$3
uid=$(id -u "$account")
gid=$(id -g "$account")
[[ $uid != 0 && $gid != 0 ]] || die 'Refusing a privileged service account'
[[ ! -e $file && ! -L $file && ! -e bin && ! -e data/node.json ]] || die 'Instance already installed'
[[ -z $(systemctl show "$unit" -p FragmentPath --value) ]] || die 'Service name already in use'
[[ -f systemd.sh && ! -L systemd.sh && $0 -ef systemd.sh ]] || die 'Run the staged installer'
[[ -f $archive && ! -L $archive ]] || die 'Missing package'
printf '%s  %s\n' '__SHA256__' "$archive" | sha256sum -c -
chmod 755 systemd.sh
for dir in data tmp bundle; do
    [[ ! -L $dir ]] || die "Unexpected link: $dir"
    install -d -m 700 -o "$uid" -g "$gid" "$base/$dir"
done
export TMPDIR=$base/tmp TMP=$base/tmp TEMP=$base/tmp DOTNET_BUNDLE_EXTRACT_BASE_DIR=$base/bundle
mkdir -m 755 bin
staged_unit=
rollback() {
    if [[ -n $staged_unit ]]; then rm -f -- "$staged_unit"; fi
    if [[ -f $file && $(head -n1 "$file") == "$marker" ]]; then
        systemctl disable --now "$unit" || true
        rm -f -- "$file"
        systemctl daemon-reload
    fi
    rm -rf --one-file-system -- "$base/bin"
    if [[ -e $data/node.json ]]; then echo 'Enrollment succeeded. Revoke this identity before retrying.' >&2; fi
}
trap rollback EXIT
tar --no-same-owner -xzf "$archive" -C bin
chmod -R a+rX bin
chmod 755 bin/pudding-noded
# Stage the small boot unit first. ENOSPC must not leave a partial service or consume a pairing code.
staged_unit=$(mktemp /etc/systemd/system/.pudding-noded-XXXXXXXX)
cat > "$staged_unit" <<UNIT
$marker
[Unit]
Description=Pudding node $name
RequiresMountsFor=$base
After=network-online.target
Wants=network-online.target

[Service]
Type=exec
User=$account
Group=$gid
WorkingDirectory=$data
Environment=HOME=$data TMPDIR=$TMPDIR TMP=$TMP TEMP=$TEMP
Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=$DOTNET_BUNDLE_EXTRACT_BASE_DIR
ExecStart=/bin/bash $base/systemd.sh run $name
Restart=on-failure
RestartSec=10
KillMode=control-group
UMask=0077
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
ReadWritePaths=$data $TMPDIR $base/bundle
BindPaths=$TMPDIR:/tmp $TMPDIR:/var/tmp
StandardOutput=null
StandardError=null

[Install]
WantedBy=multi-user.target
UNIT
chmod 644 "$staged_unit"
mv -T -- "$staged_unit" "$file"
staged_unit=
systemctl daemon-reload
systemctl enable "$unit"
if [[ -t 0 ]]; then
    read -rs -p 'One-time pairing code: ' code
    echo >&2
else
    IFS= read -r code
fi
printf '%s\n' "$code" | setpriv --reuid "$uid" --regid "$gid" --clear-groups --no-new-privs \
    env -i HOME="$data" PATH=/usr/bin:/bin TMPDIR="$TMPDIR" TMP="$TMP" TEMP="$TEMP" \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR="$DOTNET_BUNDLE_EXTRACT_BASE_DIR" \
    "$base/bin/pudding-noded" --data-dir "$data" --endpoint '__ENDPOINT__' --transport '__TRANSPORT__' \
    --token-stdin --enroll-only
unset code
trap - EXIT
systemctl start "$unit"
systemctl is-active --quiet "$unit"
echo "Started $unit. Check Online and lastHeartbeat in Studio."
