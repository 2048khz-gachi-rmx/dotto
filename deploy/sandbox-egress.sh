#!/usr/bin/env bash
#
# Internet-only egress for sandbox and media-worker bridges.
# Usage: sandbox-egress.sh [--apply|--remove|--status|--check|--serve]
#   SANDBOX_BRIDGES  space-separated bridge interfaces to guard
#                    (default: br-sandbox; SANDBOX_BRIDGE is the single-bridge fallback)
#   SANDBOX_IPTABLES iptables binary (default: iptables)
set -euo pipefail

BRIDGES_RAW="${SANDBOX_BRIDGES:-${SANDBOX_BRIDGE:-br-sandbox}}"
read -r -a BRIDGES <<< "${BRIDGES_RAW}"
# Alpine's nft binary needs iptables-legacy on legacy-backend hosts.
IPT="${SANDBOX_IPTABLES:-iptables}"

# Private, loopback, link-local, multicast and reserved ranges.
DESTINATIONS=(
    0.0.0.0/8
    10.0.0.0/8
    100.64.0.0/10
    127.0.0.0/8
    169.254.0.0/16
    172.16.0.0/12
    192.0.0.0/24
    192.168.0.0/16
    224.0.0.0/4
    240.0.0.0/4
)

log() { printf 'sandbox-egress: %s\n' "$*" >&2; }

require_root() {
    if [[ ${EUID} -ne 0 ]]; then
        log "must be run as root"
        exit 1
    fi
}

validate_bridges() {
    if [[ ${#BRIDGES[@]} -eq 0 ]]; then
        log "no bridges configured"
        exit 1
    fi
    local bridge
    for bridge in "${BRIDGES[@]}"; do
        # The name is passed to iptables; allow only a plain interface name.
        if [[ ! ${bridge} =~ ^[A-Za-z0-9_.-]{1,15}$ ]]; then
            log "invalid bridge name: ${bridge}"
            exit 1
        fi
    done
}

has_rule() { "${IPT}" -C "$@" 2>/dev/null; }

wait_for_docker_chains() {
    local attempts="${1:-30}"
    local i
    for ((i = 0; i < attempts; i++)); do
        if "${IPT}" -S DOCKER-USER >/dev/null 2>&1; then
            return 0
        fi
        sleep 1
    done
    return 1
}

apply_bridge_rules() {
    local bridge="$1"
    # Insert in reverse so order matches DESTINATIONS and the RETURN stays first.
    local i
    for ((i = ${#DESTINATIONS[@]} - 1; i >= 0; i--)); do
        local dest="${DESTINATIONS[i]}"
        if ! has_rule DOCKER-USER -i "${bridge}" -d "${dest}" -j DROP; then
            "${IPT}" -I DOCKER-USER 1 -i "${bridge}" -d "${dest}" -j DROP
        fi
    done

    # Must precede the private-range DROPs: Docker accepts intra-bridge traffic.
    # Both the sandbox bridge (bot uses sockets) and the media bridge (bot calls
    # the worker API) need this rule; it is what keeps same-bridge traffic alive.
    if ! has_rule DOCKER-USER -i "${bridge}" -o "${bridge}" -j RETURN; then
        "${IPT}" -I DOCKER-USER 1 -i "${bridge}" -o "${bridge}" -j RETURN
    fi

    if ! has_rule INPUT -i "${bridge}" -m conntrack --ctstate NEW -j DROP; then
        "${IPT}" -I INPUT 1 -i "${bridge}" -m conntrack --ctstate NEW -j DROP
    fi
}

apply_rules() {
    local bridge
    for bridge in "${BRIDGES[@]}"; do
        apply_bridge_rules "${bridge}"
    done
}

remove_bridge_rules() {
    local bridge="$1"
    while has_rule DOCKER-USER -i "${bridge}" -o "${bridge}" -j RETURN; do
        "${IPT}" -D DOCKER-USER -i "${bridge}" -o "${bridge}" -j RETURN
    done

    local i
    for ((i = 0; i < ${#DESTINATIONS[@]}; i++)); do
        local dest="${DESTINATIONS[i]}"
        while has_rule DOCKER-USER -i "${bridge}" -d "${dest}" -j DROP; do
            "${IPT}" -D DOCKER-USER -i "${bridge}" -d "${dest}" -j DROP
        done
    done

    while has_rule INPUT -i "${bridge}" -m conntrack --ctstate NEW -j DROP; do
        "${IPT}" -D INPUT -i "${bridge}" -m conntrack --ctstate NEW -j DROP
    done
}

remove_rules() {
    local bridge
    for bridge in "${BRIDGES[@]}"; do
        remove_bridge_rules "${bridge}"
    done
}

show_status() {
    local bridge
    for bridge in "${BRIDGES[@]}"; do
        "${IPT}" -S DOCKER-USER | grep -- "-i ${bridge} " || true
        "${IPT}" -S INPUT | grep -- "-i ${bridge} " || true
    done
}

check_rules() {
    local ok=0 bridge dest
    for bridge in "${BRIDGES[@]}"; do
        has_rule DOCKER-USER -i "${bridge}" -o "${bridge}" -j RETURN || ok=1
        for dest in "${DESTINATIONS[@]}"; do
            has_rule DOCKER-USER -i "${bridge}" -d "${dest}" -j DROP || ok=1
        done
        has_rule INPUT -i "${bridge}" -m conntrack --ctstate NEW -j DROP || ok=1
    done
    if [[ ${ok} -eq 0 ]]; then
        log "rules present on ${BRIDGES[*]}"
        exit 0
    fi
    log "rules missing on ${BRIDGES[*]}"
    exit 1
}

require_root
validate_bridges

case "${1:---apply}" in
    --apply)
        if ! wait_for_docker_chains 10; then
            log "error: DOCKER-USER chain not found: is docker running, and is '${IPT}' the same backend as the daemon? Set SANDBOX_IPTABLES=iptables-legacy if the host uses legacy iptables."
            exit 1
        fi
        for bridge in "${BRIDGES[@]}"; do
            if ! ip link show "${bridge}" >/dev/null 2>&1; then
                log "warning: ${bridge} does not exist yet; rules will apply once the network is created"
            fi
        done
        apply_rules
        log "egress containment active on ${BRIDGES[*]}"
        ;;
    --remove)
        remove_rules
        log "egress containment removed from ${BRIDGES[*]}"
        ;;
    --status)
        show_status
        ;;
    --check)
        # Sidecar healthcheck: exit 0 only if every rule is present.
        check_rules
        ;;
    --serve)
        # Apply once and stay alive so compose can remove the rules on down.
        trap 'remove_rules || true; log "stopped; rules removed"; exit 0' TERM INT
        if ! wait_for_docker_chains 30; then
            log "DOCKER-USER chain not found: is docker running, and is '${IPT}' the same backend as the daemon? Set SANDBOX_IPTABLES=iptables-legacy if the host uses legacy iptables."
            exit 1
        fi
        apply_rules
        log "egress containment active on ${BRIDGES[*]}"
        # Re-apply periodically: iptables rules are global, so removing an old
        # firewall container (or a host flush) can delete ours out from under us.
        while :; do
            sleep 15 &
            wait $! || true
            if ! apply_rules; then
                log "warning: failed to re-apply rules"
            fi
        done
        ;;
    *)
        log "usage: $0 [--apply|--remove|--status|--check|--serve]"
        exit 2
        ;;
esac
