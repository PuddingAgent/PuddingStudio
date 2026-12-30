#!/bin/bash
# Offline system or user service, rendered by Bundle.ps1.
set -euo pipefail
umask 077
die() { echo "$*" >&2; exit 1; }
user_mode=false
if [[ ${1-} == --user ]]; then user_mode=true; shift; fi
[[ $# -ge 2 && $2 =~ ^[a-z][a-z0-9-]{0,30}$ ]] ||
    die 'Usage: systemd.sh [--user] prepare|install|uninstall INSTANCE [SERVICE_USER]'
action=$1
name=$2
volume=/raid10
parent=$volume/pudding-node
base=$parent/$name
data=$base/data
unit=pudding-noded-$name.service
unit_dir=/etc/systemd/system
target=multi-user.target
ctl=(systemctl)
archive=pudding-noded-linux-x64.tar.gz
marker="# Pudding node at $base"

check_disk() {
    df -Pk / "$volume" || die "Cannot inspect $volume"
    mountpoint -q "$volume" && [[ $(stat -c %d "$volume") != "$(stat -c %d /)" ]] ||
        die "A separate $volume mount is required"
    [[ $(df -Pk "$volume" | awk 'END {print $4}') -ge $1 ]] || die "Insufficient free space on $volume"
}

[[ $(uname -sm) == 'Linux x86_64' ]] || die 'Requires Linux x64'
if [[ $action == run ]]; then
    [[ $EUID != 0 ]] || die 'Refusing to run a node as root'
elif $user_mode; then
    [[ $EUID != 0 && $# == 2 ]] || die 'Run --user as the service user without a SERVICE_USER argument'
    unit_dir=${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user
    [[ $unit_dir == /* ]] || die 'Expected an absolute user configuration directory'
    target=default.target
    ctl+=(--user)
else
    [[ $EUID == 0 ]] || die 'Requires root or explicit --user'
fi
file=$unit_dir/$unit
case $action in
    run) check_disk 131072 ;;
    uninstall) check_disk 0 ;;
    *) check_disk 524288 ;;
esac

check_owner() {
    [[ -d $1 && ! -L $1 && $(stat -c %u "$1") == "$2" && $((8#$(stat -c %a "$1") & 0022)) == 0 ]] ||
        die "Expected directory owned by uid $2 without group/other write permission: ${3:-$1}"
}

# Only unprivileged services may use a shared mount. Never change its permissions.
shared=false
if $user_mode && [[ -d $volume && ! -L $volume ]]; then
    case $(stat -c %u:%a "$volume") in
        0:1777) shared=true ;;
        0:777)
            shared=true
            echo "Warning: $volume has no sticky bit. Only use it if all writers are trusted to rename $parent." >&2 ;;
    esac
fi
$shared || check_owner "$volume" 0
if [[ $action == prepare && ! -e $parent && ! -L $parent ]]; then
    if $user_mode; then
        $shared || die "Have the administrator provision $parent or $base for this account"
        mkdir -m 700 "$parent"
    else
        mkdir -m 755 "$parent"
    fi
fi

# Pin the checked parent for relative operations, even if its name changes on a 0777 volume.
[[ -d $parent && ! -L $parent ]] || die "Expected directory (not a link): $parent"
cd -P "$parent"
[[ $PWD == "$parent" ]] || die "Unexpected parent path: $parent"
parent_uid=0
if $user_mode && [[ -O . ]]; then parent_uid=$EUID; fi
check_owner . "$parent_uid" "$parent"
instance_uid=0
if $user_mode; then instance_uid=$EUID; fi
if [[ $action == prepare ]]; then
    [[ -w . ]] || die "Have the administrator provision $base for this account with mode 0700"
    if $user_mode; then mkdir -m 700 "$name"; else mkdir -m 755 "$name"; fi
fi
check_owner "$name" "$instance_uid" "$base"
cd -P "./$name"
[[ $PWD == "$base" && . -ef $base ]] || die "Unexpected instance path: $base"
if $shared && [[ $(stat -c %a .) != 700 ]]; then die "Expected mode 0700 on shared volume: $base"; fi

if [[ $action == prepare ]]; then
    echo "Upload systemd.sh and the Linux archive to $base"
    exit 0
fi
if [[ $action == run ]]; then
    [[ -d data && ! -L data ]] || die 'Unexpected data path'
    cd ./data
    log=service.log
    if [[ -f $log && $(stat -c %s "$log") -ge 1048576 ]]; then mv -fT "$log" "$log.1"; fi
    exec ../bin/pudding-noded --data-dir "$data" >>"$log" 2>&1
fi
if [[ $action == uninstall ]]; then
    [[ -f $file && ! -L $file && $(head -n1 "$file") == "$marker" ]] || die 'Unrecognized service'
    [[ -d data && ! -L data ]] || die 'Unexpected data path'
    "${ctl[@]}" disable --now "$unit"
    rm -- "$file"
    "${ctl[@]}" daemon-reload
    rm -f -- data/node.json "$archive" systemd.sh
    rm -rf --one-file-system -- bin
    echo "Removed $unit. Retained workspaces, logs and receipts at $data. Revoke the node in Studio."
    exit 0
fi

[[ $action == install ]] || die 'Unknown action'
drop=()
if $user_mode; then
    uid=$EUID
    gid=$(id -g)
    [[ $(loginctl show-user "$uid" -p Linger --value) == yes ]] || die 'Enable linger for this account before installing'
    mkdir -p "$unit_dir"
else
    [[ $# == 3 && $3 =~ ^[a-z_][a-z0-9_-]*$ ]] || die 'Specify a dedicated service account'
    account=$3
    uid=$(id -u "$account")
    gid=$(id -g "$account")
    drop=(--reuid "$uid" --regid "$gid" --clear-groups)
fi
[[ $uid != 0 && $gid != 0 ]] || die 'Refusing a privileged service account'
[[ ! -e $file && ! -L $file && ! -e bin && ! -e data/node.json ]] || die 'Instance already installed'
fragment=$("${ctl[@]}" show "$unit" -p FragmentPath --value)
[[ -z $fragment ]] || die 'Service name already in use'
[[ -f systemd.sh && ! -L systemd.sh && $0 -ef systemd.sh ]] || die 'Run the staged installer'
[[ -f $archive && ! -L $archive ]] || die 'Missing package'
printf '%s  %s\n' '__SHA256__' "$archive" | sha256sum -c -
chmod 755 systemd.sh
for dir in data tmp bundle; do
    [[ ! -L $dir ]] || die "Unexpected link: $dir"
    install -d -m 700 -o "$uid" -g "$gid" "$dir"
done
export TMPDIR=$base/tmp TMP=$base/tmp TEMP=$base/tmp DOTNET_BUNDLE_EXTRACT_BASE_DIR=$base/bundle
mkdir -m 755 bin
staged_unit=
enable_started=false
rollback() {
    if [[ -n $staged_unit ]]; then rm -f -- "$staged_unit"; fi
    if [[ -f $file && $(head -n1 "$file") == "$marker" ]]; then
        if $enable_started; then "${ctl[@]}" disable --now "$unit" || true; fi
        rm -f -- "$file"
        "${ctl[@]}" daemon-reload
    fi
    rm -rf --one-file-system -- bin
    if [[ -e data/node.json ]]; then echo 'Enrollment succeeded. Revoke this identity before retrying.' >&2; fi
}
trap rollback EXIT
tar --no-same-owner -xzf "$archive" -C bin
chmod -R a+rX bin
chmod 755 bin/pudding-noded
if $shared; then
    # From WorkingDirectory, check the instance before reading any script on the shared mount.
    # systemd expands %% to a literal percent for stat.
    guard='[[ -O . && -O .. && -O ../systemd.sh && ! -L ../systemd.sh ]] && stat -c %%a .. | grep -qx 700'
    start="/bin/bash -c '$guard && exec /bin/bash ../systemd.sh --user run $name'"
elif $user_mode; then
    start="/bin/bash $base/systemd.sh --user run $name"
else
    start="/bin/bash $base/systemd.sh run $name"
fi
# Stage the small boot unit first. ENOSPC must not leave a partial service or consume a pairing code.
staged_unit=$(mktemp "$unit_dir/.pudding-noded-XXXXXXXX")
{
    cat <<UNIT
$marker
[Unit]
Description=Pudding node $name
UNIT
    if ! $user_mode; then
        cat <<UNIT
RequiresMountsFor=$base
After=network-online.target
Wants=network-online.target
UNIT
    fi
    cat <<UNIT

[Service]
Type=exec
WorkingDirectory=$data
Environment=HOME=$data TMPDIR=$TMPDIR TMP=$TMP TEMP=$TEMP
Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=$DOTNET_BUNDLE_EXTRACT_BASE_DIR
ExecStart=$start
Restart=on-failure
RestartSec=10
KillMode=control-group
Delegate=yes
UMask=0077
NoNewPrivileges=yes
StandardOutput=null
StandardError=null
UNIT
    if ! $user_mode; then
        cat <<UNIT
User=$account
Group=$gid
ProtectSystem=strict
ProtectHome=yes
ReadWritePaths=$data $TMPDIR $base/bundle
BindPaths=$TMPDIR:/tmp $TMPDIR:/var/tmp
UNIT
    fi
    printf '\n[Install]\nWantedBy=%s\n' "$target"
} > "$staged_unit"
chmod 644 "$staged_unit"
mv -T -- "$staged_unit" "$file"
staged_unit=
"${ctl[@]}" daemon-reload
[[ $("${ctl[@]}" show "$unit" -p FragmentPath --value) == "$file" ]] || die 'Service manager did not load the staged unit'
enable_started=true
"${ctl[@]}" enable "$unit"
if [[ -t 0 ]]; then
    read -rs -p 'One-time pairing code: ' code
    echo >&2
else
    IFS= read -r code
fi
[[ . -ef $base ]] || die "Instance path changed before enrollment: $base"
printf '%s\n' "$code" | setpriv "${drop[@]}" --no-new-privs \
    env -i HOME="$data" PATH=/usr/bin:/bin TMPDIR="$TMPDIR" TMP="$TMP" TEMP="$TEMP" \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR="$DOTNET_BUNDLE_EXTRACT_BASE_DIR" \
    ./bin/pudding-noded --data-dir "$data" --endpoint '__ENDPOINT__' --transport '__TRANSPORT__' \
    --token-stdin --enroll-only
unset code
trap - EXIT
"${ctl[@]}" start "$unit"
"${ctl[@]}" is-active --quiet "$unit"
echo "Started $unit. Check Online and lastHeartbeat in Studio."
