param(
    [string]$DataWin = "D:\SteamLibrary\steamapps\common\Stoneshard\data.win",
    [string]$Object = "o_inv_slot"
)
$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path $PSScriptRoot -Parent
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$Sentinel = "---END---"

Write-Host "Building..." -ForegroundColor Cyan
Push-Location $ProjectDir
dotnet build --nologo -v q 2>&1 | Out-Null
Pop-Location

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
$proc = [System.Diagnostics.Process]::Start($psi)
$sw = [System.IO.StreamWriter]::new($proc.StandardInput.BaseStream, $utf8NoBom)
$sw.AutoFlush = $true

# Wait for ready
while ($true) {
    $line = $proc.StandardOutput.ReadLine()
    if ($line -eq $Sentinel) { break }
}
Write-Host "Server ready." -ForegroundColor Green

function Invoke-Cmd([string]$cmd) {
    $sw.WriteLine($cmd)
    $sb = [System.Text.StringBuilder]::new()
    while ($true) {
        $line = $proc.StandardOutput.ReadLine()
        if ($line -eq $Sentinel) { break }
        $sb.AppendLine($line) | Out-Null
    }
    $sb.ToString()
}

Write-Host "Running V3..." -ForegroundColor Cyan
$v3 = Invoke-Cmd "v3 query $Object --summary"
Write-Host "Running V1..." -ForegroundColor Cyan
$v1 = Invoke-Cmd "query $Object --summary"

$sw.WriteLine("quit")
$proc.WaitForExit(5000) | Out-Null

$v3lines = ($v3.TrimEnd() -split "`n") | ForEach-Object { $_.TrimEnd("`r") }
$v1lines = ($v1.TrimEnd() -split "`n") | ForEach-Object { $_.TrimEnd("`r") }
Write-Host "V3: $($v3lines.Count) lines, V1: $($v1lines.Count) lines"

if ($v3 -eq $v1) {
    Write-Host "IDENTICAL" -ForegroundColor Green
} else {
    Write-Host "DIFFER" -ForegroundColor Red
    $diffs = 0
    for ($i = 0; $i -lt [Math]::Max($v3lines.Count, $v1lines.Count); $i++) {
        $a = if ($i -lt $v3lines.Count) { $v3lines[$i] } else { "<missing>" }
        $b = if ($i -lt $v1lines.Count) { $v1lines[$i] } else { "<missing>" }
        if ($a -ne $b) {
            $diffs++
            Write-Host "Line $($i+1):" -ForegroundColor White
            Write-Host "  V3: $a" -ForegroundColor Yellow
            Write-Host "  V1: $b" -ForegroundColor Cyan
            if ($diffs -ge 20) { Write-Host "  ... (stopped after 20 diffs)"; break }
        }
    }
    Write-Host "Total diff lines: $diffs" -ForegroundColor Red
}
