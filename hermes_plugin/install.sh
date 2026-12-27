#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
HERMES_HOME_DIR="${HERMES_HOME:-${HOME}/.hermes}"
TARGET_DIR="${HERMES_HOME_DIR}/plugins/openfront"

echo "Installing OpenFrontBase Hermes plugin to: ${TARGET_DIR}"
mkdir -p "${TARGET_DIR}"

cp -f "${SCRIPT_DIR}/plugin.yaml" "${TARGET_DIR}/plugin.yaml"
cp -f "${SCRIPT_DIR}/__init__.py" "${TARGET_DIR}/__init__.py"

echo "Plugin files copied."

# Povolení streamování reasoning delt pro přesné měření tok/s během přemýšlení modelu
CONFIG_FILE="${HERMES_HOME_DIR}/config.yaml"
python3 - "${CONFIG_FILE}" <<'PYEOF'
import os, re, sys

cfg_path = sys.argv[1]
if not os.path.exists(cfg_path):
    with open(cfg_path, "w", encoding="utf-8") as f:
        f.write("plugins:\n  stream_reasoning_deltas: true\n")
    print(f"Enabled plugins.stream_reasoning_deltas in new config: {cfg_path}")
    sys.exit(0)

with open(cfg_path, "r", encoding="utf-8") as f:
    content = f.read()

if re.search(r"(?m)^\s*stream_reasoning_deltas\s*:", content):
    updated = re.sub(r"(?m)^(\s*stream_reasoning_deltas\s*:\s*).*$", r"\1true", content)
elif re.search(r"(?m)^plugins\s*:", content):
    updated = re.sub(r"(?m)^(plugins\s*:[ \t]*)(?:\r?\n|$)", r"\1\n  stream_reasoning_deltas: true\n", content, count=1)
else:
    sep = "" if content.endswith("\n") else "\n"
    updated = f"{content}{sep}\nplugins:\n  stream_reasoning_deltas: true\n"

if updated != content:
    with open(cfg_path, "w", encoding="utf-8") as f:
        f.write(updated)
    print(f"Enabled plugins.stream_reasoning_deltas: true in: {cfg_path}")
else:
    print(f"plugins.stream_reasoning_deltas already enabled in: {cfg_path}")
PYEOF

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
