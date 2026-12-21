$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$TargetDir = Join-Path $env:LOCALAPPDATA "hermes\plugins\openfront"

Write-Host "Installing OpenFrontBase Hermes plugin to: $TargetDir"
New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null

Copy-Item -Force -Path (Join-Path $ScriptDir "plugin.yaml") -Destination (Join-Path $TargetDir "plugin.yaml")
Copy-Item -Force -Path (Join-Path $ScriptDir "__init__.py") -Destination (Join-Path $TargetDir "__init__.py")

Write-Host "Plugin files copied."

if (Get-Command hermes -ErrorAction SilentlyContinue) {
    Write-Host "Enabling plugin in Hermes..."
    hermes plugins enable openfront
    Write-Host "Running plugin doctor..."
    hermes plugins doctor openfront
} else {
    Write-Warning "'hermes' command not found in PATH."
    Write-Host "Run 'hermes plugins enable openfront' manually once Hermes is available."
}

Write-Host "Done! Start or restart Hermes ('hermes') to activate the plugin."
