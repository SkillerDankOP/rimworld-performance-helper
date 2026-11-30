param(
    [ValidateSet('startup', 'generate', 'load')]
    [string]$Mode = 'load',
    [int]$Runs = 1,
    [ValidateSet('stress', 'light')]
    [string]$Preset = 'stress',
    [string]$Label = "$Mode-$Preset",
    [string]$Save,
    [int]$Ticks = 6000,
    [int]$WarmupTicks = 600,
    [int]$MaxSeconds = 120,
    [float]$RaidPoints = 0,
    [int]$Colonists,
    [int]$Animals,
    [int]$ItemStacks,
    [int]$StockpileSize,
    [int]$MapSize,
    [int]$AgeTicks = 120000,
    [string[]]$On = @(),
    [string[]]$Off = @(),
    [string]$Toggle,
    [switch]$Trace,
    [switch]$TraceMeasure,
    [switch]$Verify,
    [string]$AbToggle,
    [string[]]$ProfilerTargets = @(),
    [string[]]$TimedMethods = @(),
    [int]$AbBlocks = 12,
    [int]$TraceSeconds = 30,
    [switch]$ShowWindow,
    [switch]$Profiler,
    [ValidateSet('', 'core', 'mods')]
    [string]$ProfilerScope = '',
    [switch]$ProfilerAllocations,
    [string[]]$ExtraArgs = @(),
    [string[]]$ToggleArg = @(),
    [int]$TimeoutMinutes = 20,
    [string]$Exe = 'C:\Program Files (x86)\Steam\steamapps\common\RimWorld\RimWorld.exe',
    [string]$SaveData,
    [string]$ModsConfig
)

$ErrorActionPreference = 'Stop'
$game = $Exe
$data = if ($SaveData) { $SaveData } else { Join-Path $env:USERPROFILE 'AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios' }
$tools = Join-Path $env:USERPROFILE '.dotnet\tools'
$sameExe = Get-CimInstance Win32_Process -Filter "Name='RimWorld.exe'" | Where-Object { $_.ExecutablePath -and ((Resolve-Path $_.ExecutablePath).Path -eq (Resolve-Path $game).Path) }
if ($sameExe) { throw "RimWorld is already running from $game." }
if ($SaveData) {
    New-Item -ItemType Directory -Force (Join-Path $SaveData 'Config') | Out-Null
    if ($ModsConfig) { Copy-Item $ModsConfig (Join-Path $SaveData 'Config\ModsConfig.xml') -Force }
    $ExtraArgs = @("-savedatafolder=$SaveData", '-NoFileLog') + $ExtraArgs
}

$presets = @{
    stress = @{ Save = 'WaylithBench'; Colonists = 60; Animals = 60; ItemStacks = 4000; StockpileSize = 0; MapSize = 300 }
    light  = @{ Save = 'WaylithBenchLight'; Colonists = 25; Animals = 20; ItemStacks = 600; StockpileSize = 60; MapSize = 250 }
}
foreach ($key in $presets[$Preset].Keys) {
    if (-not $PSBoundParameters.ContainsKey($key)) { Set-Variable -Name $key -Value $presets[$Preset][$key] }
}

$dir = Join-Path (Split-Path $PSScriptRoot -Parent) ("sessions\{0}-bench-{1}" -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $Label)
New-Item -ItemType Directory -Force $dir | Out-Null

function Get-Seconds($ms) { if ($null -ne $ms) { $ms / 1000 } }

