<#
.SYNOPSIS
    Generates all HTML analysis outputs into output\review\ for manual inspection.

.PARAMETER DataWin
    Path to data.win. Defaults to D:\SteamLibrary\steamapps\common\Stoneshard\data.win
#>
param(
    [string]$DataWin = "D:\SteamLibrary\steamapps\common\Stoneshard\data.win"
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path $PSScriptRoot -Parent
$ReviewDir  = Join-Path $ProjectDir "output\review"
$Sentinel   = "---END---"
$utf8NoBom  = [System.Text.UTF8Encoding]::new($false)

$Commands = @(
    "query o_inv_slot --summary"
    "query o_inv_slot --contracts"
    "effective-events o_inv_slot"
    "access-view o_inv_slot"
    "access-view o_inv_consum"
    "protocols o_inv_slot"
    "event-flow o_inv_slot --summary"
    "query o_inv_consum --summary"
    "query o_inv_consum --contracts"
    "effective-events o_inv_consum"
    "protocols o_inv_consum"
    "diff-objects o_inv_slot o_inv_consum"
    "hybrid-verify o_inv_consum o_inv_slot"
    "field-conflicts o_inv_consum"
    "reachable-files o_inv_slot o_inv_consum"
    "simulate-inherit o_inv_consum"
    "data-sources scr_consum_atr"
    "data-sources scr_weapon_generation"
    "data-sources scr_inventory_weapon_get_params"
    "callers scr_consum_use"
)

if (-not (Test-Path $DataWin)) { Write-Error "data.win not found: $DataWin"; exit 1 }
New-Item -ItemType Directory -Force $ReviewDir | Out-Null

Write-Host "Building..." -ForegroundColor Cyan
Push-Location $ProjectDir
dotnet build --nologo -v q 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Error "Build failed"; Pop-Location; exit 1 }
Pop-Location

Write-Host "Starting server..." -ForegroundColor Cyan
$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName  = "dotnet"
$psi.Arguments = "run --project `"$ProjectDir`" --no-build -- server `"$DataWin`""
$psi.UseShellExecute = $false
$psi.RedirectStandardInput  = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError  = $true
$psi.CreateNoWindow = $true
$psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
$psi.StandardErrorEncoding  = [System.Text.Encoding]::UTF8

$proc = [System.Diagnostics.Process]::Start($psi)
$sw = [System.IO.StreamWriter]::new($proc.StandardInput.BaseStream, $utf8NoBom)
$sw.AutoFlush = $true

# Wait for readiness
Write-Host "Waiting for server readiness..." -ForegroundColor Cyan
$ready = $false
$timer = [System.Diagnostics.Stopwatch]::StartNew()
while (-not $ready -and $timer.Elapsed.TotalSeconds -lt 120) {
    $line = $proc.StandardOutput.ReadLine()
    if ($line -eq $Sentinel) { $ready = $true }
}
if (-not $ready) { Write-Error "Server did not become ready."; $proc.Kill(); exit 1 }
Write-Host "Server ready." -ForegroundColor Green

function Invoke-Cmd([string]$Cmd) {
    $sw.WriteLine($Cmd)
    $sb = [System.Text.StringBuilder]::new()
    while ($true) {
        $line = $proc.StandardOutput.ReadLine()
        if ($null -eq $line -or $line -eq $Sentinel) { break }
        [void]$sb.AppendLine($line)
    }
    return $sb.ToString().Trim()
}

# Set output directory
$absReview = (Resolve-Path $ReviewDir).Path
$resp = Invoke-Cmd "set-output-dir $absReview"
Write-Host $resp -ForegroundColor DarkCyan

# Run all commands
foreach ($cmd in $Commands) {
    Write-Host "  $cmd..." -NoNewline
    $result = Invoke-Cmd $cmd
    if (Test-Path $result) {
        $kb = [math]::Round((Get-Item $result).Length / 1KB, 1)
        Write-Host " -> $([System.IO.Path]::GetFileName($result)) ($kb KB)" -ForegroundColor Green
    } else {
        Write-Host " (unexpected: $result)" -ForegroundColor Yellow
    }
}

$sw.WriteLine("quit")
$proc.WaitForExit(5000) | Out-Null

Write-Host ""
Write-Host "Done. Files in: $absReview" -ForegroundColor Cyan
$files = Get-ChildItem $ReviewDir | Sort-Object Name
$files | ForEach-Object { Write-Host "  $($_.Name)" }
