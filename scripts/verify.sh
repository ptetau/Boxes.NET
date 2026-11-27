#!/usr/bin/env bash
set -euo pipefail

export VERIFIABLE_AGENT=1
export GALAXYCHECK_AGENT=1

if [ -z "${VERIFIABLE_Z3_PATH:-}" ] && [ -x "$HOME/.verifiable/z3/z3" ]; then
  export VERIFIABLE_Z3_PATH="$HOME/.verifiable/z3/z3"
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"

echo "==> Running Verifiable.NET (Z3) build & full test suite for Boxes.NET ..."
dotnet test "$ROOT_DIR/Boxes.NET.slnx" --verbosity minimal
