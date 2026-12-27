#!/bin/bash

# Set (or remove with --off) an official badge.
#
# Usage: ./set-peer-badge.sh [--off] user <user_id> verified
#        ./set-peer-badge.sh [--off] channel <channel_id> fake
#
# The request is recorded in peer_badge_requests; messenger-command-server applies it
# through the peer's aggregate within a few seconds.

ENABLED=true
if [ "$1" = "--off" ]; then
    ENABLED=false
    shift
fi

if [ "$#" -ne 3 ] || [[ ! "$2" =~ ^[0-9]+$ ]] || [[ ! "$1 $3" =~ ^(user verified|channel fake)$ ]]; then
    echo "Usage: $0 [--off] user <user_id> verified | channel <channel_id> fake" >&2
    exit 1
fi

source "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/compose-helper.sh"

ID="$1-$2-$3"
compose exec -T mongodb mongosh tg --quiet --eval "
db.peer_badge_requests.updateOne({ _id: '$ID' }, {
    \$set: { peer_type: '$1', peer_id: NumberLong('$2'), badge: '$3', enabled: $ENABLED, state: 'pending' },
    \$unset: { error: '' }
}, { upsert: true });" >/dev/null || exit 1

for _ in $(seq 1 30); do
    sleep 1
    STATE=$(compose exec -T mongodb mongosh tg --quiet --eval "
    const doc = db.peer_badge_requests.findOne({ _id: '$ID' });
    print(doc.state + (doc.error ? ':' + doc.error : ''));" | tr -d '\r')
    case "$STATE" in
        applied) echo "✅ $1 $2: $3=$ENABLED"; exit 0 ;;
        failed:*) echo "❌ ${STATE#failed:}" >&2; exit 1 ;;
    esac
done

echo "⚠️  Still '$STATE' after 30 s: is messenger-command-server running?" >&2
exit 1
