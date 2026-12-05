#!/bin/sh
set -eu
for svc in identity catalog inventory launch order payment fulfillment notification; do
  upper=$(echo "$svc" | tr a-z A-Z)
  # per-database credentials PG_USER_<SVC> / PG_PASSWORD_<SVC>, falling back to PG_USER / PG_PASSWORD
  user=$(eval "printf %s \"\${PG_USER_$upper:-\$PG_USER}\"")
  password=$(eval "printf %s \"\${PG_PASSWORD_$upper:-\$PG_PASSWORD}\"")
  echo "migrating bloom_$svc"
  "/bundles/$svc" --connection "Host=$PG_HOST;Database=bloom_$svc;Username=$user;Password=$password"
done
