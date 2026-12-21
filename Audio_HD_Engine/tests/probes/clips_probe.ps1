# Sonda C0 para AudioHD.Clips.exe (Named Pipe \\.\pipe\audiohd_clips)
$ErrorActionPreference = 'Stop'

function Send-ClipsCmd([string]$json) {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'audiohd_clips', [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(2000)
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $w = New-Object System.IO.StreamWriter($pipe, $utf8); $w.AutoFlush = $true; $w.NewLine = "`n"
        $r = New-Object System.IO.StreamReader($pipe, $utf8)
        $w.WriteLine($json)
        return $r.ReadLine()
    } finally {
        $pipe.Dispose()
    }
}

"get_state  -> " + (Send-ClipsCmd '{"version":1,"cmd":"get_state"}')
"set_config -> " + (Send-ClipsCmd '{"version":1,"cmd":"set_config","preset":"discord_20mb","duration_s":30,"bitrate_kbps":4800,"fps":60}')
"arm        -> " + (Send-ClipsCmd '{"version":1,"cmd":"arm"}')
Start-Sleep -Seconds 2
"get_state  -> " + (Send-ClipsCmd '{"version":1,"cmd":"get_state"}')
"save_clip  -> " + (Send-ClipsCmd '{"version":1,"cmd":"save_clip"}')
"disarm     -> " + (Send-ClipsCmd '{"version":1,"cmd":"disarm"}')
"get_state  -> " + (Send-ClipsCmd '{"version":1,"cmd":"get_state"}')
