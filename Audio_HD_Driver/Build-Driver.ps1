param(
    [string]$Cache = (Join-Path $PSScriptRoot '../Audio_HD_Native/obj/sonda-driver')
)

$ErrorActionPreference = 'Stop'
$sdk = '10.0.28000.0'
$sdkPackage = '10.0.28000.2957'
$wdkPackage = '10.0.28000.2526'
$revision = 'd49bb7d72f3651952b2b6e4ad28d14fe2247eb69'

if (-not (Test-Path -LiteralPath $Cache)) {
    New-Item -ItemType Directory -Path $Cache | Out-Null
}
$Cache = (Resolve-Path -LiteralPath $Cache).Path

function Get-PackageFile($Url, $Name) {
    $file = Join-Path $Cache $Name
    if (Test-Path -LiteralPath $file) { return }

    $partial = "$file.partial"
    curl.exe --fail --show-error --location --silent --output $partial $Url
    if ($LASTEXITCODE -ne 0) { throw "No se pudo descargar $Name." }
    Move-Item -LiteralPath $partial -Destination $file
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Se requiere Visual Studio 2026 con la carga de trabajo de C++ de escritorio.' }
$msbuild = Join-Path $vs 'MSBuild/Current/Bin/amd64/MSBuild.exe'

Get-PackageFile "https://codeload.github.com/microsoft/Windows-driver-samples/zip/$revision" 'sysvad.zip'
$feed = 'https://api.nuget.org/v3-flatcontainer'
foreach ($package in 'microsoft.windows.sdk.cpp', 'microsoft.windows.sdk.cpp.x64') {
    Get-PackageFile "$feed/$package/$sdkPackage/$package.$sdkPackage.nupkg" "$package.nupkg"
}
$package = 'microsoft.windows.wdk.x64'
Get-PackageFile "$feed/$package/$wdkPackage/$package.$wdkPackage.nupkg" 'wdk-x64.nupkg'

$prepare = Join-Path $PSScriptRoot 'prepare_sysvad.py'
$kit = (Join-Path $Cache 'toolchain') + '\'
$stamp = Join-Path $Cache "toolchain-$sdkPackage-$wdkPackage.ready"
if (-not (Test-Path -LiteralPath $stamp)) {
    python $prepare --toolchain $Cache
    if ($LASTEXITCODE -ne 0) { throw 'Falló la preparación del SDK y el WDK.' }
    New-Item -ItemType File -Path $stamp | Out-Null
}

$source = Join-Path $Cache ('build-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
python $prepare (Join-Path $Cache 'sysvad.zip') $source
if ($LASTEXITCODE -ne 0) { throw 'Falló la preparación del código de SysVAD.' }

$sysvad = Join-Path $source 'audio/sysvad'
$buildArgs = @('/p:Configuration=Release', '/p:Platform=x64', "/p:WindowsTargetPlatformVersion=$sdk",
    "/p:WDKBuildFolder=$sdk", "/p:WDKContentRoot=$kit", "/p:WindowsSdkDir=$kit", '/p:WDK_NuGet=true',
    "/p:InfToolPath=${kit}bin/$sdk/x64", '/p:InfToolArchitecture=Native64Bit',
    '/p:SpectreMitigation=false', '/p:SignMode=Off', '/nologo', '/v:minimal')
foreach ($project in 'EndpointsCommon/EndpointsCommon.vcxproj', 'TabletAudioSample/TabletAudioSample.vcxproj') {
    & $msbuild (Join-Path $sysvad $project) @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Falló la compilación de $project." }
}

$output = Join-Path $sysvad 'TabletAudioSample/x64/Release'
$package = Join-Path $source 'package-unsigned'
New-Item -ItemType Directory -Path $package | Out-Null
Copy-Item -LiteralPath (Join-Path $output 'SondaCable.sys'), (Join-Path $output 'SondaCable.inf'), (Join-Path $source 'LICENSE') -Destination $package

$catalog = Join-Path $kit "bin/$sdk/x86/Inf2Cat.exe"
& $catalog "/driver:$package" /os:10_NI_X64,10_GE_X64 /uselocaltime
if ($LASTEXITCODE -ne 0) { throw 'Falló la validación del manifiesto o la generación del catálogo.' }

Get-ChildItem -LiteralPath $package -File | Select-Object -ExpandProperty FullName
