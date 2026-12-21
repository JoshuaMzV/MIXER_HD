# 🎧 AUDIO_HD - Plan Maestro & Arquitectura del Proyecto

> **Optimizador de Audio Táctico para Shooters en Tiempo Real con Detección Automática y 100% Seguridad Anti-Cheat**

---

## 🎯 1. Visión y Objetivos del Proyecto

El objetivo de **Audio_HD** es proporcionar a los jugadores de **Arena Breakout: Infinite** (y otros shooters tácticos como *Escape from Tarkov, CS2, Warzone*) una ventaja auditiva crítica y protección acústica mediante:
1. **Realce Quirúrgico de Pasos e Información Táctica:** Claridad extrema en pisadas, crujidos de ramas, movimiento de vegetación, recargas y cambios de postura.
2. **Supresión Inteligente de Disparos y Explosiones (Dynamic Range Compression / Limiting):** Atenuar los picos sonoros ensordecedores sin reducir el volumen de los pasos suaves.
3. **Detección Automática de Juegos:** Cambio transparente de perfiles de audio al iniciar y enfocar el juego.
4. **100% Seguro contra Anti-Cheat (ACE / EAC / BattlEye / Vanguard):** Procesamiento a nivel de sistema operativo (Windows Audio Pipeline), sin inyección de DLLs, sin lectura de memoria y sin hooks de procesos.

---

## 🧠 2. Ingeniería de Audio: ¿Cómo funciona el Realce y Supresión?

### A. El Problema Acústico en Arena Breakout
En shooters tácticos, el motor de sonido (Unreal Engine / Wwise) maneja un rango dinámico muy amplio:
- **Pasos a 20 metros:** ~25 dB a 35 dB (muy silenciosos).
- **Disparos cercanos / Granadas:** ~105 dB a 120 dB (ensordecedores).
- Si el jugador sube el volumen general de Windows para oír pasos lejanos, los disparos dañan la audición y saturan los drivers de los auriculares, enmascarando cualquier sonido táctico posterior.

### B. La Solución en Dos Fases de Audio_HD

```
[Audio del Juego / Windows] 
            │
            ▼
┌────────────────────────────────────────────────────────┐
│ FASE 1: Ecualización Paramétrica Multibanda (PEQ)      │
│ • High-Pass Filter (<50 Hz): Elimina retumbos y viento │
│ • Low-Mid Cut (300-500 Hz): Limpia sonido acartonado   │
│ • Footsteps Focus (1.8 kHz - 3.8 kHz): +4.5 dB a +5dB  │
│ • Gunshot Snap Attenuation (5.5 kHz - 7 kHz): -3.5 dB  │
└────────────────────────────────────────────────────────┘
            │
            ▼
┌────────────────────────────────────────────────────────┐
│ FASE 2: Compresor Dinámico Rápido + Limitador (DRC)    │
│ • Threshold: -18 dBFS                                  │
│ • Ratio: 4.5:1 a 6:1 (Atenúa disparos fuertes)         │
│ • Attack Time: Ultrarrápido (< 2.5ms)                  │
│ • Release Time: Rápido (80ms - 120ms)                  │
│ • Makeup Gain: +3.5 dB (Sube sonidos débiles/pasos)    │
└────────────────────────────────────────────────────────┘
            │
            ▼
[Salida a Auriculares: Pasos Claros + Disparos Controlados]
```

### C. Tabla de Frecuencias Clave para Arena Breakout

| Rango de Frecuencia | Elemento Sonoro | Acción en Audio_HD | Razón Técnica |
|---|---|---|---|
| **20 Hz - 50 Hz** | Sub-graves, viento, motores lejanos | **Corte (High-Pass -12dB/oct)** | Elimina saturación innecesaria en los auriculares. |
| **80 Hz - 220 Hz** | Peso / Impacto del paso en madera/tierra | **Realce sutil (+2.0 dB, Q=1.4)** | Da cuerpo y proximidad al paso. |
| **300 Hz - 600 Hz** | Resonancia turbia ("muddy"), eco de salas | **Atenuación (-3.0 dB, Q=1.0)** | Limpia el espacio sonoro. |
| **1.8 kHz - 3.8 kHz** | Crujido de hierba, grava, madera, botas | **Realce Clave (+5.0 dB, Q=2.0)** | Zona crítica donde el oído humano detecta pisadas. |
| **5.5 kHz - 7.5 kHz** | Chasquido agudo de disparos y casquillos | **Control (-3.5 dB)** | Reduce la fatiga auditiva por ráfagas. |
| **8 kHz - 16 kHz** | Aire y detalles espaciales | **Plano / High-shelf suave** | Mantiene la percepción de distancia y direccionalidad 3D. |

---

## 🛡️ 3. Seguridad Anti-Cheat (ACE / Anti-Cheat Expert de Tencent)

### ¿Por qué Audio_HD es 100% Indetectable e Inmune a Sanciones?
1. **Sin Inyección ni Hooking:** Audio_HD no usa `CreateRemoteThread`, `LoadLibrary` ni inyecta DLLs dentro de `ArenaBreakoutInfinite.exe` ni `UAP_Client.exe`.
2. **Sin Lectura de Memoria:** No utiliza `ReadProcessMemory` ni accede a la memoria RAM del juego.
3. **Monitoreo Pasivo:** Para saber si el juego está abierto, solo consulta las funciones estándar de Windows `GetForegroundWindow` y `GetWindowThreadProcessId` con permisos limitados (exactamente igual que **Discord**, **OBS Studio**, **Logitech G HUB**, **SteelSeries Sonar** o **Razer Synapse**).
4. **Procesamiento en el Pipeline de Windows:** Trabaja directamente en la capa de salida de Windows (mediante perfiles automáticos de Windows Core Audio / Equalizer APO o motor de bucle DSP virtual independiente).

---

## 🏗️ 4. Arquitectura del Proyecto

```
Audio_HD/
├── config/                     # Configuraciones de la app y usuario
│   └── settings.json
├── profiles/                   # Perfiles de ecualización y compresión
│   ├── arena_breakout.json     # Perfil optimizado para Arena Breakout
│   ├── escape_from_tarkov.json # Perfil Tarkov
│   ├── warzone.json            # Perfil CoD Warzone
│   ├── cs2.json                # Perfil Counter-Strike 2
│   └── flat_default.json       # Perfil neutro / música
├── src/
│   ├── core/                   # Núcleo de Procesamiento de Audio & DSP
│   │   ├── apo_manager.py      # Integración nativa con Windows APO (0ms latencia)
│   │   ├── dsp_engine.py       # Algoritmos de EQ paramétrico y Compresor Dinámico
│   │   ├── profile_manager.py  # Gestor de perfiles y macros tácticos
│   │   └── audio_devices.py    # Enumeración y control de dispositivos de audio
│   ├── detector/               # Monitor Pasivo de Juegos
│   │   └── process_watcher.py  # Detección de ventana activa (0.01% CPU)
│   ├── ui/                     # Interfaz Gráfica Moderna (Cyber-Tactical)
│   │   ├── main_window.py      # Ventana principal interactiva
│   │   └── theme.py            # Paleta de colores dark/tactical
│   └── main.py                 # Punto de entrada de la aplicación
├── docs/                       # Documentación técnica y guías
│   ├── CALIBRACION_ARENA_BREAKOUT.md
│   └── SEGURIDAD_ANTICHEAT.md
├── requirements.txt            # Dependencias Python
├── run.bat                     # Lanzador rápido
└── README.md                   # Resumen del proyecto
```
