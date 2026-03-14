<#
.SYNOPSIS
    Generate all 18 enhanced analysis reports for meta test.
    Uses gml_analyzer server mode to produce reports into output/hybrid_analysis_enhanced/.

.PARAMETER DataWin
    Path to data.win. Defaults to D:\SteamLibrary\steamapps\common\Stoneshard\data.win
#>
param(
    [string]$DataWin = "D:\SteamLibrary\steamapps\common\Stoneshard\data.win"
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path $PSScriptRoot -Parent
$OutDir = Join-Path $ProjectDir "output\hybrid_analysis_enhanced"
$Sentinel = "---END---"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

if (-not (Test-Path $OutDir)) {
    New-Item -ItemType Directory $OutDir -Force | Out-Null
}

# Commands → output files
$Commands = @(
    # Original 12 reports (now with E1/E5 enhancements embedded)
    @{ File = "01_slot_summary.txt";       Cmd = "query o_inv_slot --summary" }
    @{ File = "02_slot_contracts.txt";     Cmd = "query o_inv_slot --contracts" }
    @{ File = "03_consum_summary.txt";     Cmd = "query o_inv_consum --summary" }
    @{ File = "04_consum_contracts.txt";   Cmd = "query o_inv_consum --contracts" }
    @{ File = "05_diff_slot_consum.txt";   Cmd = "diff-objects o_inv_slot o_inv_consum" }
    @{ File = "06_hybrid_verify.txt";      Cmd = "hybrid-verify o_inv_consum o_inv_slot" }
    @{ File = "07_slot_events.txt";        Cmd = "effective-events o_inv_slot" }
    @{ File = "08_consum_events.txt";      Cmd = "effective-events o_inv_consum" }
    @{ File = "09_slot_event_flow.txt";    Cmd = "event-flow o_inv_slot" }
    @{ File = "10_slot_access_view.txt";   Cmd = "access-view o_inv_slot" }
    @{ File = "11_consum_access_view.txt"; Cmd = "access-view o_inv_consum" }
    @{ File = "12_slot_protocols.txt";     Cmd = "protocols o_inv_slot" }
    # New E2-E6 reports
    @{ File = "13_field_conflicts.txt";    Cmd = "field-conflicts o_inv_consum" }
    @{ File = "14_reachable_files.txt";    Cmd = "reachable-files o_inv_slot o_inv_consum" }
    @{ File = "15_simulate_inherit.txt";   Cmd = "simulate-inherit o_inv_consum" }
    @{ File = "16_data_sources_consum_atr.txt";    Cmd = "data-sources scr_consum_atr" }
    @{ File = "17_data_sources_weapon_gen.txt";    Cmd = "data-sources scr_weapon_generation" }
    @{ File = "18_data_sources_weapon_params.txt"; Cmd = "data-sources scr_inventory_weapon_get_params" }
)

if (-not (Test-Path $DataWin)) {
    Write-Error "data.win not found: $DataWin"
    exit 1
}

# Build first
Write-Host "Building..." -ForegroundColor Cyan
Push-Location $ProjectDir
dotnet build --nologo -v q 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed"
    Pop-Location
    exit 1
}
Pop-Location

# Start server process
Write-Host "Starting server..." -ForegroundColor Cyan
$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = "dotnet"
$psi.Arguments = "run --project `"$ProjectDir`" --no-build -- server `"$DataWin`""
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.CreateNoWindow = $true
$psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
$psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8

$proc = [System.Diagnostics.Process]::Start($psi)
$proc.StandardInput.AutoFlush = $true
$sw = [System.IO.StreamWriter]::new($proc.StandardInput.BaseStream, $utf8NoBom)
$sw.AutoFlush = $true

# Read stderr in background
$stderrJob = Start-Job -ScriptBlock {
    param($proc)
    while (-not $proc.StandardError.EndOfStream) {
        $proc.StandardError.ReadLine() | Write-Output
    }
} -ArgumentList $proc

# Wait for readiness
Write-Host "Waiting for server readiness..." -ForegroundColor Cyan
$ready = $false
$timeout = [System.Diagnostics.Stopwatch]::StartNew()
while (-not $ready -and $timeout.Elapsed.TotalSeconds -lt 120) {
    $line = $proc.StandardOutput.ReadLine()
    if ($line -eq $Sentinel) { $ready = $true }
}

if (-not $ready) {
    Write-Error "Server did not become ready within 120 seconds"
    $proc.Kill()
    exit 1
}

$stderrLines = Receive-Job $stderrJob -ErrorAction SilentlyContinue
if ($stderrLines) {
    $stderrLines | ForEach-Object { Write-Host "  $_" -ForegroundColor DarkGray }
}
Write-Host "Server ready." -ForegroundColor Green

# Helper
function Invoke-ServerCommand {
    param([string]$Command)
    $sw.WriteLine($Command)
    $output = [System.Text.StringBuilder]::new()
    while ($true) {
        $line = $proc.StandardOutput.ReadLine()
        if ($null -eq $line -or $line -eq $Sentinel) { break }
        [void]$output.AppendLine($line)
    }
    return $output.ToString()
}

# Generate all reports
foreach ($c in $Commands) {
    Write-Host "  $($c.Cmd)..." -NoNewline
    $output = Invoke-ServerCommand $c.Cmd
    $path = Join-Path $OutDir $c.File
    [System.IO.File]::WriteAllText($path, $output, $utf8NoBom)
    $lines = ($output -split "`n").Count
    Write-Host " OK ($lines lines)" -ForegroundColor Green
}

# Quit server
$sw.WriteLine("quit")
$proc.WaitForExit(5000)
if (-not $proc.HasExited) { $proc.Kill() }
$sw.Dispose()
Stop-Job $stderrJob -ErrorAction SilentlyContinue
Remove-Job $stderrJob -Force -ErrorAction SilentlyContinue

Write-Host "`nAll $($Commands.Count) reports generated in $OutDir" -ForegroundColor Green
