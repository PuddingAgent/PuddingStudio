#!/bin/bash
# Linux x64, root with mount namespaces. No real service manager, node or network.
set -euo pipefail
umask 022
export LC_ALL=C
if [[ ${1-} != --isolated ]]; then
    [[ $EUID == 0 ]] || { echo 'Run in a disposable Linux environment as root' >&2; exit 1; }
    work=$(mktemp -d /tmp/node-systemd.XXXXXXXX)
    trap 'rmdir "$work"' EXIT
    unshare --mount --propagation private bash "$0" --isolated "$work"
    exit
fi
work=$2
[[ $work == /tmp/node-systemd.???????? && -d $work && ! -L $work && -O $work ]]
mount -t tmpfs -o mode=755,size=8m tmpfs "$work"
volume=$work/raid10
parent=$volume/pudding-node
base=$parent/e2e-520
script=$work/systemd.sh
archive=pudding-noded-linux-x64.tar.gz
unit=$work/user/systemd/user/pudding-noded-e2e-520.service
mkdir "$volume" "$work/bin" "$work/system"
install -d -m 700 -o 65534 "$work/user"
as_user=(setpriv --reuid 65534 --regid 65534 --clear-groups env -i
    HOME="$work/user" XDG_CONFIG_HOME="$work/user" PATH="$work/bin:/usr/bin:/bin")
cat >"$work/bin/systemctl" <<'EOF'
#!/bin/bash
if [[ $EUID == 0 ]]; then
    units=$SYSTEM_UNITS
else
    [[ $1 == --user ]] || exit 1
    shift
    units=$XDG_CONFIG_HOME/systemd/user
fi
if [[ $1 == show && -f $units/$2 ]]; then
    echo "$units/$2"
