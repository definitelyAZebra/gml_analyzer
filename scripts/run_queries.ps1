<#
.SYNOPSIS
    Run a set of gml_analyzer queries and save output to files.
#>
param(
    [string]$DataWin = "D:\SteamLibrary\steamapps\common\Stoneshard\data.win"
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path $PSScriptRoot -Parent
$OutputDir = Join-Path $ProjectDir "output\hybrid_analysis"
$Sentinel = "---END---"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory $OutputDir -Force | Out-Null
}

$Queries = @(
    @{ File = "01_slot_summary.txt";        Cmd = "query o_inv_slot --summary" }
    @{ File = "02_slot_contracts.txt";       Cmd = "query o_inv_slot --contracts" }
    @{ File = "03_consum_summary.txt";       Cmd = "query o_inv_consum --summary" }
    @{ File = "04_consum_contracts.txt";     Cmd = "query o_inv_consum --contracts" }
    @{ File = "05_diff_slot_consum.txt";     Cmd = "diff-objects o_inv_slot o_inv_consum" }
    @{ File = "06_hybrid_verify.txt";        Cmd = "hybrid-verify o_inv_consum o_inv_slot" }
    @{ File = "07_slot_events.txt";          Cmd = "effective-events o_inv_slot" }
    @{ File = "08_consum_events.txt";        Cmd = "effective-events o_inv_consum" }
    @{ File = "09_slot_event_flow.txt";      Cmd = "event-flow o_inv_slot --summary" }
    @{ File = "10_slot_access_view.txt";     Cmd = "access-view o_inv_slot" }
    @{ File = "11_consum_access_view.txt";   Cmd = "access-view o_inv_consum" }
    @{ File = "12_slot_protocols.txt";       Cmd = "protocols o_inv_slot" }
)

# Build
Write-Host "Building..." -ForegroundColor Cyan
Push-Location $ProjectDir
dotnet build --nologo -v q 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Error "Build failed"; Pop-Location; exit 1 }
Pop-Location

# Start server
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

# Wait for ready sentinel
Write-Host "Waiting for server..." -ForegroundColor Cyan
$ready = $false
$timeout = [System.Diagnostics.Stopwatch]::StartNew()
while (-not $ready -and $timeout.Elapsed.TotalSeconds -lt 120) {
    $line = $proc.StandardOutput.ReadLine()
    if ($line -eq $Sentinel) { $ready = $true }
}
if (-not $ready) { Write-Error "Server timeout"; $proc.Kill(); exit 1 }
Write-Host "Server ready." -ForegroundColor Green

function Invoke-Cmd {
    param([string]$Command)
    $sw.WriteLine($Command)
    $output = [System.Text.StringBuilder]::new()
    while ($true) {
        $line = $proc.StandardOutput.ReadLine()
        if ($line -eq $Sentinel -or $null -eq $line) { break }
        [void]$output.AppendLine($line)
    }
    return $output.ToString()
}

foreach ($q in $Queries) {
    Write-Host "  $($q.Cmd)..." -NoNewline -ForegroundColor Yellow
    $result = Invoke-Cmd $q.Cmd
    $outPath = Join-Path $OutputDir $q.File
    [System.IO.File]::WriteAllText($outPath, $result, $utf8NoBom)
    $lineCount = ($result -split "`n").Count
    Write-Host " OK ($lineCount lines)" -ForegroundColor Green
}

# Shutdown
$sw.WriteLine("quit")
$proc.WaitForExit(5000)
if (-not $proc.HasExited) { $proc.Kill() }
Write-Host "Done. Output in $OutputDir" -ForegroundColor Cyan
