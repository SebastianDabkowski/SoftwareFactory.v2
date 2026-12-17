#!/usr/bin/env bash
set -euo pipefail

candidate=$(realpath "$1")
factory_root="${SELF_FIX_FACTORY_ROOT:-/opt/softwarefactory/SoftwareFactory.v2/factory}"
token="$factory_root/.secrets/snyk-token"
tests=factory/orchestrator/SoftwareFactory.Tests/SoftwareFactory.Tests.csproj
filter='FullyQualifiedName~PiTransportTests|FullyQualifiedName~ProjectWideAccessTests|FullyQualifiedName~QaPreviewHostTests|FullyQualifiedName~QaPublicAddressTests'
image=softwarefactory-self-fix-verifier:1
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
cd "$candidate"
mkdir -p "$scratch/source"
git checkout-index --all --prefix="$scratch/source/"
# This scan runs on the isolated source copy. Factory credentials never enter the test container.
(
  cd "$scratch/source"
  if [[ -s "$token" ]]; then export SNYK_TOKEN="$(<"$token")"; fi
  snyk test --all-projects --org=435aee62-5766-484a-a446-6305625baa86
)
sandbox=(docker run --rm --cap-drop=ALL --security-opt=no-new-privileges
  --pids-limit=384 --memory=3g --cpus=2 --user "$(id -u):$(id -g)"
  --mount "type=bind,src=$scratch/source,dst=/source" --workdir /source
  -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/source/.self-fix-packages)
"${sandbox[@]}" "$image" dotnet restore "$tests"
"${sandbox[@]}" --network=none "$image" dotnet test "$tests" --no-restore --filter "$filter"
