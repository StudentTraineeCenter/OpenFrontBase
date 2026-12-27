$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$PrimaryHome = if ($env:HERMES_HOME -and $env:HERMES_HOME.Trim() -ne "") {
    $env:HERMES_HOME.Trim()
} else {
    Join-Path $env:LOCALAPPDATA "hermes"
}

$TargetDirs = @((Join-Path $PrimaryHome "plugins\openfront"))

# Pokud existuje i starší/alternativní adresář ~/.hermes, aktualizuj ho také, aby nestínil novou verzi
$UserHomeHermes = Join-Path $env:USERPROFILE ".hermes"
if (Test-Path $UserHomeHermes) {
    $AltTarget = Join-Path $UserHomeHermes "plugins\openfront"
    if ($AltTarget -ne $TargetDirs[0]) {
        $TargetDirs += $AltTarget
    }
}

foreach ($TargetDir in $TargetDirs) {
    Write-Host "Installing OpenFrontBase Hermes plugin to: $TargetDir"
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null

    Copy-Item -Force -Path (Join-Path $ScriptDir "plugin.yaml") -Destination (Join-Path $TargetDir "plugin.yaml")
    Copy-Item -Force -Path (Join-Path $ScriptDir "__init__.py") -Destination (Join-Path $TargetDir "__init__.py")
}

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
