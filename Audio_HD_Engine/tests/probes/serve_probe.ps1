# Sonda de F4.1: modo servicio con las dos rutas, presets en caliente, segundo servidor y cliente matado.
$exe = "E:\Proyectos\Audio_HD\Audio_HD_Engine\build-f3\AudioHD.Engine.exe"
$dir = Split-Path $MyInvocation.MyCommand.Path
$p = Start-Process $exe -ArgumentList '--serve' -RedirectStandardOutput "$dir\serve.txt" -RedirectStandardError "$dir\serve_err.txt" -PassThru -WindowStyle Hidden
Start-Sleep 2

function Invoke-Engine([string]$line) {
    $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut)
    $c.Connect(3000)
    $w = New-Object System.IO.StreamWriter($c); $w.AutoFlush = $true; $r = New-Object System.IO.StreamReader($c)
    $w.Write($line + "`n"); $reply = $r.ReadLine(); $c.Dispose(); return $reply
}

$second = Start-Process $exe -ArgumentList '--serve' -RedirectStandardOutput "$dir\serve2.txt" -RedirectStandardError "$dir\serve2_err.txt" -PassThru -WindowStyle Hidden
Start-Sleep 2
"segundo --serve vivo tras 2 s: " + (-not $second.HasExited) + " (exit=" + $second.ExitCode + ")"
if (-not $second.HasExited) { Stop-Process -Id $second.Id -Force }

"start game -> " + (Invoke-Engine '{"version":1,"cmd":"start_route","route":"game","input":"CABLE-A Output","output":"HyperX","preset":"competitive-fps"}')
"start mic  -> " + (Invoke-Engine '{"version":1,"cmd":"start_route","route":"mic","input":"JBL","output":"CABLE Input"}')
Start-Sleep 4
"state      -> " + (Invoke-Engine '{"version":1,"cmd":"get_state"}')

# Cliente matado a mitad de conexión.
$hold = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut); $hold.Connect(3000)
$job = Start-Job { $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut); $c.Connect(3000); Start-Sleep 30 }
Start-Sleep 2; Stop-Job $job; Remove-Job $job -Force; $hold.Dispose()

foreach ($i in 1..10) { $pr = @('immersive','competitive-fps','music-flat')[$i % 3]; $null = Invoke-Engine ('{"version":1,"cmd":"load_preset","preset":"' + $pr + '"}'); Start-Sleep -Milliseconds 1000 }
$mem1 = (Get-Process -Id $p.Id)
Start-Sleep 40
"tras 60 s  -> " + (Invoke-Engine '{"version":1,"cmd":"get_state"}')
"RAM: WS {0:N1} MB, privada {1:N1} MB, hilos {2}" -f ($mem1.WorkingSet64/1MB), ($mem1.PrivateMemorySize64/1MB), $mem1.Threads.Count
"stop game  -> " + (Invoke-Engine '{"version":1,"cmd":"stop_route","route":"game"}')
"stop mic   -> " + (Invoke-Engine '{"version":1,"cmd":"stop_route","route":"mic"}')
Start-Sleep 2
"shutdown   -> " + (Invoke-Engine '{"version":1,"cmd":"shutdown"}')
$p.WaitForExit(10000) | Out-Null
"exit servicio: " + $p.HasExited + " code=" + $p.ExitCode
"--- salida del servicio ---"
Get-Content "$dir\serve.txt" | Select-String 'RESULT|UNDERRUN|rror|Ruta|route' | ForEach-Object { $_.Line.Substring(0, [Math]::Min(400, $_.Line.Length)) }
Get-Content "$dir\serve_err.txt" | Select-Object -First 10
