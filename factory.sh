#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cli="$(node "$root/factory/cli-bootstrap.mjs")"
exec dotnet "$cli" "$@"
