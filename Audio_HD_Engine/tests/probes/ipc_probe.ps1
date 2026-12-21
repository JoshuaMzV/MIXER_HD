# Sonda de F4: protocolo, robustez y desconexión abrupta contra el motor en marcha.
$ErrorActionPreference = 'Stop'
$dir = Split-Path $MyInvocation.MyCommand.Path
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $dir '..\..\..'))
$exe = Join-Path $repoRoot 'dist_standalone\AudioHD.Engine.exe'
$log = Join-Path $dir "engine.txt"
$startedByProbe = $false
$p = Get-Process -Name 'AudioHD.Engine' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($p) {
    "Motor ya activo (PID=$($p.Id)); conectando sin lanzar otro."
} else {
    if (-not (Test-Path $exe)) {
        throw "No hay motor activo y no se encontró $exe"
    }
    $p = Start-Process $exe -ArgumentList '--game','--input','"CABLE-A Output"','--output','HyperX','--game-only','--seconds','45' -RedirectStandardOutput $log -PassThru -WindowStyle Hidden
    $startedByProbe = $true
    Start-Sleep -Seconds 3
}

function Send-Line($pipe, $text) {
    $w = New-Object System.IO.StreamWriter($pipe); $w.AutoFlush = $true; $w.NewLine = "`n"
    $r = New-Object System.IO.StreamReader($pipe)
    $w.WriteLine($text); return $r.ReadLine()
}
function Connect() {
    $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut)
    $c.Connect(2000); return $c
}

$c = Connect
"get_state     -> " + (Send-Line $c '{"version":1,"cmd":"get_state"}')
"malformado    -> " + (Send-Line $c 'esto no es json')
"cmd en valor  -> " + (Send-Line $c '{"version":1,"cmd":"load_preset","preset":"\"cmd\":\"shutdown\""}')
"trim NaN      -> " + (Send-Line $c '{"version":1,"cmd":"set_param","target":"game","name":"trim","value":nan}')
"footsteps 1e9 -> " + (Send-Line $c '{"version":1,"cmd":"set_param","target":"game","name":"footsteps","value":1e9}')
"get_state     -> " + (Send-Line $c '{"version":1,"cmd":"get_state"}')

# Segundo cliente mientras el primero sigue conectado.
try { $c2 = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut); $c2.Connect(1500); "segundo cliente: conectado"; $c2.Dispose() } catch { "segundo cliente: " + $_.Exception.Message }

# Cambios de preset en caliente (reconstruyen la cadena en el hilo de audio).
foreach ($i in 1..10) { $pr = @('immersive','competitive-fps','music-flat')[$i % 3]; $null = Send-Line $c ('{"version":1,"cmd":"load_preset","preset":"' + $pr + '"}'); Start-Sleep -Milliseconds 400 }
$null = Send-Line $c '{"version":1,"cmd":"set_param","target":"game","name":"footsteps","value":50}'

# Cliente que manda 4 MB sin salto de línea y desconecta: ¿crece la memoria del motor?
$before = (Get-Process -Id $p.Id).PrivateMemorySize64
$c.Dispose()
$big = Connect
$bytes = [System.Text.Encoding]::ASCII.GetBytes(('x' * 1MB))
foreach ($i in 1..4) { $big.Write($bytes, 0, $bytes.Length) }
Start-Sleep -Milliseconds 500
$during = (Get-Process -Id $p.Id).PrivateMemorySize64
$big.Dispose()
"memoria privada antes/durante: {0:N1} / {1:N1} MB" -f ($before/1MB), ($during/1MB)

# Desconexión abrupta: proceso cliente que se mata con el pipe abierto.
$killer = Start-Process powershell -ArgumentList '-NoProfile','-Command','$c=New-Object System.IO.Pipes.NamedPipeClientStream(".","AudioHD.Engine",[System.IO.Pipes.PipeDirection]::InOut);$c.Connect(2000);Start-Sleep 30' -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 2; Stop-Process -Id $killer.Id -Force; Start-Sleep -Seconds 1
$c3 = Connect
"tras matar cliente -> " + (Send-Line $c3 '{"version":1,"cmd":"get_state"}')
$c3.Dispose()
if ($startedByProbe) {
    $p.WaitForExit()
    "exit=" + $p.ExitCode
    Get-Content $log | Select-String 'RESULT|UNDERRUN'
} else {
    "Sonda completada contra motor existente (PID=$($p.Id)); no se detuvo el motor."
}
