param(
    [Parameter(Mandatory)][string]$Engine,
    [Parameter(Mandatory)][string]$InputDevice,
    [string]$OutputDevice = 'CABLE Input',
    [ValidateRange(10, 600)][int]$Seconds = 30,
    [switch]$F22Acceptance,
    [switch]$F23Acceptance,
    [switch]$SoakWithDiscord,
    [switch]$DiscordInBrowser
)

$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $Engine).Path
if ($F22Acceptance -and $F23Acceptance) { throw 'Selecciona una sola versión de la prueba de aceptación.' }
function Has-Discord {
    return [bool](Get-Process -Name Discord,DiscordPTB,DiscordCanary -ErrorAction SilentlyContinue)
}
if ($SoakWithDiscord -and !$DiscordInBrowser -and !(Has-Discord)) {
    throw 'Abre Discord y entra a una llamada real para ejecutar la prueba de dos horas.'
}

function Measure-Route([int]$Duration, [bool]$Reference, [bool]$WatchDiscord, [bool]$CollectCounters = $false) {
    $spec = [Diagnostics.ProcessStartInfo]::new()
    $spec.FileName = $binary
    $spec.WorkingDirectory = Split-Path -Parent $binary
    $spec.UseShellExecute = $false
    $spec.CreateNoWindow = $true
    $spec.RedirectStandardOutput = $true
    $spec.RedirectStandardError = $true
    $spec.StandardOutputEncoding = [Text.Encoding]::UTF8
    foreach ($arg in '--run','--input',$InputDevice,'--output',$OutputDevice,'--seconds',"$Duration") {
        $spec.ArgumentList.Add($arg)
    }
    if ($Reference) { $spec.ArgumentList.Add('--latency-reference') }

    $process = [Diagnostics.Process]::Start($spec)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        while (!$process.WaitForExit(1000)) {
            if ($WatchDiscord -and !(Has-Discord)) { throw 'Discord se cerró durante la prueba.' }
        }
        $report = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        Write-Host $report
        $exitCode = $process.ExitCode
        if ($exitCode -ne 0 -and (!$CollectCounters -or $exitCode -ne 1 -or $errors.Trim())) {
            throw "La ruta WASAPI terminó con código $exitCode. $errors"
        }

        $line = ($report -split "\r?\n" | Where-Object { $_ -like 'RESULT *' } | Select-Object -Last 1)
        if (!$line) { throw 'Faltan los contadores del motor.' }
        $stats = @{}
        foreach ($cell in ($line -split ' ' | Select-Object -Skip 1)) {
            $key, $value = $cell -split '=', 2
            $number = [double]::Parse($value, [Globalization.CultureInfo]::InvariantCulture)
            if (![double]::IsFinite($number)) { throw "Métrica inválida: $key." }
            $stats[$key] = $number
        }
        foreach ($key in 'seconds','cpu_core_percent','underruns','overruns','capture_gaps','dsp_drops',
                         'apm_errors','timing_samples','input_to_render_p95_ms','mmcss_io','mmcss_dsp') {
            if (!$stats.ContainsKey($key)) { throw "Falta la métrica $key." }
        }
        if ($stats.seconds -lt $Duration -or $stats.timing_samples -lt 1 -or $stats.input_to_render_p95_ms -lt 0) {
            throw 'La medición quedó incompleta.'
        }
        if ($CollectCounters -and !$stats.ContainsKey('startup_underruns')) {
            throw 'Falta el contador de underruns del primer segundo.'
        }
        if ($exitCode -ne 0 -and !($stats.underruns -or $stats.overruns -or $stats.capture_gaps -or
                                   $stats.dsp_drops -or $stats.apm_errors -or !$stats.mmcss_io -or !$stats.mmcss_dsp)) {
            throw "La ruta WASAPI terminó con código $exitCode sin incidentes identificados en el informe."
        }
        $stats.exit_code = $exitCode
        return $stats
    } finally {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Assert-F23Route($Stats, [switch]$Reference) {
    foreach ($key in 'startup_underruns','recovered_underruns','warmup_blocks','rendered_frames','dsp_blocks',
                     'dsp_cycle_samples','dsp_block_p50_ms','dsp_block_p99_ms','dsp_block_max_ms',
                     'dsp_block_p50_cycles','dsp_block_p99_cycles','dsp_block_max_cycles') {
        if (!$Stats.ContainsKey($key) -or $Stats[$key] -lt 0) { throw "Métrica de F2.3 ausente o inválida: $key." }
    }
    if ($Stats.overruns -or $Stats.capture_gaps -or $Stats.dsp_drops -or $Stats.apm_errors -or
        !$Stats.rendered_frames -or !$Stats.mmcss_io -or !$Stats.mmcss_dsp) {
        throw 'WASAPI reportó un fallo de captura, entrega o prioridad. Consulta RESULT.'
    }
    $incidents = $Stats.underruns + $Stats.startup_underruns
    if ($incidents -ne $Stats.recovered_underruns) { throw 'Hubo underruns sin recuperación completa con fundido.' }
    if ($Reference) {
        if ($incidents -or $Stats.warmup_blocks -or $Stats.dsp_blocks -or $Stats.dsp_cycle_samples) {
            throw 'La referencia requiere una ruta sin DSP y sin incidentes.'
        }
        return
    }
    if ($Stats.warmup_blocks -ne 10 -or $Stats.dsp_blocks -le 0 -or $Stats.dsp_cycle_samples -ne $Stats.dsp_blocks -or
        $Stats.dsp_block_max_cycles -le 0 -or $Stats.dsp_block_max_ms -le 0) {
        throw 'El calentamiento o la instrumentación de los bloques DSP quedaron incompletos.'
    }
    if ($Stats.dsp_block_p99_ms -gt 2 -or $Stats.dsp_block_max_ms -gt 5) {
        throw "El DSP excedió su presupuesto por bloque (p99 $($Stats.dsp_block_p99_ms) ms, máximo $($Stats.dsp_block_max_ms) ms)."
    }
}

$latencyLimitMs = 30
$cpuLimitPercent = 3
if ($F22Acceptance) {
    Write-Host "Referencia WASAPI sin DSP durante $Seconds s"
    $baseline = Measure-Route $Seconds $true $false $true
    Write-Host ('La referencia terminó con código {0} y p95 de {1:F3} ms.' -f
                $baseline.exit_code, $baseline.input_to_render_p95_ms)

    $cpuSamples = @()
    $anyFailed = $false
    for ($run = 1; $run -le 5; ++$run) {
        Write-Host "Corrida $run/5 con DSP durante 60 s"
        try {
            $active = Measure-Route 60 $false $false $true
        } catch {
            Write-Warning "Corrida $run incompleta. $($_.Exception.Message)"
            $anyFailed = $true
            continue
        }
        $added = $active.input_to_render_p95_ms - $baseline.input_to_render_p95_ms
        $cpuSamples += $active.cpu_core_percent
        Write-Host (('Corrida {0}/5 con {1} underruns tras el primer segundo, {2} al inicio, ' +
                     'delta p95 de {3:F3} ms, CPU de {4:F3} % de un núcleo y código de salida {5}.') -f
                    $run, $active.underruns, $active.startup_underruns, $added, $active.cpu_core_percent, $active.exit_code)
        if ($active.underruns -ne 0 -or $added -gt $latencyLimitMs) { $anyFailed = $true }
    }
    if ($cpuSamples.Count -ne 5) { throw "Solo se obtuvieron $($cpuSamples.Count) de 5 corridas completas." }
    $medianCpu = ($cpuSamples | Sort-Object)[2]
    Write-Host ('Mediana de CPU de las cinco corridas de {0:F3} % de un núcleo.' -f $medianCpu)
    if ($anyFailed -or $medianCpu -gt $cpuLimitPercent) {
        throw 'Las cinco corridas no cumplen los criterios de underruns, latencia añadida o CPU de F2.2.'
    }
} else {
    $baseline = Measure-Route $Seconds $true $false $true
    Assert-F23Route $baseline -Reference
    Write-Host ('Referencia sin DSP con p95 de {0:F3} ms.' -f $baseline.input_to_render_p95_ms)

    $runCount = if ($F23Acceptance) { 5 } else { 1 }
    $duration = if ($F23Acceptance) { 60 } else { $Seconds }
    $totalUnderruns = 0
    $failed = $false
    for ($run = 1; $run -le $runCount; ++$run) {
        Write-Host "Corrida $run/$runCount con DSP durante $duration s"
        try {
            $active = Measure-Route $duration $false $false $true
            $totalUnderruns += $active.underruns + $active.startup_underruns
            $added = $active.input_to_render_p95_ms - $baseline.input_to_render_p95_ms
            Write-Host ('Delta p95 {0:F3} ms. Bloque DSP p50 {1:F3} ms, p99 {2:F3} ms y máximo {3:F3} ms.' -f
                $added, $active.dsp_block_p50_ms, $active.dsp_block_p99_ms, $active.dsp_block_max_ms)
            Assert-F23Route $active
            if ($added -gt $latencyLimitMs) { throw "El delta p95 supera $latencyLimitMs ms." }
        } catch {
            Write-Warning "Corrida $run rechazada. $($_.Exception.Message)"
            $failed = $true
        }
    }
    Write-Host "Underruns en las $runCount corridas, incluido el arranque: $totalUnderruns."
    if ($failed -or $totalUnderruns -gt 1) { throw 'La ruta no alcanzó los criterios de F2.3.' }
}
if ($SoakWithDiscord) {
    $soak = Measure-Route 7200 $false (!$DiscordInBrowser) $true
    Assert-F23Route $soak
    if ($soak.recovered_underruns -gt 2) { throw 'La llamada superó dos underruns recuperados.' }
    Write-Host "Llamada de dos horas completada con $($soak.recovered_underruns) underruns recuperados. Falta confirmar la escucha de los participantes."
}
