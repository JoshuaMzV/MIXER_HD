$exe = "d:\Proyectos\Audio_HD\dist_standalone\AudioHD.Studio.exe"
$p = Start-Process $exe -PassThru
Start-Sleep -Seconds 1

$pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "audiohd_studio", [System.IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(3000)
$sw = New-Object System.IO.StreamWriter($pipe); $sw.AutoFlush = $true
$sr = New-Object System.IO.StreamReader($pipe)

$cmds = @(
    '{"cmd":"list_windows"}',
    '{"cmd":"create_scene","name":"EscenaTest"}',
    '{"cmd":"add_layer","scene":"EscenaTest","layer":{"id":"l1","kind":"monitor","source":"0","x":0,"y":0,"w":1920,"h":1080,"opacity":1,"z":0,"visible":true}}',
    '{"cmd":"add_layer","scene":"EscenaTest","layer":{"id":"l2","kind":"color","source":"#FF7A1A","x":20,"y":20,"w":100,"h":100,"opacity":0.8,"z":1,"visible":true}}',
    '{"cmd":"add_layer","scene":"EscenaTest","layer":{"id":"l3","kind":"text","source":"Audio HD","x":140,"y":30,"w":300,"h":44,"opacity":1,"z":2,"visible":true}}',
    '{"cmd":"update_layer","scene":"EscenaTest","id":"l2","x":50,"y":50}',
    '{"cmd":"set_active_scene","name":"EscenaTest","transition":"fade"}',
    '{"cmd":"start_recording","path":"C:\\Users\\joshu\\Videos\\AudioHD_Tests\\pipe_test.mp4","res":1080,"fps":60,"bitrate_kbps":12000}',
    '{"cmd":"get_state"}',
    '{"cmd":"stop_recording"}',
    '{"cmd":"shutdown"}'
)

foreach ($c in $cmds) {
    $sw.WriteLine($c)
    $r = $sr.ReadLine()
    Write-Output "$c => $r"
}
$pipe.Dispose()
$p.WaitForExit(3000) | Out-Null
