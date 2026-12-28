#!/usr/bin/env bash
# Serializes builds from parallel agents so obj/bin files are never written at the same time.
set -u
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LOCK="$ROOT/.build.lock"
TRIES=0
while ! mkdir "$LOCK" 2>/dev/null; do
  TRIES=$((TRIES + 1))
  if [ "$TRIES" -gt 240 ]; then
    echo "Could not get build lock after 120s; removing stale lock" >&2
    rm -rf "$LOCK"
    TRIES=0
  fi
  sleep 0.5
done
trap 'rmdir "$LOCK" 2>/dev/null' EXIT
cd "$ROOT" || exit 1
dotnet build src/Goatify/Goatify.csproj -v q --nologo -clp:ErrorsOnly "$@"
CODE=$?
if [ $CODE -eq 0 ]; then echo "BUILD OK"; else echo "BUILD FAILED ($CODE)"; fi
exit $CODE
