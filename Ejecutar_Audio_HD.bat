@echo off
title Audio_HD - Tactical Sound Optimizer
cd /d "%~dp0"

if exist "dist_standalone\Audio_HD.exe" (
    start "" "dist_standalone\Audio_HD.exe"
    exit
)

if exist "bin\Audio_HD.exe" (
    start "" "bin\Audio_HD.exe"
    exit
)

echo Compilando ejecutable nativo...
dotnet publish "Audio_HD_Native\Audio_HD.csproj" -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -o "dist_standalone"
start "" "dist_standalone\Audio_HD.exe"
