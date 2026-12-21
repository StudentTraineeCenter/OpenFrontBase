#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
TARGET_DIR="${HOME}/.hermes/plugins/openfront"

echo "Installing OpenFrontBase Hermes plugin to: ${TARGET_DIR}"
mkdir -p "${TARGET_DIR}"

cp -f "${SCRIPT_DIR}/plugin.yaml" "${TARGET_DIR}/plugin.yaml"
cp -f "${SCRIPT_DIR}/__init__.py" "${TARGET_DIR}/__init__.py"

echo "Plugin files copied."

if command -v hermes >/dev/null 2>&1; then
    echo "Enabling plugin in Hermes..."
    hermes plugins enable openfront || true
    echo "Running plugin doctor..."
    hermes plugins doctor openfront || true
else
    echo "Warning: 'hermes' command not found in PATH."
    echo "Run 'hermes plugins enable openfront' manually once Hermes is available."
fi

echo "Done! Start or restart Hermes ('hermes') to activate the plugin."
