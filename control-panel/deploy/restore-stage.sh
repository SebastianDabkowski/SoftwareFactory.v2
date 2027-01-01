#!/bin/bash
set -euo pipefail

if (( $# != 0 )) && ! [[ $# == 2 && $1 == --project && $2 =~ ^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$ ]]; then
    echo "Usage: restore-stage.sh [--project NAME]" >&2
    exit 2
fi

export XDG_RUNTIME_DIR="/run/user/$UID"
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
export FACTORY_RELEASE_USER_SERVICE=1
# The lingering user manager and system services can finish booting in either order.
for ((i = 0; i < 60; ++i)); do
    if [[ -S "$XDG_RUNTIME_DIR/bus" ]] && systemctl --user show --property=Version >/dev/null; then break; fi
    sleep 1
done
if (( i == 60 )); then echo 'Missing factory user manager' >&2; exit 1; fi

base=/var/lib/softwarefactory-self-fix
revision=$(<"$base/active-revision")
[[ $revision =~ ^([a-f0-9]{40}|[a-f0-9]{64})$ ]] || exit 1
cli="$base/releases/$revision/SoftwareFactory.Cli.dll"
[[ -f $cli && $(realpath -e "$cli") == "$cli" ]] || exit 1
exec /usr/bin/dotnet "$cli" stage-restore --root /opt/softwarefactory/SoftwareFactory.v2/factory --allow-exec "$@"
