@echo off
title Audio_HD - Tactical Sound Optimizer
cd /d "%~dp0"
echo ===================================================
echo     🎧 AUDIO_HD - Tactical Sound Optimizer
echo     Arena Breakout / Tarkov / Warzone / CS2
echo ===================================================
echo.
python src/main.py
if %ERRORLEVEL% NEQ 0 (
    echo.
    echo Ocurrio un error al ejecutar Audio_HD.
    echo Asegurate de haber instalado las dependencias con:
    echo pip install -r requirements.txt
    echo.
    pause
)
