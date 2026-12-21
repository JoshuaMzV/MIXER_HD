$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$deps = Join-Path $root 'third_party/cache'
New-Item -ItemType Directory -Path $deps -Force | Out-Null

function Get-VerifiedArchive($Url, $File, $Hash) {
    if (!(Test-Path -LiteralPath $File)) {
        $partial = "$File.download"
        & curl.exe --fail --silent --show-error --location $Url --output $partial
        if ($LASTEXITCODE -ne 0) { throw "No se pudo descargar $Url" }
        if ((Get-FileHash -LiteralPath $partial).Hash -ne $Hash) { throw "Hash incorrecto: $Url" }
        Move-Item -LiteralPath $partial -Destination $File -Force
    }
    if ((Get-FileHash -LiteralPath $File).Hash -ne $Hash) { throw "Hash incorrecto: $File" }
}

$rnnoise = Join-Path $deps 'rnnoise-v0.2.tar.gz'
$model = Join-Path $deps 'model.tar.gz'
$apm = Join-Path $deps 'apm.zip'
Get-VerifiedArchive 'https://codeload.github.com/xiph/rnnoise/tar.gz/refs/tags/v0.2' $rnnoise 'E4A17EB1493B7551F9F7781D2ACC67B8847D6ED7C4B64DB0FD62C017021AE1EC'
Get-VerifiedArchive 'https://media.xiph.org/rnnoise/models/rnnoise_data-0b50c45.tar.gz' $model '4AC81C5C0884EC4BD5907026AAAE16209B7B76CD9D7F71AF582094A2F98F4B43'
Get-VerifiedArchive 'https://github.com/Sqhh99/webrtc-audio-processing/releases/download/m155.8059.4.0/webrtc-audio-processing.windows_x86_64.zip' $apm 'FD726EED6FAB2BED563A05C132361D3308175F5D1B73E28B5B14DF8434B10777'
