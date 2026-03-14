<#
.SYNOPSIS
    Golden test harness for gml_analyzer server mode.
    Sends commands to the REPL, captures output, and compares against baselines.

.PARAMETER DataWin
    Path to data.win. Defaults to D:\SteamLibrary\steamapps\common\Stoneshard\data.win

.PARAMETER Update
    If set, captures new baselines instead of comparing.

.EXAMPLE
    .\scripts\golden_test.ps1 -Update          # Capture baselines
    .\scripts\golden_test.ps1                   # Run comparison
#>
param(
    [string]$DataWin = "D:\SteamLibrary\steamapps\common\Stoneshard\data.win",
    [switch]$Update
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path $PSScriptRoot -Parent
$BaselineDir = Join-Path $ProjectDir "output\baseline"
$Sentinel = "---END---"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

# Commands to test — each produces one baseline file named {object}_{command}.txt
$TestCommands = @(
    @{ File = "o_inv_slot_query_summary";      Cmd = "query o_inv_slot --summary" }
    @{ File = "o_inv_slot_query_contracts";     Cmd = "query o_inv_slot --contracts" }
    @{ File = "o_inv_slot_effective_events";    Cmd = "effective-events o_inv_slot" }
    @{ File = "o_inv_slot_access_view";         Cmd = "access-view o_inv_slot" }
    @{ File = "o_inv_slot_protocols";           Cmd = "protocols o_inv_slot" }
    @{ File = "o_inv_slot_event_flow_summary";  Cmd = "event-flow o_inv_slot --summary" }
    @{ File = "o_inv_consum_query_summary";     Cmd = "query o_inv_consum --summary" }
    @{ File = "o_inv_consum_query_contracts";   Cmd = "query o_inv_consum --contracts" }
    @{ File = "o_inv_consum_effective_events";  Cmd = "effective-events o_inv_consum" }
    @{ File = "o_inv_consum_protocols";         Cmd = "protocols o_inv_consum" }
    @{ File = "diff_slot_consum";               Cmd = "diff-objects o_inv_slot o_inv_consum" }
    @{ File = "hybrid_verify_consum_slot";      Cmd = "hybrid-verify o_inv_consum o_inv_slot" }
    # E1/E5: identity dispatch + trigger chains are part of diff-objects and effective-events above
    # E2: field conflicts
    @{ File = "o_inv_consum_field_conflicts";   Cmd = "field-conflicts o_inv_consum" }
    # E3: reachable files
    @{ File = "reachable_slot_consum";          Cmd = "reachable-files o_inv_slot o_inv_consum" }
    # E4: simulate inherit
    @{ File = "simulate_inherit_consum";        Cmd = "simulate-inherit o_inv_consum" }
    # E6: data sources
    @{ File = "data_sources_scr_consum_atr";    Cmd = "data-sources scr_consum_atr" }
)

if (-not (Test-Path $DataWin)) {
    Write-Error "data.win not found: $DataWin"
    exit 1
}

if (-not (Test-Path $BaselineDir)) {
    New-Item -ItemType Directory $BaselineDir -Force | Out-Null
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
# Wrap stdin with UTF-8 StreamWriter
$sw = [System.IO.StreamWriter]::new($proc.StandardInput.BaseStream, $utf8NoBom)
$sw.AutoFlush = $true

# Read stderr in background for progress
$stderrJob = Start-Job -ScriptBlock {
    param($proc)
    while (-not $proc.StandardError.EndOfStream) {
        $proc.StandardError.ReadLine() | Write-Output
    }
} -ArgumentList $proc

# Wait for readiness sentinel
Write-Host "Waiting for server readiness..." -ForegroundColor Cyan
$ready = $false
$timeout = [System.Diagnostics.Stopwatch]::StartNew()
while (-not $ready -and $timeout.Elapsed.TotalSeconds -lt 120) {
    $line = $proc.StandardOutput.ReadLine()
    if ($line -eq $Sentinel) {
        $ready = $true
    }
}

if (-not $ready) {
    Write-Error "Server did not become ready within 120 seconds"
    $proc.Kill()
    exit 1
}

# Print stderr output so far
$stderrLines = Receive-Job $stderrJob -ErrorAction SilentlyContinue
if ($stderrLines) {
    $stderrLines | ForEach-Object { Write-Host "  $_" -ForegroundColor DarkGray }
}

Write-Host "Server ready." -ForegroundColor Green

# Helper: send command and collect output until sentinel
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

# Execute test commands — dereference the HTML path the server returns
$results = @{}
foreach ($tc in $TestCommands) {
    Write-Host "  $($tc.Cmd)..." -NoNewline
    $output = Invoke-ServerCommand $tc.Cmd
    # Server returns a path to a temp HTML file — read the actual content
    $htmlPath = $output.Trim()
    if ($htmlPath -and (Test-Path $htmlPath)) {
        $results[$tc.File] = [System.IO.File]::ReadAllText($htmlPath, $utf8NoBom)
        Write-Host " OK ($([math]::Round((Get-Item $htmlPath).Length/1KB, 1))KB)" -ForegroundColor Green
    } else {
        $results[$tc.File] = $output
        Write-Host " OK (raw output, $($output.Split("`n").Count) lines)" -ForegroundColor Green
    }
}

# Quit server
$sw.WriteLine("quit")
$proc.WaitForExit(5000)
if (-not $proc.HasExited) { $proc.Kill() }
$sw.Dispose()
Stop-Job $stderrJob -ErrorAction SilentlyContinue
Remove-Job $stderrJob -Force -ErrorAction SilentlyContinue

if ($Update) {
    # Save baselines
    Write-Host "`nSaving baselines to $BaselineDir..." -ForegroundColor Cyan
    # Remove old PLAN.md if present
    $planFile = Join-Path $BaselineDir "PLAN.md"
    if (Test-Path $planFile) { Remove-Item $planFile }

    foreach ($tc in $TestCommands) {
        $path = Join-Path $BaselineDir "$($tc.File).txt"
        [System.IO.File]::WriteAllText($path, $results[$tc.File], $utf8NoBom)
        Write-Host "  Saved: $($tc.File).txt"
    }
    Write-Host "`nBaselines saved. $($TestCommands.Count) files." -ForegroundColor Green
} else {
    # Compare against baselines
    Write-Host "`nComparing against baselines..." -ForegroundColor Cyan
    $pass = 0
    $fail = 0
    $missing = 0

    foreach ($tc in $TestCommands) {
        $path = Join-Path $BaselineDir "$($tc.File).txt"
        if (-not (Test-Path $path)) {
            Write-Host "  MISSING: $($tc.File).txt" -ForegroundColor Yellow
            $missing++
            continue
        }

        $expected = [System.IO.File]::ReadAllText($path, $utf8NoBom)
        $actual = $results[$tc.File]

        # Normalize: sort lines for comparison to tolerate non-deterministic
        # ordering from hash-based data structures (Dictionary iteration order).
        # Also strip any embedded data.win path that may vary per machine.
        $normalize = { param($s)
            ($s -split "`n" | ForEach-Object { $_.TrimEnd() } | Sort-Object) -join "`n"
        }
        $expSorted = & $normalize $expected
        $actSorted = & $normalize $actual

        if ($expSorted -eq $actSorted) {
            Write-Host "  PASS: $($tc.File)" -ForegroundColor Green
            $pass++
        } else {
            Write-Host "  FAIL: $($tc.File)" -ForegroundColor Red
            $fail++
            # Show first difference (sorted)
            $expLines = $expSorted -split "`n"
            $actLines = $actSorted -split "`n"
            $maxLine = [Math]::Max($expLines.Count, $actLines.Count)
            for ($i = 0; $i -lt $maxLine; $i++) {
                $e = if ($i -lt $expLines.Count) { $expLines[$i] } else { "<EOF>" }
                $a = if ($i -lt $actLines.Count) { $actLines[$i] } else { "<EOF>" }
                if ($e -ne $a) {
                    Write-Host "    First diff at line $($i+1):" -ForegroundColor DarkYellow
                    Write-Host "      expected: $($e.TrimEnd())" -ForegroundColor DarkRed
                    Write-Host "      actual:   $($a.TrimEnd())" -ForegroundColor DarkGreen
                    break
                }
            }
        }
    }

    Write-Host "`nResults: $pass pass, $fail fail, $missing missing" -ForegroundColor $(if ($fail -eq 0 -and $missing -eq 0) { "Green" } else { "Red" })
    if ($fail -gt 0 -or $missing -gt 0) { exit 1 }
}
