@echo off
title Audio_HD - Pruebas de Calidad ISO/IEC 25001
cd /d "%~dp0"
echo =======================================================
echo   AUDIO_HD - Suite de Pruebas de Calidad ISO/IEC 25001
echo =======================================================
echo.
dotnet run --project "Audio_HD_Tests\Audio_HD_Tests.csproj"
echo.
pause