$metrics = [ordered]@{
    main_menu_s   = { param($r) Get-Seconds $r.startup.main_menu_ms }
    load_s        = { param($r) Get-Seconds $r.load_ms }
    generate_s    = { param($r) Get-Seconds $r.generate_ms }
    tick_mean_ms  = { param($r) $r.ticks.tick_mean_ms }
    tps           = { param($r) $r.ticks.tps }
    fps           = { param($r) $r.ticks.fps }
    frame_p50_ms  = { param($r) $r.ticks.frame_p50_ms }
    frame_p99_ms  = { param($r) $r.ticks.frame_p99_ms }
    frame_max_ms  = { param($r) $r.ticks.frame_max_ms }
    alloc_kb_tick = { param($r) if ($r.ticks.ticks) { $r.ticks.alloc_mb * 1024 / $r.ticks.ticks } }
    gc_pause_ms   = { param($r) $r.ticks.gc_pause_ms }
    save_s        = { param($r) Get-Seconds $r.save_ms }
    tick_max_ms    = { param($r) $r.tick_timing.ticks.max_ms }
    tick_p99_ms    = { param($r) $r.tick_timing.ticks.p99_ms }
    tick_mean_us   = { param($r) $r.tick_timing.ticks.mean_us }
    ticks_over_4ms = { param($r) $r.tick_timing.ticks.over_4ms }
    ab_off_tick_ms = { param($r) $r.ab.off.tick_mean_ms }
    ab_on_tick_ms  = { param($r) $r.ab.on.tick_mean_ms }
    ab_off_tps     = { param($r) $r.ab.off.tps }
    ab_on_tps      = { param($r) $r.ab.on.tps }
    errors        = { param($r) $r.error_count }
}

