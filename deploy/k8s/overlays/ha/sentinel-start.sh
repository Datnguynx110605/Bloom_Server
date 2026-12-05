#!/bin/sh
# Sentinel pod entrypoint (ha). The config is written fresh (emptyDir): ask the other Sentinels who the primary is, else start from pod 0.
# Every address is a stable DNS name (the pod IP changes at every restart; peers dedupe Sentinels by announced address).
set_name=${HOSTNAME%-*}   # gateway-redis-sentinel-1 -> gateway-redis-sentinel
set_name=${set_name%-sentinel} # -> gateway-redis (also the master name)
self="$HOSTNAME.$set_name-sentinel-nodes.bloom.svc.cluster.local"
primary=$(timeout 5 redis-cli -h "$set_name-sentinel" -p 26379 --raw sentinel get-master-addr-by-name "$set_name" 2>/dev/null | head -n 1)
primary=${primary:-$set_name-0.$set_name-nodes.bloom.svc.cluster.local}
cat >/data/sentinel.conf <<EOF
port 26379
dir /data
sentinel resolve-hostnames yes
sentinel announce-hostnames yes
sentinel announce-ip $self
sentinel monitor $set_name $primary 6379 2
sentinel down-after-milliseconds $set_name 5000
sentinel failover-timeout $set_name 30000
sentinel parallel-syncs $set_name 1
EOF
exec redis-sentinel /data/sentinel.conf
