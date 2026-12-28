#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT="$SCRIPT_DIR/api/LunaSandboxApi.csproj"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "Error: dotnet CLI is not installed or not on PATH." >&2
  exit 1
fi

if id -Gn | grep -qw docker; then
  exec dotnet run --project "$PROJECT" "$@"
elif id -Gn "$USER" 2>/dev/null | grep -qw docker; then
  echo "Active session is missing the 'docker' group; launching under 'sg docker'..."
  CMD="dotnet run --project $(printf '%q' "$PROJECT")"
  if [ "$#" -gt 0 ]; then
    CMD="$CMD $(printf '%q ' "$@")"
  fi
  exec sg docker -c "$CMD"
else
  echo "Warning: user '$USER' is not in the 'docker' group. Run: sudo usermod -aG docker \$USER" >&2
  exec dotnet run --project "$PROJECT" "$@"
fi
