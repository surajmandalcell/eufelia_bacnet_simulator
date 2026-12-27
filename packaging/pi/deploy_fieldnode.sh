#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 1 || ! $1 =~ ^[a-zA-Z0-9_][a-zA-Z0-9_.-]*@[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]]; then
    echo "Usage: $0 user@pi-host" >&2
    exit 2
fi
target=$1
cd "$(dirname "$0")/../.."
project=src/Eufelia.BacnetSimulator
dotnet publish "$project/Eufelia.BacnetSimulator.csproj" -c Release -r linux-arm64 \
    --self-contained -p:PublishSingleFile=true

upload=$(ssh "$target" 'set -eu
    test "$(uname -m)" = aarch64 && test "$(getconf LONG_BIT)" = 64 || {
        echo "FieldNode needs a 64-bit ARM Linux installation." >&2
        exit 1
    }
    command -v flock >/dev/null
    command -v ip >/dev/null
    command -v ss >/dev/null
    sudo -n true
    mktemp -d /tmp/eufelia_fieldnode_XXXXXXXX')
[[ $upload =~ ^/tmp/eufelia_fieldnode_[a-zA-Z0-9]{8}$ ]]
trap 'ssh -n "$target" "rm -rf -- $upload" || echo "Could not remove the upload directory $upload." >&2' EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
scp "$project/bin/Release/net10.0/linux-arm64/publish/eufelia-fieldnode" "$target:$upload/eufelia-fieldnode"
scp packaging/pi/eufelia-fieldnode.service "$target:$upload/eufelia-fieldnode.service"
ssh "$target" sudo -n bash -s -- "$upload" <<'INSTALL'
set -euo pipefail
upload=$1
service=eufelia-fieldnode.service
binary=/usr/local/bin/eufelia-fieldnode
unit=/etc/systemd/system/$service

exec 9>/run/eufelia_fieldnode_deploy.lock
flock -n 9 || { echo 'Another FieldNode deployment is in progress.' >&2; exit 1; }

wait_for_readiness() {
    local started_pid= waiting_for_address=false
    local attempt state pid substate property value addresses
    for ((attempt=1; attempt<=90; attempt++)); do
        state=$(systemctl show -p MainPID -p SubState "$service") || return 1
        pid= substate=
        while IFS='=' read -r property value; do
            case $property in
                MainPID) pid=$value ;;
                SubState) substate=$value ;;
            esac
        done <<< "$state"
        if [[ $substate != running || ! $pid =~ ^[1-9][0-9]*$ || ( -n $started_pid && $pid != "$started_pid" ) ]]; then
            echo 'FieldNode stopped or restarted before it became ready.' >&2
            return 1
        fi
        started_pid=$pid

        if ss -Hulnp 'sport = :47808' | grep -F "pid=$pid," >/dev/null &&
            ss -Hltnp 'sport = :8425' | grep -F "pid=$pid," >/dev/null &&
            [[ $(systemctl show -p MainPID --value "$service") == "$pid" ]]; then
            return 0
        fi
        addresses=$(ip -4 -o address show up scope global) || return 1
        if [[ -z $addresses ]]; then
            if ! $waiting_for_address; then echo 'Waiting for a LAN IPv4 address.'; fi
            waiting_for_address=true
        else
            waiting_for_address=false
        fi
        if ((attempt < 90)); then sleep 1 || return 1; fi
    done
    if $waiting_for_address; then
        echo 'Timed out waiting for a LAN IPv4 address. Check the Pi network configuration or DHCP server.' >&2
    else
        echo 'FieldNode did not open UDP 47808 and TCP 8425 before the readiness deadline.' >&2
    fi
    return 1
}

bin_stage= unit_stage= was_running=false replacing=false
restart_attempted=false enable_attempted=false committed=false
finish() {
    local result=$? rollback_ok=true enablement_ok=true
    trap '' HUP INT TERM PIPE
    if ! $committed; then
        if $restart_attempted; then
            systemctl stop "$service" || rollback_ok=false
        fi
        if $enable_attempted; then
            systemctl disable "$service" || enablement_ok=false
        fi
        if $replacing; then
            if [[ -e $bin_stage/previous || -L $bin_stage/previous ]]; then
                mv -fT -- "$bin_stage/previous" "$binary" || rollback_ok=false
            else
                rm -f -- "$binary" || rollback_ok=false
            fi
            if [[ -e $unit_stage/previous || -L $unit_stage/previous ]]; then
                mv -fT -- "$unit_stage/previous" "$unit" || rollback_ok=false
            else
                rm -f -- "$unit" || rollback_ok=false
            fi
            if $rollback_ok; then
                echo 'Restored the FieldNode files to their previous state.' >&2
            fi
            systemctl daemon-reload || rollback_ok=false
        fi
        if $rollback_ok && $was_running; then
            # Let the previous release start even if the new one hit systemd's start limit.
            systemctl reset-failed "$service" || true
            if systemctl start "$service" && wait_for_readiness; then
                echo 'The previous FieldNode service is ready.' >&2
            else
                echo 'The previous FieldNode service did not become ready.' >&2
                journalctl -u "$service" -n 12 --no-pager >&2 || true
                result=1
            fi
        fi
        if ! $rollback_ok || ! $enablement_ok; then
            echo "FieldNode rollback failed. Check $binary, $unit and the staging directories $bin_stage and $unit_stage." >&2
            exit 1
        fi
    fi
    if [[ -n $bin_stage ]]; then rm -rf -- "$bin_stage" || result=1; fi
    if [[ -n $unit_stage ]]; then rm -rf -- "$unit_stage" || result=1; fi
    exit "$result"
}
trap finish EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 141' PIPE
trap 'exit 143' TERM

# Prepare both replacements and backups on the destination filesystems before stopping the service.
bin_stage=$(mktemp -d "${binary%/*}/.eufelia_fieldnode_XXXXXXXX")
unit_stage=$(mktemp -d "${unit%/*}/.eufelia_fieldnode_XXXXXXXX")
install -m 755 -- "$upload/eufelia-fieldnode" "$bin_stage/new"
install -m 644 -- "$upload/$service" "$unit_stage/new"
if [[ -e $binary || -L $binary ]]; then cp -aT -- "$binary" "$bin_stage/previous"; fi
if [[ -e $unit || -L $unit ]]; then cp -aT -- "$unit" "$unit_stage/previous"; fi

enabled=$(systemctl is-enabled "$service" 2>/dev/null || true)
case $enabled in
    masked|masked-runtime) echo 'The FieldNode unit is masked. Unmask it before deploying.' >&2; exit 1 ;;
esac
previous_state=$(systemctl is-active "$service") || [[ -n $previous_state ]]
case $previous_state in
    active|activating|reloading)
        was_running=true
        systemctl stop "$service"
        ;;
    deactivating) systemctl stop "$service" ;;
esac

# Rename each file atomically while the service is stopped, and start only after both are in place.
replacing=true
mv -fT -- "$bin_stage/new" "$binary"
mv -fT -- "$unit_stage/new" "$unit"
systemctl daemon-reload
restart_attempted=true
if ! systemctl restart "$service" || ! wait_for_readiness; then
    journalctl -u "$service" -n 12 --no-pager >&2 || true
    exit 1
fi

if [[ $enabled != enabled ]]; then
    enable_attempted=true
    systemctl enable "$service"
fi
committed=true
systemctl show "$service" -p ActiveState -p MemoryCurrent -p MemoryMax || true
exit 0
INSTALL
