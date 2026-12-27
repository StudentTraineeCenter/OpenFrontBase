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

function Enable-StreamReasoningDeltas {
    param([string]$HermesHomeDir)
    $ConfigPath = Join-Path $HermesHomeDir "config.yaml"
    if (-not (Test-Path $HermesHomeDir)) {
        New-Item -ItemType Directory -Force -Path $HermesHomeDir | Out-Null
    }
    if (-not (Test-Path $ConfigPath)) {
        Set-Content -Path $ConfigPath -Encoding UTF8 -Value "plugins:`n  stream_reasoning_deltas: true`n"
        Write-Host "Enabled plugins.stream_reasoning_deltas in new config: $ConfigPath"
        return
    }

    $Content = Get-Content -Path $ConfigPath -Raw -Encoding UTF8
    if ($Content -match '(?m)^\s*stream_reasoning_deltas\s*:') {
        $Updated = [regex]::Replace($Content, '(?m)^(\s*stream_reasoning_deltas\s*:\s*).*$', '${1}true')
    } elseif ($Content -match '(?m)^plugins\s*:') {
        $rx = [regex]'(?m)^(plugins\s*:[ \t]*)(?:\r?\n|$)'
        $Updated = $rx.Replace($Content, "`${1}`n  stream_reasoning_deltas: true`n", 1)
    } else {
        $Sep = if ($Content.EndsWith("`n")) { "" } else { "`n" }
        $Updated = "$Content$Sep`nplugins:`n  stream_reasoning_deltas: true`n"
    }

    if ($Updated -ne $Content) {
        Set-Content -Path $ConfigPath -Encoding UTF8 -NoNewline -Value $Updated
        Write-Host "Enabled plugins.stream_reasoning_deltas: true in: $ConfigPath"
    } else {
        Write-Host "plugins.stream_reasoning_deltas already enabled in: $ConfigPath"
    }
}

foreach ($TargetDir in $TargetDirs) {
    Write-Host "Installing OpenFrontBase Hermes plugin to: $TargetDir"
    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null

    Copy-Item -Force -Path (Join-Path $ScriptDir "plugin.yaml") -Destination (Join-Path $TargetDir "plugin.yaml")
    Copy-Item -Force -Path (Join-Path $ScriptDir "__init__.py") -Destination (Join-Path $TargetDir "__init__.py")

    $HermesRoot = Split-Path -Parent (Split-Path -Parent $TargetDir)
    Enable-StreamReasoningDeltas -HermesHomeDir $HermesRoot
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
