@echo off
title Audio_HD - Compilador Nativo de Windows
cd /d "%~dp0"
echo ===================================================
echo   Compilando Audio_HD a Ejecutable Nativo Standalone
echo ===================================================
echo.
set "DOTNET_CMD=dotnet"
if exist "D:\Dev\dotnet\dotnet.exe" set "DOTNET_CMD=D:\Dev\dotnet\dotnet.exe"
"%DOTNET_CMD%" publish "Audio_HD_Native\Audio_HD.csproj" -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -p:EnableCompressionInSingleFile=true -o "dist_standalone"
echo.
if %errorlevel% equ 0 (
    echo Compilacion terminada. Archivo generado en: dist_standalone\Audio_HD.exe
) else (
    echo ERROR en la compilacion. Codigo: %errorlevel%
)
pause
