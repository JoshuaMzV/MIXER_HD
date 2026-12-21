# Envía set_param target="game" al motor AudioHD.Engine ya en ejecución.
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('bass', 'clarity', 'footsteps', 'gunshots', 'jumpscare')]
    [string]$Name,
    [Parameter(Mandatory = $true)]
    [ValidateRange(0, 100)]
    [double]$Value
)

$ErrorActionPreference = 'Stop'
$pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'AudioHD.Engine', [System.IO.Pipes.PipeDirection]::InOut)
try {
    $pipe.Connect(2000)
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $w = New-Object System.IO.StreamWriter($pipe, $utf8); $w.AutoFlush = $true; $w.NewLine = "`n"
    $r = New-Object System.IO.StreamReader($pipe, $utf8)
    $cmd = ('{"version":1,"cmd":"set_param","target":"game","name":"' + $Name + '","value":' + $Value.ToString([System.Globalization.CultureInfo]::InvariantCulture) + '}')
    $w.WriteLine($cmd)
    Write-Output ("SET  -> " + $r.ReadLine())
    $w.WriteLine('{"version":1,"cmd":"get_state"}')
    Write-Output ("STATE-> " + $r.ReadLine())
} finally {
    $pipe.Dispose()
}
