#!/bin/sh
# Redis pod entrypoint (ha). Sentinel knows the primary after a failover; on the first boot nobody does and pod 0 is the primary.
# Pods are addressed by stable DNS names, never IPs: an IP changes at every restart and would leave Sentinel pointing at a dead address.
set_name=${HOSTNAME%-*} # gateway-redis-1 -> gateway-redis
self="$HOSTNAME.$set_name-nodes.bloom.svc.cluster.local"
primary=$(timeout 5 redis-cli -h "$set_name-sentinel" -p 26379 --raw sentinel get-master-addr-by-name "$set_name" 2>/dev/null | head -n 1)
if [ -z "$primary" ] && [ "${HOSTNAME##*-}" != 0 ]; then
  primary="$set_name-0.$set_name-nodes.bloom.svc.cluster.local"
fi
if [ "$primary" = "$self" ]; then
  primary=
fi
if [ -n "$primary" ]; then
  set -- "$@" --replicaof "$primary" 6379
fi
exec docker-entrypoint.sh redis-server --replica-announce-ip "$self" "$@"
