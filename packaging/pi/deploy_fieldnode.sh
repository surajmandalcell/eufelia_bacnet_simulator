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

binary=$(ssh "$target" 'set -eu
    test "$(uname -m)" = aarch64 && test "$(getconf LONG_BIT)" = 64 || {
        echo "FieldNode needs a 64-bit ARM Linux installation." >&2
        exit 1
    }
    command -v ss >/dev/null
    sudo -n true
    mktemp /tmp/eufelia_fieldnode_XXXXXXXX')
[[ $binary =~ ^/tmp/eufelia_fieldnode_[a-zA-Z0-9]{8}$ ]]
trap 'ssh "$target" "unlink $binary"' EXIT
unit=$(ssh "$target" 'mktemp /tmp/eufelia_service_XXXXXXXX')
[[ $unit =~ ^/tmp/eufelia_service_[a-zA-Z0-9]{8}$ ]]
trap 'ssh "$target" "unlink $binary && unlink $unit"' EXIT
scp "$project/bin/Release/net10.0/linux-arm64/publish/eufelia-fieldnode" "$target:$binary"
scp packaging/pi/eufelia-fieldnode.service "$target:$unit"
ssh "$target" sh -s -- "$binary" "$unit" <<'INSTALL'
set -eu
sudo -n install -m 755 "$1" /usr/local/bin/eufelia-fieldnode
sudo -n install -m 644 "$2" /etc/systemd/system/eufelia-fieldnode.service
sudo -n systemctl daemon-reload
sudo -n systemctl enable eufelia-fieldnode.service
sudo -n systemctl restart eufelia-fieldnode.service
for attempt in 1 2 3 4 5 6 7 8 9 10; do
    sleep 1
    pid=$(systemctl show -p MainPID --value eufelia-fieldnode.service)
    if [ "$pid" -gt 0 ] && sudo -n ss -ulnp 'sport = :47808' | grep -F "pid=$pid," &&
        sudo -n ss -ltnp 'sport = :8425' | grep -F "pid=$pid,"; then
        systemctl show eufelia-fieldnode.service -p ActiveState -p MemoryCurrent -p MemoryMax
        exit 0
    fi
done
sudo -n journalctl -u eufelia-fieldnode.service -n 12 --no-pager
echo "Check DHCP and service logs. Still waiting for UDP 47808 and TCP 8425." >&2
exit 1
INSTALL
