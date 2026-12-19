#!/bin/sh
set -eu
cd "$(dirname "$0")"
case "${1:-}" in
  https://*) export TRAINING_URL="$1" ;;
  *) echo 'Use an HTTPS coordinator URL.' >&2; exit 1 ;;
esac
export TRAINING_NAME="${2:-$(hostname)-native}"
export TRAINING_TOKEN_FILE="${3:-$PWD/training-token.txt}"
export APP_VERSION="$(cat version.txt)"
exec dotnet ./Warzone.dll --urls http://127.0.0.1:0