function Invoke-Run([int]$index, [hashtable]$optimizations, [string[]]$variantArgs) {
    $name = 'run{0:00}' -f $index
    $request = Join-Path $dir "$name.json"
    $out = Join-Path $dir "$name.result.json"
    $body = [ordered]@{
        out = $out; mode = $Mode; save = $Save; ticks = $Ticks; warmupTicks = $WarmupTicks; maxSeconds = $MaxSeconds
        raidPoints = $RaidPoints; colonists = $Colonists; animals = $Animals; itemStacks = $ItemStacks; stockpileSize = $StockpileSize; mapSize = $MapSize; ageTicks = $AgeTicks
        optimizations = $optimizations; profiler = [bool]$Profiler
    }
    if ($ProfilerScope) { $body.profilerModTargets = $ProfilerScope -eq 'mods' }
    if ($ProfilerAllocations) { $body.profilerAllocations = $true }
    if ($Verify) { $body.verify = $true }
    if ($TimedMethods) { $body.timedMethods = @($TimedMethods | ForEach-Object { $_ -split ',' } | Where-Object { $_ }) }
    if ($ProfilerTargets) { $body.profilerTargets = @($ProfilerTargets | ForEach-Object { $_ -split ',' } | Where-Object { $_ }) }
    if ($AbToggle) { $body.abToggle = $AbToggle; $body.abBlocks = $AbBlocks }
    $body | ConvertTo-Json | Set-Content -Encoding utf8 $request
    $arguments = @("-perfbench=$request", '-NoCrashDialog')
    if (-not $ShowWindow) { $arguments += '-NoWindow' }
    $arguments += @($ExtraArgs) + @($variantArgs) | Where-Object { $_ }
    if ($Trace) {
        $process = Start-Process -PassThru -NoNewWindow -FilePath (Join-Path $tools 'dotnet-trace.exe') -ArgumentList (@(
            'collect', '--profile', 'dotnet-sampled-thread-time', '--format', 'speedscope', '-o', (Join-Path $dir "$name.nettrace"), '--', "`"$game`"") + $arguments)
    } else {
        $process = Start-Process -PassThru -FilePath $game -ArgumentList $arguments `
            -RedirectStandardOutput (Join-Path $dir "$name.stdout.log") -RedirectStandardError (Join-Path $dir "$name.stderr.log")
    }
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    if ($TraceMeasure) {
        $marker = "$out.measuring"
        $live = $null
        do {
            Start-Sleep -Milliseconds 500
            $live = Get-CimInstance Win32_Process -Filter "Name='RimWorld.exe'" | Where-Object { $_.ExecutablePath -and ((Resolve-Path $_.ExecutablePath).Path -eq (Resolve-Path $game).Path) } | Select-Object -First 1
        } while ($live -and -not (Test-Path $marker) -and (Get-Date) -lt $deadline)
        if ($live -and (Test-Path $marker)) {
            Write-Output "    tracing pid $($live.ProcessId) for $TraceSeconds s"
            & (Join-Path $tools 'dotnet-trace.exe') collect -p $live.ProcessId --profile dotnet-sampled-thread-time --format speedscope `
                --duration ([TimeSpan]::FromSeconds($TraceSeconds).ToString('dd\:hh\:mm\:ss')) -o (Join-Path $dir "$name.nettrace") *> (Join-Path $dir "$name.trace.log")
        }
    }
    while ($process.WaitForExit([int][math]::Max(0, ($deadline - (Get-Date)).TotalMilliseconds))) {
        $next = Get-CimInstance Win32_Process -Filter "Name='RimWorld.exe'" | Where-Object { $_.CommandLine -match "-waitforexitingpid=$($process.Id)\b" } | Select-Object -First 1
        if (-not $next) { break }
        Write-Output "    game $($process.Id) restarted itself as $($next.ProcessId), following"
        $process = Get-Process -Id $next.ProcessId
    }
    if (-not $process.HasExited) {
        Get-CimInstance Win32_Process -Filter "Name='RimWorld.exe'" | Where-Object { $_.ExecutablePath -and ((Resolve-Path $_.ExecutablePath).Path -eq (Resolve-Path $game).Path) } |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
        $process.WaitForExit()
        Write-Warning "$name timed out after $TimeoutMinutes minutes"
    }
    if (-not $SaveData) { Copy-Item (Join-Path $data 'Logs\Player.log') (Join-Path $dir "$name.Player.log") -ErrorAction SilentlyContinue }
    if (-not (Test-Path $out)) {
        Write-Warning ("$name wrote no result (exit code {0:X8}); see $name.Player.log and $name.stderr.log" -f $process.ExitCode)
        $stderr = Join-Path $dir "$name.stderr.log"
        if (Test-Path $stderr) { Get-Content $stderr -Tail 15 | ForEach-Object { Write-Host "    $_" } }
        return $null
    }
    $result = Get-Content -Raw $out | ConvertFrom-Json
    if ($result.error) { Write-Warning "$name failed: $($result.error.Split("`n")[0])" }
    if ($result.error_count) { Write-Host "    $($result.error_count) errors logged, first: $(@($result.error_texts)[0].Split("`n")[0])" }
    return $result
}

function Get-Median([double[]]$values) {
    $sorted = $values | Sort-Object
    if ($sorted.Count -eq 0) { return $null }
    if ($sorted.Count % 2) { return $sorted[[int][math]::Floor($sorted.Count / 2)] }
    return ($sorted[$sorted.Count / 2 - 1] + $sorted[$sorted.Count / 2]) / 2
}

$groups = [ordered]@{}
$index = 0
for ($i = 1; $i -le $Runs; $i++) {
    $variants = if ($Toggle) { @("$Toggle=off", "$Toggle=on") } elseif ($ToggleArg) { @('base', ($ToggleArg -join ' ')) } else { @('run') }
    if ($variants.Count -gt 1 -and $i % 2 -eq 0) { [array]::Reverse($variants) }
    foreach ($variant in $variants) {
        $optimizations = @{}
        $On | ForEach-Object { $optimizations[$_] = $true }
        $Off | ForEach-Object { $optimizations[$_] = $false }
        if ($Toggle) { $optimizations[$Toggle] = $variant.EndsWith('=on') }
        $variantArgs = if ($ToggleArg -and $variant -ne 'base') { $ToggleArg } else { @() }
        $index++
        Write-Output "[$index] $variant"
        $result = Invoke-Run $index $optimizations $variantArgs
        if (-not $groups.Contains($variant)) { $groups[$variant] = [System.Collections.Generic.List[object]]::new() }
        if (-not $result -or $result.error) {
            Write-Warning 'stopping: a failed run would fail the same way again'
            break
        }
        $groups[$variant].Add($result)
    }
    if (-not $result -or $result.error) { break }
}

$summary = foreach ($metric in $metrics.Keys) {
    $row = [ordered]@{ metric = $metric }
    $any = $false
    foreach ($variant in $groups.Keys) {
        $values = @($groups[$variant] | ForEach-Object { & $metrics[$metric] $_ } | Where-Object { $null -ne $_ })
        $median = if ($values.Count) { Get-Median $values } else { $null }
        if ($null -ne $median) { $any = $true }
        $row[$variant] = if ($null -ne $median) { [math]::Round($median, 3) } else { '' }
    }
    if ($any) { [pscustomobject]$row }
}
$summary | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $dir 'summary.json')
$summary | Format-Table -AutoSize | Out-String -Width 200
Write-Output ("runs kept: " + (($groups.Keys | ForEach-Object { "$_ $($groups[$_].Count)" }) -join ', '))
Write-Output "bench saved to $dir"
