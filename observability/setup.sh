#!/usr/bin/env bash
# Run as root on the factory host after publishing Collector into ./bin.
set -euo pipefail
cd /opt/softwarefactory/observability
test -x /usr/bin/dotnet
test -f bin/FactoryObserver.dll
test "$(id -u)" = 0
test "$(stat -c '%u' .)" = 0
test -f /opt/softwarefactory/SoftwareFactory.v2/factory/factory.json
gid=$(getent group caddy | cut -d: -f3)
test -n "$gid"
install -d -o 472 -g "$gid" -m 0750 socket
install -d -o caddy -g factory -m 2750 /var/log/softwarefactory-http
if [[ ! -e .env ]]; then
  test ! -f ingest
  (
    umask 077
    tmp=$(mktemp .env.XXXXXX)
    printf "CADDY_GID=%s\n" "$gid" > "$tmp"
    for key in DB_ADMIN SF_INGEST SF_VIEWER GF_INITIAL_ADMIN GF_SECRET; do
      printf "%s=%s\n" "$key" "$(openssl rand -hex 32)" >> "$tmp"
    done
    mv -T "$tmp" .env
  )
fi
(umask 077; sed -n 's/^SF_INGEST=//p' .env > ingest)
test -s ingest
mkdir -p provisioning/{plugins,alerting,access-control}
python3 dashboards.py dashboards
docker compose config --quiet
docker compose up -d --wait --wait-timeout 120
docker compose exec -T db psql -U postgres -d factory_observations < technical.sql
install -m 0644 softwarefactory-observer.service /etc/systemd/system/softwarefactory-observer.service
systemctl daemon-reload
systemctl enable --now softwarefactory-observer.service
systemctl is-active softwarefactory-observer.service
