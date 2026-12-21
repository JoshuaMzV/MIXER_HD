<#
.SYNOPSIS
Ejecuta PresentMon sobre el proceso de un juego durante N segundos y guarda el CSV
indicando si el motor de Audio_HD estaba activo ("motor") o no ("directo").
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ProcessName,

    [Parameter(Mandatory = $true)]
    [ValidateSet("directo", "motor")]
    [string]$Condition,

    [int]$Seconds = 30,

    [int]$Round = 1,

    [string]$OutputDir = "captures",

    [string]$PresentMonPath = ""
)

$ErrorActionPreference = "Stop"

if ($Seconds -lt 1 -or $Seconds -gt 3600) {
    throw "Seconds debe estar entre 1 y 3600."
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
$isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$perfLogSid = New-Object Security.Principal.SecurityIdentifier("S-1-5-32-559")
$isPerfLogUser = $principal.IsInRole($perfLogSid)
if (-not ($isAdmin -or $isPerfLogUser)) {
    throw "PresentMon requiere ejecutar PowerShell como Administrador o pertenecer al grupo 'Performance Log Users' (net localgroup `"Performance Log Users`" $env:USERNAME /add)."
}

if (-not $PresentMonPath) {
    $cmd = Get-Command "PresentMon*.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) {
        $PresentMonPath = $cmd.Source
    } else {
        $candidates = @(
            "$env:ProgramFiles\Intel\PresentMon\PresentMon.exe",
            "$env:ProgramFiles\PresentMon\PresentMon.exe",
            "$env:LOCALAPPDATA\Programs\PresentMon\PresentMon.exe"
        )
        $PresentMonPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
}

if (-not $PresentMonPath -or -not (Test-Path $PresentMonPath)) {
    throw "No se encontró PresentMon.exe. Pasa -PresentMonPath o agrégalo al PATH."
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$safeProc = ($ProcessName -replace '\.exe$', '') -replace '[^a-zA-Z0-9_-]', '_'
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$roundTag = "r{0:D2}" -f $Round
$csvPath = Join-Path $OutputDir "${safeProc}_${Condition}_${roundTag}_${stamp}.csv"

Write-Host "Capturando FPS de '$ProcessName' [$Condition, ronda $Round] durante $Seconds s -> $csvPath"

$presentMonArgs = @(
    "--process_name", $ProcessName,
    "--timed", $Seconds,
    "--output_file", $csvPath,
    "--stop_existing_session",
    "--terminate_on_proc_exit"
)

$helpText = (& $PresentMonPath --help 2>&1 | Out-String)
if ($helpText -match "--terminate_after_timed") {
    $presentMonArgs += "--terminate_after_timed"
}

& $PresentMonPath @presentMonArgs
if ($LASTEXITCODE -ne 0) {
    throw "PresentMon terminó con código $LASTEXITCODE. Verifica permisos ETW (Administrador o Performance Log Users) y que '$ProcessName' esté ejecutándose."
}
if (-not (Test-Path $csvPath)) {
    throw "PresentMon no generó el archivo $csvPath."
}

Write-Host "Captura guardada: $csvPath"
