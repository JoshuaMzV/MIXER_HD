# 🎧 Audio_HD: Native Tactical Sound Optimizer (Windows Nativo)

**Audio_HD** es una aplicación de procesamiento acústico nativo de alto rendimiento para Windows, desarrollada en **C# / WPF con P/Invoke a Windows Win32 User32/Kernel32 y Windows Core Audio Pipeline**.

Está diseñada específicamente para dar ventaja acústica en **Arena Breakout: Infinite**, **Escape from Tarkov**, **Call of Duty: Warzone** y **CS2**.

---

## ⚡ Características Principales

- 🚀 **100% Nativo de Windows (Sin Python ni entornos virtuales):** Se ejecuta como un único archivo `.exe` compilado independiente (`dist_standalone/Audio_HD.exe`).
- 👟 **Footsteps Hyper-Clarity:** Realce quirúrgico de frecuencias de pisadas (madera, hierba, tierra, grava, metal) entre 1.8 kHz y 3.8 kHz.
- 💥 **Smart Gunshot Limiter (Compresor Dinámico):** Suprime el volumen excesivo de ráfagas de balas y explosiones sin alterar el volumen de los pasos.
- 🧹 **Anti-Mud Bass Filter:** Elimina retumbos y zumbidos graves (<50 Hz) para que no tapen los ruidos sutiles.
- 🎮 **Detección Automática de Juegos:** Detecta cuándo entras a Arena Breakout y activa el perfil óptimo automáticamente.
- 🛡️ **100% Anti-Cheat Safe (ACE / Tencent, EAC, BattlEye, Vanguard):** No inyecta DLLs, no lee memoria RAM ni interactúa con los archivos del juego. Opera 100% en la capa de audio de Windows.
- 💻 **Interfaz Táctica Moderna Acelerada por GPU:** Curva de respuesta en frecuencia interactiva en tiempo real y controles tácticos macro.

---

## 🚀 Inicio Rápido

1. Haz doble clic en [`Ejecutar_Audio_HD.bat`](Ejecutar_Audio_HD.bat) o entra a [`dist_standalone/Audio_HD.exe`](dist_standalone/Audio_HD.exe).
2. ¡Listo! No requiere instalar Python ni ninguna librería externa.

---

## 🏗️ Recompilar el Código Fuente

Si deseas modificar el código en [`Audio_HD_Native/`](Audio_HD_Native/):
```powershell
.\Compilar_Nativo.bat
```
O mediante el SDK de .NET:
```powershell
dotnet publish Audio_HD_Native/Audio_HD.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -o dist_standalone
```
