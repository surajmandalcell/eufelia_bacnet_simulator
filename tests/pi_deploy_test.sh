#!/usr/bin/env bash
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)
deploy=${1:-$repo/packaging/pi/deploy_fieldnode.sh}
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/stubs"
cat > "$scratch/stubs/stub" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail

case ${0##*/} in
    dotnet)
        publish=src/Eufelia.BacnetSimulator/bin/Release/net10.0/linux-arm64/publish
        mkdir -p "$publish"
        echo 'new executable' > "$publish/eufelia-fieldnode"
        ;;
    ssh)
        if [[ $1 == -n ]]; then shift; fi
        [[ $1 == fixture@deployment.invalid ]]
        shift
        command=$*
        command=${command//\/tmp\/eufelia_/$fixture/uploads/eufelia_}
        case $command in
            *mktemp*)
                created=$(bash -c "$command")
                printf '/tmp/%s\n' "${created##*/}"
                ;;
            *' -s -- '*)
                script=$(cat)
                script=${script//\/run\/eufelia_fieldnode_deploy.lock/$fixture/run/deploy.lock}
                script=${script//\/usr\/local\/bin/$fixture/bin}
                script=${script//\/etc\/systemd\/system/$fixture/units}
                bash -c "$command" <<< "$script"
                ;;
            'rm -rf -- '*|'unlink '*) bash -c "$command" ;;
            *) echo "Unexpected SSH command $command" >&2; exit 1 ;;
        esac
        ;;
    scp)
        [[ $2 == fixture@deployment.invalid:/tmp/eufelia_* ]]
        destination=${2#fixture@deployment.invalid:/tmp/}
        if [[ $scenario == transfer_failure && $1 == *.service ]]; then
            echo 'Simulated unit transfer failure.' >&2
            exit 1
        fi
        cp -- "$1" "$fixture/uploads/$destination"
        ;;
    uname) echo aarch64 ;;
    getconf) echo 64 ;;
    sudo)
        [[ $1 == -n ]]
        shift
        case $1 in
            true|bash|install|systemctl|ss|journalctl) exec "$@" ;;
            *) exit 1 ;;
        esac
        ;;
    mv)
        if [[ $scenario == promotion_failure && $3 == */new && $4 == "$fixture/units/"* ]]; then
            echo 'Simulated unit rename failure.' >&2
            exit 1
        fi
        command -p mv "$@"
        ;;
    systemctl)
        case $1 in
            is-enabled)
                cat "$fixture/enabled"
                [[ $(cat "$fixture/enabled") == enabled ]]
                ;;
            is-active)
                cat "$fixture/active"
                [[ $(cat "$fixture/active") == active ]] || exit 3
                ;;
            show)
                case "$*" in
                    *'MainPID --value'*) echo 222 ;;
                    *'MainPID -p SubState'*)
                        if [[ $scenario == crash_loop ]]; then
                            printf 'MainPID=0\nSubState=auto-restart\n'
                        else
                            printf 'MainPID=222\nSubState=running\n'
                        fi
                        ;;
                    *) echo 'ActiveState=active' ;;
                esac
                ;;
            stop|daemon-reload|disable|enable|reset-failed|start|restart)
                echo "$1" >> "$fixture/actions"
                case $1 in
                    stop) echo inactive > "$fixture/active" ;;
                    disable) echo disabled > "$fixture/enabled" ;;
                    enable)
                        echo enabled > "$fixture/enabled"
                        if [[ $scenario == enable_failure ]]; then exit 1; fi
                        ;;
                    reset-failed)
                        if [[ -e $fixture/start_limit ]]; then unlink "$fixture/start_limit"; fi
                        ;;
                    start|restart)
                        [[ ! -e $fixture/start_limit ]] || exit 1
                        # Reject a mixed executable and unit even when simulating failure.
                        binary=$(cat "$fixture/bin/eufelia-fieldnode")
                        unit=$(cat "$fixture/units/eufelia-fieldnode.service")
                        if [[ $binary == 'new executable' && $unit == 'new unit' ]]; then
                            echo 'new pair' >> "$fixture/starts"
                            if [[ $scenario == restart_failure || $scenario == fresh_failure ]]; then
                                echo 'Simulated restart failure.' >&2
                                exit 1
                            fi
                            if [[ $scenario == crash_loop ]]; then touch "$fixture/start_limit"; fi
                        elif [[ $binary == 'old executable' && $unit == 'old unit' ]]; then
                            echo 'old pair' >> "$fixture/starts"
                        else
                            echo 'mixed pair' >> "$fixture/starts"
                            exit 1
                        fi
                        echo active > "$fixture/active"
                        ;;
                esac
                ;;
            *) echo "Unexpected systemctl command $*" >&2; exit 1 ;;
        esac
        ;;
    sleep)
        [[ $1 == 1 ]]
        echo . >> "$fixture/waits"
        ;;
    ip)
        [[ $* == '-4 -o address show up scope global' ]]
        waits=$(wc -l < "$fixture/waits")
        if [[ $scenario != address_timeout ]] && ((waits >= 16)); then
            echo '2: wlan0 inet 192.0.2.15/24 scope global wlan0'
        fi
        ;;
    ss)
        waits=$(wc -l < "$fixture/waits")
        pid=222
        case $scenario in
            address_timeout) exit 0 ;;
            delayed_start)
                if ((waits < 16)); then exit 0; fi
                if ((waits < 18)) && [[ $* == *8425* ]]; then pid=333; fi
                ;;
            listener_timeout)
                if [[ $* == *8425* ]]; then pid=333; fi
                ;;
        esac
        echo "users:((\"eufelia-fieldnode\",pid=$pid,fd=7))"
        ;;
    journalctl) echo 'Simulated service log.' ;;
    *) exit 1 ;;
