param(
    [int]$Minutes = 10,
    [string]$Label = 'session'
)

$ErrorActionPreference = 'Stop'
$tools = Join-Path $env:USERPROFILE '.dotnet\tools'
$game = Get-Process -Name RimWorld -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $game) { throw 'RimWorld is not running.' }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$dir = Join-Path (Split-Path $PSScriptRoot -Parent) "sessions\$stamp-$Label"
New-Item -ItemType Directory -Force $dir | Out-Null
$duration = [TimeSpan]::FromMinutes($Minutes).ToString('hh\:mm\:ss')

$counters = Start-Process -PassThru -NoNewWindow -FilePath (Join-Path $tools 'dotnet-counters.exe') -ArgumentList @(
    'collect', '-p', $game.Id, '--duration', $duration, '--refresh-interval', '5', '--format', 'csv',
    '--counters', 'System.Runtime', '-o', (Join-Path $dir 'counters.csv'))
Get-Date -Format 'HH:mm:ss.fff' | Set-Content (Join-Path $dir 'trace-start.txt')
& (Join-Path $tools 'dotnet-trace.exe') collect -p $game.Id --profile dotnet-sampled-thread-time --duration $duration --format speedscope -o (Join-Path $dir 'trace.nettrace')
if ($LASTEXITCODE -ne 0) { throw "dotnet-trace exited with $LASTEXITCODE" }
$counters.WaitForExit()

$data = Join-Path $env:USERPROFILE 'AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios'
Copy-Item (Join-Path $data 'Config\ModsConfig.xml') $dir
$session = Get-ChildItem -Directory (Join-Path $data 'PerformanceHelper') -Filter '20*' -ErrorAction SilentlyContinue |
    Where-Object CreationTime -ge $game.StartTime | Sort-Object Name | Select-Object -Last 1
if ($session) {
    Get-ChildItem $session.FullName -File | Where-Object Name -in 'perf.csv', 'top.csv', 'spikes.jsonl' | Copy-Item -Destination $dir
} else {
    Write-Warning 'No Performance Helper session folder from this game run; recorder and auto profiler output not copied.'
}
Write-Output "session saved to $dir"
