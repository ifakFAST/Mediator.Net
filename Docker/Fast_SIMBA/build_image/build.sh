#!/bin/sh
# Builds the ifakFAST + SIMBA image and optionally pushes it to a registry.
# Run the image with ../example_run (docker compose up -d).
#
# Usage:
#   ./build.sh            build and load into the local Docker image store
#   ./build.sh --push     build and push to $REGISTRY (REGISTRY must be set)
#
# Settings (environment variables or .env file next to this script; environment variables win,
# .env may have Windows line endings):
#   SIMBA_DOCKERBIN  SIMBA's DockerBin folder (export_for_docker.bat)   default: ./DockerBin
#   SIMBA_VERSION    SIMBA version for tag and labels                    default: 7.5
#   REGISTRY         registry/namespace, e.g. ghcr.io/ifak              default: none (local only)
#   IMAGE_NAME       image name                                          default: ifakfast-simba
# Required next to this script: exactly one ifakFAST Linux x64 export named Mediator_*Linux64.tar.gz,
# e.g. Mediator_v2.6.0_Linux64.tar.gz or Mediator_Linux64.tar.gz.
# The ifakFAST version is read from Version.txt inside that archive.
set -eu
cd "$(dirname "$0")"

# Read KEY=VALUE lines from .env (CRLF tolerated, comments and blank lines skipped,
# optional quotes removed). Variables already set in the environment are not overridden.
if [ -f .env ]; then
    tr -d '\r' < .env > "${TMPDIR:-/tmp}/build_env.$$"
    while IFS= read -r line || [ -n "$line" ]; do
        case "$line" in ''|'#'*) continue ;; esac
        key=${line%%=*}
        value=${line#*=}
        case "$key" in *[!A-Za-z0-9_]*|[0-9]*|'') echo "Ignoring invalid line in .env: $line" >&2; continue ;; esac
        case "$value" in \"*\") value=${value#\"}; value=${value%\"} ;; \'*\') value=${value#\'}; value=${value%\'} ;; esac
        eval "isset=\${$key+x}"
        [ -n "$isset" ] || export "$key=$value"
    done < "${TMPDIR:-/tmp}/build_env.$$"
    rm -f "${TMPDIR:-/tmp}/build_env.$$"
fi

SIMBA_DOCKERBIN=${SIMBA_DOCKERBIN:-./DockerBin}
SIMBA_VERSION=${SIMBA_VERSION:-7.5}
IMAGE_NAME=${IMAGE_NAME:-ifakfast-simba}
REGISTRY=${REGISTRY:-}

# Exactly one Mediator archive, e.g. Mediator_v2.6.0_Linux64.tar.gz or Mediator_Linux64.tar.gz
TARBALL=
for f in Mediator_*Linux64.tar.gz; do
    [ -f "$f" ] || continue
    [ -z "$TARBALL" ] || { echo "More than one Mediator_*Linux64.tar.gz found ($TARBALL, $f). Keep only one." >&2; exit 1; }
    TARBALL=$f
done
[ -n "$TARBALL" ] || { echo "Missing Mediator_*Linux64.tar.gz (e.g. Mediator_v2.6.0_Linux64.tar.gz)" >&2; exit 1; }
[ -f "$SIMBA_DOCKERBIN/simba.dll" ] || { echo "No SIMBA export in $SIMBA_DOCKERBIN (simba.dll missing)" >&2; exit 1; }

# Version.txt contains e.g. "2026.10.22_2.6.0" -> "2.6.0"
FAST_VERSION=$(tar -xzOf "$TARBALL" Version.txt | tr -d '\r\n' | sed 's/.*_//')
TAG="${FAST_VERSION}-simba${SIMBA_VERSION}"

if [ "${1:-}" = "--push" ]; then
    [ -n "$REGISTRY" ] || { echo "Set REGISTRY to push, e.g. REGISTRY=ghcr.io/ifak ./build.sh --push" >&2; exit 1; }
    OUTPUT=--push
else
    OUTPUT=--load
fi
REPO=${REGISTRY:+$REGISTRY/}$IMAGE_NAME

echo "Building $REPO:$TAG (ifakFAST $FAST_VERSION from $TARBALL, SIMBA $SIMBA_VERSION from $SIMBA_DOCKERBIN)"
docker buildx build . \
    --build-context simba="$SIMBA_DOCKERBIN" \
    --build-arg MEDIATOR_TARBALL="$TARBALL" \
    --build-arg FAST_VERSION="$FAST_VERSION" \
    --build-arg SIMBA_VERSION="$SIMBA_VERSION" \
    -t "$REPO:$TAG" \
    -t "$REPO:latest" \
    $OUTPUT