esac
STUB
chmod +x "$scratch/stubs/stub"
for stub in dotnet ssh scp uname getconf sudo mv systemctl sleep ip ss journalctl; do
    ln -s stub "$scratch/stubs/$stub"
done

run_case() {
    local scenario=$1 expected_status=$2 previous=${3:-true} status=0
    local fixture=$scratch/$scenario
    mkdir -p "$fixture"/{bin,units,run,uploads,source/packaging/pi}
    cp -- "$deploy" "$fixture/source/packaging/pi/deploy_fieldnode.sh"
    echo 'new unit' > "$fixture/source/packaging/pi/eufelia-fieldnode.service"
    touch "$fixture/actions" "$fixture/starts" "$fixture/waits"
    if $previous; then
        echo 'old executable' > "$fixture/bin/eufelia-fieldnode"
        chmod 751 "$fixture/bin/eufelia-fieldnode"
        echo 'old unit' > "$fixture/units/eufelia-fieldnode.service"
        chmod 640 "$fixture/units/eufelia-fieldnode.service"
        echo active > "$fixture/active"
        echo enabled > "$fixture/enabled"
    else
        echo inactive > "$fixture/active"
        echo disabled > "$fixture/enabled"
    fi
    if [[ $scenario == enable_failure ]]; then echo disabled > "$fixture/enabled"; fi

    env PATH="$scratch/stubs:$PATH" fixture="$fixture" scenario="$scenario" \
        bash "$fixture/source/packaging/pi/deploy_fieldnode.sh" fixture@deployment.invalid \
        > "$fixture/output" 2>&1 || status=$?
    [[ $status == "$expected_status" ]]
    [[ -z $(find "$fixture/bin" "$fixture/units" -name '.eufelia_fieldnode_*' -print) ]]
    [[ -z $(find "$fixture/uploads" -mindepth 1 -print) ]]
    case $scenario in
        transfer_failure)
            grep -Fq 'Simulated unit transfer failure.' "$fixture/output"
            [[ ! -s $fixture/actions ]]
            ;;
        delayed_start)
            grep -Fq 'Waiting for a LAN IPv4 address.' "$fixture/output"
            [[ $(wc -l < "$fixture/waits") == 18 ]]
            [[ $(cat "$fixture/bin/eufelia-fieldnode") == 'new executable' ]]
            [[ $(cat "$fixture/units/eufelia-fieldnode.service") == 'new unit' ]]
            [[ $(cat "$fixture/starts") == 'new pair' ]]
            [[ $(cat "$fixture/active") == active ]]
            ;;
        restart_failure)
            grep -Fq 'Simulated restart failure.' "$fixture/output"
            [[ $(cat "$fixture/starts") == $'new pair\nold pair' ]]
            [[ ! -s $fixture/waits ]]
            ;;
        crash_loop)
            grep -Fq 'stopped or restarted before it became ready' "$fixture/output"
            [[ ! -s $fixture/waits ]]
            ;;
        promotion_failure)
            grep -Fq 'Simulated unit rename failure.' "$fixture/output"
            [[ $(cat "$fixture/starts") == 'old pair' ]]
            ;;
        address_timeout)
            grep -Fq 'Timed out waiting for a LAN IPv4 address.' "$fixture/output"
            [[ $(wc -l < "$fixture/waits") == 89 ]]
            ;;
        listener_timeout)
            grep -Fq 'did not open UDP 47808 and TCP 8425' "$fixture/output"
            [[ $(wc -l < "$fixture/waits") == 89 ]]
            ;;
        enable_failure)
            [[ $(cat "$fixture/starts") == $'new pair\nold pair' ]]
            [[ $(cat "$fixture/enabled") == disabled ]]
            ;;
        fresh_failure)
            [[ ! -e $fixture/bin/eufelia-fieldnode && ! -e $fixture/units/eufelia-fieldnode.service ]]
            [[ $(cat "$fixture/starts") == 'new pair' ]]
            [[ $(cat "$fixture/active") == inactive && $(cat "$fixture/enabled") == disabled ]]
            ;;
        fresh_success)
            [[ $(cat "$fixture/bin/eufelia-fieldnode") == 'new executable' ]]
            [[ $(stat -c '%a' "$fixture/bin/eufelia-fieldnode") == 755 ]]
            [[ $(cat "$fixture/units/eufelia-fieldnode.service") == 'new unit' ]]
            [[ $(stat -c '%a' "$fixture/units/eufelia-fieldnode.service") == 644 ]]
            [[ $(cat "$fixture/starts") == 'new pair' ]]
            [[ $(cat "$fixture/active") == active && $(cat "$fixture/enabled") == enabled ]]
            ;;
    esac
    if $previous && [[ $expected_status == 1 ]]; then
        [[ $(cat "$fixture/bin/eufelia-fieldnode") == 'old executable' ]]
        [[ $(stat -c '%a' "$fixture/bin/eufelia-fieldnode") == 751 ]]
        [[ $(cat "$fixture/units/eufelia-fieldnode.service") == 'old unit' ]]
        [[ $(stat -c '%a' "$fixture/units/eufelia-fieldnode.service") == 640 ]]
        [[ $(cat "$fixture/active") == active ]]
    fi
    printf 'PASS %s\n' "$scenario"
}

trap 'echo "Failed at line $LINENO" >&2; find "$scratch" -name output -exec cat {} + >&2' ERR
set -E
run_case transfer_failure 1
run_case delayed_start 0
run_case restart_failure 1
run_case crash_loop 1
run_case promotion_failure 1
run_case address_timeout 1
run_case listener_timeout 1
run_case enable_failure 1
run_case fresh_failure 1 false
run_case fresh_success 0 false
