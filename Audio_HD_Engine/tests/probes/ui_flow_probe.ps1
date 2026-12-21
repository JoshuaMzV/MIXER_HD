# Sonda de F4.2: la UI lanza el motor, se mata la UI con taskkill /F y el audio debe seguir.
$ui = "E:\Proyectos\Audio_HD\Audio_HD_Native\bin\Release\net9.0-windows\Audio_HD.exe"
function Invoke-Engine([string]$line) {
    $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut)
    $c.Connect(3000)
    $w = New-Object System.IO.StreamWriter($c); $w.AutoFlush = $true; $r = New-Object System.IO.StreamReader($c)
    $w.Write($line + "`n"); $reply = $r.ReadLine(); $c.Dispose(); return $reply
}
function Show-State($tag) {
    $s = Invoke-Engine '{"version":1,"cmd":"get_state"}' | ConvertFrom-Json
    foreach ($k in 'game_route','mic_route') {
        $r = $s.$k
        "{0} {1}: active={2} state={3} underruns={4} hard_gaps={5} concealed={6} p50={7} err='{8}' in='{9}'" -f $tag, $k, $r.active, $r.device_state, $r.underruns, $r.hard_gaps, $r.concealed_events, $r.engine_p50_ms, $r.last_error, $r.input
    }
}
$p = Start-Process $ui -PassThru
Start-Sleep 8
$eng = Get-Process AudioHD.Engine -ErrorAction SilentlyContinue
"motor lanzado por la UI: " + ($null -ne $eng) + " pid=" + ($eng.Id -join ',')
Show-State "con UI"
taskkill /F /PID $p.Id | Out-Null
"UI matada; esperando 60 s"
Start-Sleep 60
"motor sigue vivo: " + ($null -ne (Get-Process -Id $eng.Id -ErrorAction SilentlyContinue))
Show-State "sin UI"
$e = Get-Process -Id $eng.Id; "RAM: WS {0:N1} MB, privada {1:N1} MB" -f ($e.WorkingSet64/1MB), ($e.PrivateMemorySize64/1MB)