fi
EOF
printf '#!/bin/bash\necho yes\n' >"$work/bin/loginctl"
cat >"$work/bin/pudding-noded" <<'EOF'
#!/bin/bash
set -eu
[[ $EUID == 65534 && $1 == --data-dir ]]
if [[ ${!#} == --enroll-only ]]; then
    read -r input
    [[ $input == fixture ]]
    touch "$2/node.json"
else
    [[ $PWD == "$2" ]]
    echo started
fi
EOF
chmod 755 "$work/bin/"*
tar -czf "$work/$archive" -C "$work/bin" pudding-noded
digest=$(sha256sum "$work/$archive")
sed -e "s|^volume=/raid10$|volume=$volume|" -e "s/__SHA256__/${digest%% *}/" \
    -e "s|^unit_dir=/etc/systemd/system$|unit_dir=$work/system|" \
    "$(dirname "$0")/../Source/PuddingNode.Agent/Distribution/systemd.sh" >"$script"
grep -Fxq "volume=$volume" "$script"
grep -Fxq "unit_dir=$work/system" "$script"
as_root=(env -i PATH="$work/bin:/usr/bin:/bin" SYSTEM_UNITS="$work/system" bash)

count=0
pass() { echo "ok $((++count)) - $*"; }
reject() {
    local reason=$1
    shift
    if "$@" >"$work/result" 2>&1 || ! grep -Fq "$reason" "$work/result"; then
        echo "Expected rejection containing '$reason' from $*" >&2
        cat "$work/result" >&2
        exit 1
    fi
    pass "rejected $reason"
}
prepare() { "${as_user[@]}" bash -s -- --user prepare e2e-520 <"$script"; }
fresh() { mount -t tmpfs -o "size=600m,mode=$1" tmpfs "$volume"; }
start_user() {
    local command
    command=$(sed -n 's/^ExecStart=//p' "$unit")
    [[ $command == *'--user run e2e-520'* ]] || return 1
    # Emulate the unit's WorkingDirectory and systemd's literal %% substitution.
    "${as_user[@]}" bash -c 'cd "$1" && exec bash -c "$2"' _ "$base/data" "${command//%%/%}"
}

reject 'A separate' prepare
fresh 0777
mount -o remount,size=64m "$volume"
reject 'Insufficient free space' prepare
reject 'Run --user as the service user' bash "$script" --user prepare e2e-520

for mode in 0777 1777; do
    fresh "$mode"
    reject 'without group/other write' bash "$script" prepare e2e-520
    [[ ! -e $parent ]]
    prepare 2>"$work/warnings"
    if [[ $mode == 0777 ]]; then
        grep -Fq 'no sticky bit' "$work/warnings"
    else
        [[ ! -s $work/warnings ]]
    fi
    [[ $(stat -c %u:%a "$parent") == 65534:700 && $(stat -c %u:%a "$base") == 65534:700 ]]
    [[ $(stat -c %u:%a "$volume") == 0:${mode#0} ]]
    pass "$mode user prepare creates private directories"
    reject 'File exists' prepare
    "${as_user[@]}" cp "$script" "$work/$archive" "$base/"
    "${as_user[@]}" bash "$base/systemd.sh" --user install e2e-520 <<<fixture
    [[ -f $unit && -f $base/data/node.json ]]
    pass "$mode user install"
    reject 'without group/other write' "${as_root[@]}" "$script" uninstall e2e-520
    [[ -f $unit && -f $base/data/node.json ]]
    grep -Fxq "WorkingDirectory=$base/data" "$unit"
    systemd-analyze verify --man=no "$unit"
    start_user
    grep -Fxq started "$base/data/service.log"
    pass "$mode unit syntax and user start"
    chmod 775 "$parent"
    reject 'without group/other write' start_user
    chmod 700 "$parent"
    chmod 755 "$base"
    if start_user; then echo 'Started in a non-private instance' >&2; exit 1; fi
    chmod 700 "$base"
    pass "$mode refused start after instance permissions changed"
    if [[ $mode == 0777 ]]; then
        mv "$parent" "$volume/saved"
        install -d -o 65533 -m 755 "$parent"
        reject 'Expected directory' "${as_user[@]}" bash "$script" --user uninstall e2e-520
        [[ -f $unit && -f $volume/saved/e2e-520/data/node.json ]]
        rmdir "$parent"
        mv "$volume/saved" "$parent"
        pass 'foreign replacement did not remove unit or identity'
    fi
    "${as_user[@]}" bash "$base/systemd.sh" --user uninstall e2e-520
    [[ ! -e $unit && ! -e $base/data/node.json && ! -e $base/bin && -d $base/data ]]
    pass "$mode user uninstall retains data"
done

fresh 0777
chown 65534 "$volume"
reject 'uid 0' prepare
fresh 0775
reject 'without group/other write' prepare
fresh 0777
ln -s "$work/user" "$parent"
reject 'Expected directory' prepare
[[ ! -e $work/user/e2e-520 ]]
fresh 0777
ln -s "$work/missing" "$parent"
reject 'Expected directory' prepare
fresh 0777
install -d -o 65533 -m 755 "$parent"
reject 'Expected directory' prepare
chown 65534 "$parent"
chmod 775 "$parent"
reject 'without group/other write' prepare
chmod 755 "$parent"
prepare
[[ $(stat -c %u:%a "$base") == 65534:700 ]]
pass 'existing user-owned 0755 parent'
chmod 755 "$base"
reject '0700' "${as_user[@]}" bash "$script" --user install e2e-520
chown 65533 "$base"
chmod 700 "$base"
reject 'Expected directory' "${as_user[@]}" bash "$script" --user uninstall e2e-520
fresh 1777
install -d -o 65534 -m 700 "$parent"
ln -s "$work/user" "$base"
reject 'Expected directory' "${as_user[@]}" bash "$script" --user install e2e-520
fresh 1777
mkdir -m 755 "$parent"
install -d -o 65534 -m 700 "$base"
"${as_user[@]}" cp "$script" "$work/$archive" "$base/"
"${as_user[@]}" bash "$base/systemd.sh" --user install e2e-520 <<<fixture
start_user
"${as_user[@]}" bash "$base/systemd.sh" --user uninstall e2e-520
pass 'administrator-provisioned private instance under root parent'

fresh 0755
reject 'Have the administrator' prepare
"${as_root[@]}" "$script" prepare system-node
system_base=$parent/system-node
[[ $(stat -c %u:%a "$system_base") == 0:755 ]]
pass 'system prepare on private mount'
cp "$script" "$work/$archive" "$system_base/"
"${as_root[@]}" "$system_base/systemd.sh" install system-node nobody <<<fixture
system_unit=$work/system/pudding-noded-system-node.service
grep -Fxq "ExecStart=/bin/bash $system_base/systemd.sh run system-node" "$system_unit"
reject 'Refusing to run a node as root' bash "$system_base/systemd.sh" run system-node
"${as_user[@]}" bash "$system_base/systemd.sh" run system-node
grep -Fxq started "$system_base/data/service.log"
"${as_root[@]}" "$system_base/systemd.sh" uninstall system-node
[[ ! -e $system_unit && ! -e $system_base/data/node.json && -d $system_base/data ]]
pass 'system install, unprivileged run and uninstall on private mount'
reject 'Have the administrator' prepare
chown 65534 "$parent"
reject 'uid 0' bash "$script" prepare second-node
prepare
[[ $(stat -c %u:%a "$base") == 65534:700 ]]
pass 'user prepare on private mount'
"${as_user[@]}" cp "$script" "$work/$archive" "$base/"
"${as_user[@]}" bash "$base/systemd.sh" --user install e2e-520 <<<fixture
start_user
grep -Fxq started "$base/data/service.log"
"${as_user[@]}" bash "$base/systemd.sh" --user uninstall e2e-520
pass 'user install, run and uninstall on private mount'
echo "Passed $count checks."
