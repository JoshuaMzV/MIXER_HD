# Audio_HD Next — Inventario de UI (Fase U0)

```text
Tarea: U0 Inventario
Archivos cambiados: UI_INVENTARIO.md (nuevo; cero cambios de código)
Compila: N/A (no se modificó código)
Pruebas ejecutadas:
  - Sonda en vivo read-only al pipe \\.\pipe\AudioHD.Engine (PID 9748) con cmd="get_state" -> OK (version:1, ok:true)
  - Inspección estática completa de MainWindow.xaml, MainWindow.xaml.cs, Views/**/*.xaml, ViewModels/*.cs, Services/EngineService.cs, Core/Engine/EngineClient.cs y Audio_HD_Engine/engine/ipc_server.hpp
Pruebas NO ejecutadas:
  - Audio_HD_Engine/tests/probes/ipc_probe.ps1 (falla porque intenta arrancar un segundo AudioHD.Engine.exe desde una ruta que no existe; además ya había un motor activo en PID 9748)
  - Pruebas de escritura IPC en vivo (set_param/load_preset/start_route/stop_route): omitidas en U0 para no alterar la sesión activa del usuario
  - Compilación Release / CTest / --mvvm-test: omitidas en U0 porque no se modificó código
Funciones existentes verificadas:
  - Engine en vivo activo (AudioHD.Engine.exe PID 9748) con ambas rutas operativas:
    * game_route: CABLE-A Output -> Altavoces (HyperX Cloud Stinger Core Wireless + 7.1), active=true, p50=10 ms, p95=23 ms, underruns=0, hard_gaps=0, concealed_events=469, reserve_percentile=98, reserve_ms=7.506
    * mic_route: Micrófono (JBL Quantum Stream) -> CABLE Input (VB-Audio Virtual Cable), active=true, p50=26.6 ms, p95=31.7 ms, underruns=39, hard_gaps=0, concealed_events=0, dfn_fallback_blocks=0, mic_algo_latency_ms=23, dsp_block_max_ms=2.169
    * preset="competitive-fps", game_footsteps=100, game_trim_db=0, mic_trim_db=0, mic_threshold_db=-42, mic_gate_hold_ms=120, mic_eq_enabled=true, mic_highpass_hz=85, mic_body_db=0, mic_presence_db=3, mic_clean_state="standard", cpu_cores_physical=10
  - UI en vivo ejecutándose desde dist_standalone\Audio_HD.exe (PID 23052)
Problemas conocidos:
  - Controles falsos en View05Settings: BtnSample44/48/96 (solo cambian color), BtnTone1kHz (solo MessageBox), SliderToneVol (sin enlazar), CmbBufferSize (sin enlazar).
  - ShellViewModel.AudioSummaryText muestra literalmente "· Sin cortes" cuando ambas rutas están activas, aunque mic_route.underruns=39 y game_route.concealed_events=469.
  - Vistas MVVM con controles reales IPC (ViewNextHome, ViewNextGaming, ViewNextVoice) existen en MainWindow.xaml pero no tienen botón directo desde las 5 entradas del sidebar de AppShellView.
  - Controles de View01Signal (dials/toggles de Footsteps, Gunshots, Jumpscare, Bass, Spatial) escriben a Equalizer APO (config.txt), no a AudioHD.Engine.
  - Controles de View03Mixer (faders/mutes/DIM) controlan sesiones de Windows o estado local, no al motor C++20.
  - AudioStudioView tiene 3 botones ("Ver clips", "Guardar clip", "Abrir Clips →") que llevan al mismo placeholder ViewClipsPlaceholder.
  - View06Routes usa _engineClient directo en lugar de EngineService para start_route/stop_route/ListDevices/TryGetState.
  - Fallback de ruta de perfiles en MainWindow.xaml.cs:190 todavía apunta a E:\Proyectos\Audio_HD\profiles.
Capturas: no (U0 es solo inventario sin cambios visuales)
```

---

## 1. Respuesta en vivo de `get_state` (referencia U0)

Consultada en modo solo lectura sobre `\\.\pipe\AudioHD.Engine` (PID `9748`):

```json
{
  "version": 1,
  "ok": true,
  "running": true,
  "game_bypass": false,
  "mic_bypass": false,
  "mic_clean_mode": "standard",
  "mic_clean_state": "standard",
  "mic_clean_error": "",
  "mic_mode_latency_ms": 23,
  "mic_dfn_cpu_pct": 0,
  "cpu_cores_physical": 10,
  "preset": "competitive-fps",
  "latency_mode": "stable",
  "game_trim_db": 0,
  "game_footsteps": 100,
  "mic_trim_db": 0,
  "mic_threshold_db": -42,
  "mic_gate_hold_ms": 120,
  "mic_eq_enabled": true,
  "mic_highpass_hz": 85,
  "mic_body_db": 0,
  "mic_presence_db": 3,
  "game_route": {
    "active": true,
    "input": "CABLE-A Output (VB-Audio Cable A)",
    "output": "Altavoces (HyperX Cloud Stinger Core Wireless + 7.1)",
    "underruns": 0,
    "hard_gaps": 0,
    "concealed_events": 469,
    "engine_p50_ms": 10,
    "engine_p95_ms": 23,
    "reserve_percentile": 98,
    "reserve_ms": 7.506,
    "device_state": "ok",
    "last_error": ""
  },
  "mic_route": {
    "active": true,
    "input": "Micrófono (JBL Quantum Stream)",
    "output": "CABLE Input (VB-Audio Virtual Cable)",
    "underruns": 39,
    "hard_gaps": 0,
    "concealed_events": 0,
    "dfn_fallback_blocks": 0,
    "mic_clean_mode": "standard",
    "mic_clean_state": "standard",
    "mic_dfn_cpu_pct": 0,
    "mic_algo_latency_ms": 23,
    "dsp_block_max_ms": 2.169,
    "engine_p50_ms": 26.6,
    "engine_p95_ms": 31.7,
    "reserve_percentile": null,
    "reserve_ms": 15.3333,
    "device_state": "ok",
    "last_error": ""
  }
}
```

> **Criterio de columna Estado:**
> - `conectado`: llama a un comando IPC real de `AudioHD.Engine` (o lee memoria compartida / estado real de un servicio verificado). Se indica entre paréntesis cuando es solo servicio local/Windows/APO y no IPC del motor.
> - `desconectado`: existe lógica o destino (p. ej. Equalizer APO, sesión Windows, USB hardware), pero **no** cambia parámetros de `AudioHD.Engine`.
> - `falso`: aparenta hacer algo (cambia color, muestra `MessageBox`, o tiene un slider/combo sin enlazar) sin efecto real.
> - `no verificado`: no pudo confirmarse en vivo o requiere interacción/hardware específico.

---

## 2. Tabla completa de controles de la UI actual

### 2.1 `Views/Shell/AppShellView.xaml` + `ViewModels/ShellViewModel.cs` (visible siempre)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| RadioButton `Inicio` (`NavigateDashboardCommand`) | `AppShellView.xaml:87` | Ninguno (navegación) | — | conectado (UI local) |
| RadioButton `Mixer` (`NavigateMixerCommand`) | `AppShellView.xaml:96` | Ninguno (navegación) | — | conectado (UI local) |
| RadioButton `Clips` (`NavigateClipsCommand`) | `AppShellView.xaml:105` | Ninguno (navegación) | — | conectado (UI local → placeholder) |
| RadioButton `Rutas` (`NavigateRoutesCommand`) | `AppShellView.xaml:114` | Ninguno (navegación) | — | conectado (UI local) |
| RadioButton `Configuración` (`NavigateSettingsCommand`) | `AppShellView.xaml:123` | Ninguno (navegación) | — | conectado (UI local) |
| Button `Diagnóstico` (`OpenDiagnosticsCommand`) | `AppShellView.xaml:75` | Ninguno (navega a Configuración) | — | conectado (UI local) |
| QuickActionButton `Bypass` (`ToggleBypassCommand`) | `AppShellView.xaml:157` | `bypass` + `get_state` | `target="game"`, `value` (bool) | conectado |
| QuickActionButton `Rutas` (`NavigateRoutesCommand`) | `AppShellView.xaml:158` | Ninguno (navegación) | — | conectado (UI local) |
| Button pie `Rutas` / `Configuración` | `AppShellView.xaml:172-175` | Ninguno (navegación) | — | conectado (UI local) |
| StatusBadge `EngineStatusText` (lateral y superior) | `AppShellView.xaml:71,156` | `get_state` | `game_route`/`mic_route` (`device_state`, `last_error`, `hard_gaps`, `underruns`) | conectado |
| Badge `ActivePresetName` (lateral y superior) | `AppShellView.xaml:73,151` | `get_state` | `preset` | conectado |
| TextBlock `AudioSummaryText` (barra inferior) | `AppShellView.xaml:170` | `get_state` | `game_route.engine_p50_ms`, `mic_route.engine_p50_ms` (**nota:** `"· Sin cortes"` está escrito fijo aunque haya `underruns`/`concealed_events`) | **falso parcial** (texto `"Sin cortes"` fijo) |

### 2.2 `Views/AudioStudioView.xaml` + `ViewModels/AudioStudioViewModel.cs` (vista inicial `Inicio`)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| Button `Abrir Mixer` (`Tag="03_MIXER"`) | `AudioStudioView.xaml:46` | Ninguno (navegación) | — | conectado (UI local) |
| Button `Ver clips` (`Tag="08_CLIPS"`) | `AudioStudioView.xaml:47` | Ninguno (navega a placeholder Clips) | — | conectado (UI local → placeholder) |
| Button `Guardar clip` (`Tag="08_CLIPS"`) | `AudioStudioView.xaml:48` | Ninguno (no guarda clip; navega al mismo placeholder) | — | **falso** (etiqueta sugiere acción de captura que solo navega) |
| Tarjetas `MOTOR` / `PERFIL` / `SALIDA DE JUEGO` / `LATENCIA` | `AudioStudioView.xaml:63-74` | `get_state` | `running`, `preset`, `game_route.output`, `engine_p50_ms` | conectado |
| Button `Administrar` (`Tag="05_AJUSTES"`) | `AudioStudioView.xaml:82` | Ninguno (navegación) | — | conectado (UI local) |
| Buttons `Competitive FPS` / `Immersive` / `Music Flat` (`OnQuickPresetClick`) | `AudioStudioView.xaml:84-131` | `load_preset` + `get_state` | `preset` | conectado |
| LevelMeters `Juego` (`GameInPeak`, `GameOutPeak`) | `AudioStudioView.xaml:141-142` | Memoria compartida `Local\AudioHD.Meters` | `GameInputPeakL/R`, `GameOutputPeakL/R` | conectado |
| LabeledSlider `QuickTrimSlider` (`Nivel`) | `AudioStudioView.xaml:143` | `set_param` + `get_state` | `target="game"`, `name="trim"` (`-12` a `12` dB) | conectado |
| Button `Bypass` (Micrófono) (`Voice.ToggleBypassCommand`) | `AudioStudioView.xaml:147` | `bypass` + `get_state` | `target="mic"`, `value` (bool) | conectado |
| LevelMeters `Micrófono` (`MicInPeak`, `MicOutPeak`) | `AudioStudioView.xaml:148-149` | Memoria compartida `Local\AudioHD.Meters` | `MicInputPeak`, `MicOutputPeak` | conectado |
| TextBlock `Home.CleanModeLabel` | `AudioStudioView.xaml:150` | `get_state` | `mic_clean_state` | conectado |
| Button `Abrir Clips →` (`Tag="08_CLIPS"`) | `AudioStudioView.xaml:165` | Ninguno (navegación) | — | conectado (UI local → placeholder) |

### 2.3 `Views/MixerView.xaml` + `ViewModels/MixerViewModel.cs` (vista `Mixer` del sidebar)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| Button `Abrir mezclador Windows clásico` (`Tag="03_NIVEL"`) | `MixerView.xaml:12` | Ninguno (navega a `View03Mixer`) | — | conectado (UI local) |
| ItemsControl `Channels` (6 filas informativas: `Juego`, `Voz / Micrófono`, `Chat / Discord`, `Música`, `Navegador`, `Bus auxiliar / Clips`) | `MixerView.xaml:18-59` | Ninguno (lista estática en `MixerViewModel.cs`) | — | desconectado (solo etiquetas estáticas; no lee `get_state` ni tiene faders/mute) |

### 2.4 `MainWindow.xaml` — `ViewClipsPlaceholder` (vista `Clips` del sidebar)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| `EmptyState` (`"En desarrollo · UI-05"`) | `MainWindow.xaml:1482-1486` | Ninguno | — | conectado (placeholder honesto, sin botones falsos) |

### 2.5 `MainWindow.xaml` — `View06Routes` (vista `Rutas` del sidebar)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| Button `BtnCloseForeignEngine` (`Cerrar ese motor`) | `MainWindow.xaml:1389` | `Process.Kill` sobre PID ajeno | — | no verificado (requiere motor ajeno activo) |
| Button `BtnRestartEngine` (`Reiniciar motor`) | `MainWindow.xaml:1395` | `shutdown` + `TryStartEngine` | `running` | no verificado (evitado en vivo para no cortar audio) |
| ComboBox `CmbRouteGameIn` / `CmbRouteGameOut` | `MainWindow.xaml:1415,1417` | `list_devices` + `start_route` | `route="game"`, `input`/`output`, `input_id`/`output_id` | conectado (directo por `_engineClient`) |
| Button `BtnRouteGameToggle` (`INICIAR/DETENER JUEGO`) | `MainWindow.xaml:1419` | `start_route` / `stop_route` | `route="game"` | conectado (verificado `active:true` en `get_state`) |
| CheckBox `ChkRouteGameBypass` (`Bypass`) | `MainWindow.xaml:1420` | `bypass` + `get_state` | `target="game"`, `value` | conectado |
| ComboBox `CmbRoutePreset` | `MainWindow.xaml:1423` | `load_preset` + `get_state` | `preset` (`competitive-fps`, `immersive`, `music-flat`) | conectado |
| Slider `SldRouteFootsteps` | `MainWindow.xaml:1432` | `set_param` + `get_state` | `target="game"`, `name="footsteps"` (`0–100`) | conectado (verificado `game_footsteps:100` en vivo) |
| ProgressBars `PbGameIn`, `PbGameOut`, `PbGameGr` | `MainWindow.xaml:1435-1439` | Memoria compartida `Local\AudioHD.Meters` | `GameInputPeakL/R`, `GameOutputPeakL/R`, `GameGainReductionDb` | conectado |
| ComboBox `CmbRouteMicIn` / `CmbRouteMicOut` | `MainWindow.xaml:1452,1454` | `list_devices` + `start_route` | `route="mic"`, `input`/`output`, `input_id`/`output_id` | conectado (directo por `_engineClient`) |
| Button `BtnRouteMicToggle` (`INICIAR/DETENER MICRÓFONO`) | `MainWindow.xaml:1456` | `start_route` / `stop_route` | `route="mic"` | conectado (verificado `active:true` en `get_state`) |
| CheckBox `ChkRouteMicBypass` (`Bypass`) | `MainWindow.xaml:1457` | `bypass` + `get_state` | `target="mic"`, `value` | conectado |
| ProgressBars `PbMicIn`, `PbMicOut`, `PbMicGr` | `MainWindow.xaml:1461-1465` | Memoria compartida `Local\AudioHD.Meters` | `MicInputPeak`, `MicOutputPeak`, `MicGainReductionDb` | conectado |
| Indicadores `IndRouteGameHealth`/`TxtRouteGameHealth`, `IndRouteMicHealth`/`TxtRouteMicHealth` | `MainWindow.xaml:1410-1412,1447-1449` | `get_state` | `device_state`, `underruns`, `hard_gaps`, `last_error`, `engine_p50_ms`, `engine_p95_ms` | conectado |

### 2.6 `MainWindow.xaml` — `View05Settings` (vista `Configuración` del sidebar)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| ComboBox `CmbSettingsDevice` | `MainWindow.xaml:1319` | Ninguno (solo `_apoManager.ExportToApo`) | — (Equalizer APO legacy) | desconectado (de `AudioHD.Engine`) |
| Buttons `BtnSample44`, `BtnSample48`, `BtnSample96` | `MainWindow.xaml:1324-1326` | Ninguno (`OnSampleRateClick` solo cambia colores) | — | **falso** |
| ComboBox `CmbBufferSize` | `MainWindow.xaml:1330` | Ninguno (sin manejador en code-behind) | — | **falso** |
| Button `BtnTone1kHz` (`TONO 1 kHz`) | `MainWindow.xaml:1345` | Ninguno (solo `MessageBox.Show`) | — | **falso** |
| Slider `SliderToneVol` | `MainWindow.xaml:1346` | Ninguno (sin referencia en code-behind) | — | **falso** |
| Button `ABRIR RUTAS Y DISPOSITIVOS` (`OnOpenRoutesFromSettingsClick`) | `MainWindow.xaml` (`View05Settings`) | Ninguno (navega a `06_RUTAS`) | — | conectado (UI local) |
| Botones de preset/fábrica (`OnLoadPresetClick`, `OnFactoryResetClick`) | `MainWindow.xaml` (`View05Settings`) | Ninguno (`_profileManager` + `MessageBox`) | — | desconectado (de `AudioHD.Engine`) |

### 2.7 `MainWindow.xaml` — Vistas secundarias / clásicas (accesibles solo por atajos internos)

#### `View03Mixer` (accesible desde `MixerView` → `Abrir mezclador Windows clásico`)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| ComboBox `CmbMixerGameProcess` | `MainWindow.xaml:738` | Ninguno (elige proceso de sesión Windows) | — | desconectado (sesión Windows, no IPC) |
| Faders y botones Mute (`Game`, `Chat`, `Voice`, `Music`, `Browser`, `System`) | `MainWindow.xaml:744-950` | Ninguno (`OnChannelFaderChanged` / `OnChannelMuteClick` usan volumen de sesión Windows / `Microphone` / estado local) | — | desconectado (no IPC) |
| Fader `Master` y Button `BtnMasterDim` (`DIM -20`) | `MainWindow.xaml:968-988` | Ninguno (volumen maestro de Windows / local) | — | desconectado (no IPC) |

#### `View01Signal` y `View02Plot` (no alcanzables desde el sidebar actual; solo desde `ViewNextGaming`)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| Buttons `BtnSrcMuteGame/Chat/Voice/Music/Browser/Sys` | `MainWindow.xaml:266-356` | Ninguno (`OnChannelMuteClick` Windows/local) | — | desconectado (no IPC) |
| Dials y Toggles `Footsteps`, `Gunshots`, `Jumpscare`, `Bass`, `Spatial` | `MainWindow.xaml:459-587` | Solo `bypass` (en `ApplyMacroChanges`); **los valores van a Equalizer APO `config.txt`**, no a `AudioHD.Engine` | — | desconectado (del motor C++20) |
| Buttons `BtnMonitorA` (`A · CRUDO`) / `BtnMonitorB` (`B · SONDA`) | `MainWindow.xaml:688-689` | `bypass` + `ExportToApo` | `target="game"`, `value` | conectado (además exporta a APO) |

#### `View04Microphone` (accesible solo desde `ViewNextVoice` → `Grabación de prueba (legacy)`)

| Nombre del control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| Button `BtnMicRefresh` / ComboBox `CmbMicDevice` | `MainWindow.xaml:1096-1097` | Ninguno (lista NAudio para prueba local) | — | desconectado (prueba C# legacy) |
| Button `BtnMicCapture` (`GRABAR PRUEBA`) / `BtnMicPlayOriginal` / `BtnMicPlayProcessed` | `MainWindow.xaml:1101,1281-1282` | Ninguno (`MicrophoneCaptureService` C#) | — | desconectado (prueba C# legacy) |
| Button `BtnMicMonitor` (`ESCUCHAR EN WINDOWS`) / Slider `SliderMicMonitorLevel` | `MainWindow.xaml:1102,1107` | Ninguno (`MicrophoneCaptureService` C#) | — | desconectado (prueba C# legacy) |
| Button `BtnMicRoute` (`APLICAR A DISCORD / OBS`) | `MainWindow.xaml:1110` | `get_state` (solo consulta; ya no duplica captura) | Lectura de `mic_route` | conectado (guía segura, no muta) |
| `BtnApplyQuantumHardware`, `CmbQuantumPattern`, `CmbQuantumSidetone` | `MainWindow.xaml:1117-1128` | Ninguno (USB HID JBL Quantum) | — | no verificado (requiere hardware JBL/HID) |
| ComboBox `CmbMicNoiseLevel` / Slider `SliderMicGateThreshold` | `MainWindow.xaml:1191,1214` | `set_param` (además actualiza `_microphone`) | `target="mic"`, `name="threshold"` | conectado (dual: IPC + C# legacy) |
| ComboBox `CmbMicBackgroundLevel` | `MainWindow.xaml:1201` | Ninguno (solo `_microphone.SetBackgroundLevel` C#) | — | desconectado (de `AudioHD.Engine`) |
| CheckBox `ChkMicDynamics` / Slider `SliderMicDynamicsThreshold` | `MainWindow.xaml:1208,1220` | Ninguno (solo `_microphone.SetDynamics` C#) | — | desconectado (de `AudioHD.Engine`) |
| CheckBox `ChkMicClarity`, Sliders `SliderMicHighPass` / `Body` / `Presence`, Button `BtnMicResetEq` | `MainWindow.xaml:1225-1268` | `set_param` (además actualiza `_microphone`) | `target="mic"`, `eq_enabled`, `highpass_hz`, `body_db`, `presence_db` | conectado (dual: IPC + C# legacy) |

### 2.8 Vistas MVVM existentes en `MainWindow.xaml` pero NO alcanzables desde el sidebar actual

> Estas vistas **están definidas y enlazadas** en `MainWindow.xaml:1473-1479`, pero `AppShellView` solo navega a `00_STUDIO`, `03_MIXER`, `08_CLIPS`, `06_RUTAS` y `05_AJUSTES`.

| Vista / Control | Dónde está | Comando IPC | Parámetro del motor | Estado |
|---|---|---|---|---|
| `HomeView`: botones `BYPASS JUEGO`, `BYPASS MIC`, presets, `Estándar (RNNoise)`, `Máxima (DFN3)`, `HomeFootstepsSlider`, `HomeTrimSlider` | `Views/HomeView.xaml:69-176` | `bypass`, `load_preset`, `set_param` | `game_bypass`, `mic_bypass`, `preset`, `mic_clean_mode`, `game.footsteps`, `game.trim` | conectado (sin acceso directo en sidebar) |
| `GamingView`: presets, `GamingFootstepsSlider`, `ToggleBypassCommand` | `Views/GamingView.xaml:46-117` | `load_preset`, `set_param`, `bypass` | `preset`, `game.footsteps`, `game_bypass` | conectado (sin acceso directo en sidebar) |
| `VoiceView`: `Bypass Mic`, `Estándar (RNNoise)`, `Máxima (DFN3)`, `VoiceGateSlider`, `VoiceEqToggle`, `VoiceHpfSlider`, `VoiceBodySlider`, `VoicePresenceSlider`, `EqCurveView` | `Views/VoiceView.xaml:14-108` | `bypass`, `set_param` | `mic_bypass`, `mic_clean_mode`, `mic.threshold`, `mic.eq_enabled`, `mic.highpass_hz`, `mic.body_db`, `mic.presence_db` | conectado (sin acceso directo en sidebar) |
| `CaptureStudioPlaceholderView` (`View07Capture`) | `Views/CaptureStudioPlaceholderView.xaml` | Ninguno | — | desconectado (placeholder duplicado de `ViewClipsPlaceholder`, sin acceso en sidebar) |

---

## 3. Comandos y campos de `ipc_server.hpp` que la UI NO usa (o usa solo parcialmente)

### 3.1 Comandos IPC en `Audio_HD_Engine/engine/ipc_server.hpp`

| Comando / campo | Línea | Uso actual en UI |
|---|---|---|
| `set_param` `target="mic"` `name="gate_hold"` (`0–1000` ms) | `ipc_server.hpp:854` | **No usado** por ningún control UI (solo se parsea en `EngineService.cs:213`; valor vivo actual: `120` ms). |
| `set_param` `target="mic"` `name="trim"` (`-12` a `12` dB) | `ipc_server.hpp:848` | **No enlazado** a ningún control visual (`AudioStudioViewModel.CommitMicTrimAsync` existe pero no tiene slider en `AudioStudioView.xaml`). |
| `set_param` `target="mic"` `name="mic_clean_mode"` (`"standard"` / `"max"`) | `ipc_server.hpp:767` | **No alcanzable** desde el sidebar actual (solo existe en `HomeView` y `VoiceView`, ocultas). |
| `start_route` parámetro opcional `latency_mode` (`"stable"` / `"minimum"`) | `ipc_server.hpp:597` | **Fijo** a `"stable"` en `MainWindow.xaml.cs:819`; sin selector en UI. |

### 3.2 Campos de telemetría de `get_state` NO mostrados en la UI actual

| Campo `get_state` | Línea | Uso actual en UI |
|---|---|---|
| `game_route.reserve_percentile` / `reserve_ms` | `ipc_server.hpp:553-554` | Parseados en `EngineService.cs`, **no mostrados** (en vivo: `98`, `7.506 ms`). |
| `game_route.concealed_events` | `ipc_server.hpp:550` | Parseado en `EngineService.cs`, **no mostrado** (en vivo: `469`). |
| `mic_route.dfn_fallback_blocks` | `ipc_server.hpp:563` | Parseado en `EngineService.cs`, **no mostrado** (en vivo: `0`). |
| `mic_route.dsp_block_max_ms` | `ipc_server.hpp:568` | Parseado en `EngineService.cs`, **no mostrado** (en vivo: `2.169 ms`). |
| `mic_route.reserve_ms` | `ipc_server.hpp:572` | Parseado en `EngineService.cs`, **no mostrado** (en vivo: `15.3333 ms`). |
| `cpu_cores_physical` | `ipc_server.hpp:533` | Parseado en `EngineService.cs`, **no usado** para mostrar el aviso de ≤ 4 núcleos en modo Máximo (`UI_NEXT.md §4`). |
| `mic_clean_error` / `mic_clean_state="failed"` | `ipc_server.hpp:529-530` | Mostrado solo en `HomeView`/`VoiceView` (ocultas) y en una propiedad `ErrorBannerText` de `AudioStudioViewModel` que no está renderizada en `AudioStudioView.xaml`. |
| `mic_algo_latency_ms` / `mic_dfn_cpu_pct` | `ipc_server.hpp:532,567` | Mostrados solo en `VoiceView` (oculta). |

---

## 4. Resumen para aprobar U1

- **Controles falsos a corregir o desactivar honestamente:** `BtnSample44/48/96`, `CmbBufferSize`, `BtnTone1kHz`, `SliderToneVol`, `Guardar clip` en `AudioStudioView`, y el texto fijo `"· Sin cortes"` en `ShellViewModel.AudioSummaryText`.
- **Funciones reales ya implementadas en el motor pero sin acceso desde el sidebar actual:** `game.footsteps` (solo accesible en `Rutas`), `mic_clean_mode` (`standard`/`max`), `mic.eq_enabled`/`highpass_hz`/`body_db`/`presence_db`, `mic.threshold`, `mic.trim`, `mic.gate_hold` y la telemetría de salud/latencia completa.
- **Siguiente paso:** Esperar tu aprobación de este inventario antes de empezar **U1 (Base: Shell unificado, navegación de 4 secciones de `UI_NEXT.md §2`, barra superior conectada a `get_state` y tema centralizado)**.

---

## 5. Inventario de migración Equalizer APO → Motor (`GameChain` / `set_param`) (U0.1)

> Solo inventario. No se eliminó ningún código de `ApoManager`.
>
> **Nota importante de `ApoManager.cs:150-155`:** la línea de compresor que se exporta a `config.txt` está **comentada con `#`**, por lo que Equalizer APO únicamente aplica `Device`, `Preamp` y las bandas `Filter ... ON HP/PK/HSC`.
>
> **Parámetros reales de `game` en `ipc_server.hpp`:** únicamente `load_preset` (`competitive-fps`, `immersive`, `music-flat`), `bypass` (`target="game"`), `set_param` `target="game"` `name="trim"` (`-12` a `12` dB) y `set_param` `target="game"` `name="footsteps"` (`0–100`).

| Control | Qué hace en APO (`ApoManager` / `ApplyMacroControls`) | ¿Tiene equivalente en el motor (`GameChain`/`set_param`)? | Parámetro exacto del motor |
|---|---|---|---|
| `CanvasDialFootsteps` / `ToggleMacroFootsteps` (`View01Signal`) | Ajusta banda `PK 2800 Hz` (`0` a `+7.0 dB`) y recalcula `Preamp` (`-0.4 × maxBoost`) en `config.txt` | **Sí** (nota: el motor usa EQ dinámica centrada en `2,5 kHz`, no `2,8 kHz` estática) | `set_param` `target="game"` `name="footsteps"` (`0–100`) |
| `CanvasDialGunshots` / `ToggleMacroGunshots` (`View01Signal`) | Corta banda `PK 6000 Hz` (`0` a `-4.5 dB`); calcula compresor en el perfil, pero en `config.txt` **solo escribe un comentario `#`** | **No** (el compresor multibanda existe dentro de cada preset de `GameChain`, pero no tiene parámetro individual por IPC) | **falta en el motor** |
| `CanvasDialJumpscare` / `ToggleMacroJumpscare` (`View01Signal`) | Añade corte extra a `6000 Hz` (`0` a `-3.0 dB`) y `-2.5 dB` a `40 Hz`; cambia ataque/umbral del compresor comentado `#` | **No** | **falta en el motor** |
| `CanvasDialBass` / `ToggleMacroBass` (`View01Signal`) | Corta subgraves `40 Hz` (`0` a `-12.0 dB`) y medios graves `400 Hz` (`0` a `-4.5 dB`) | **No** | **falta en el motor** |
| `CanvasSpatialSphere` / `ToggleMacroSpatial` (`View01Signal`) | Realza bandas `PK 1000 Hz` (`0` a `+2.5 dB`) y `PK/HSC 4000 Hz` (`0` a `+4.5 dB`); **no hace virtualización espacial 3D** | **No** (ni el realce de presencia 1 kHz/4 kHz ni HRTF están expuestos por IPC; HRTF corresponde a F5) | **falta en el motor** |
| `BtnSrcMuteGame/Chat/Voice/Music/Browser/Sys` (`View01Signal`) | **No escriben en APO** (`OnChannelMuteClick` actúa sobre sesiones de Windows / estado local) | **No** (no existe mixer multibús ni mute por app en `ipc_server.hpp`) | **falta en el motor** |
| `CmbSettingsDevice` (`View05Settings`, `MainWindow.xaml.cs:998`) | Escribe directiva `Device: "<nombre>"` en `config.txt` | **Sí** (la salida real del motor se elige por ruta en `View06Routes`) | `start_route` `route="game"` (`output`, `output_id`) |
| `BtnMonitorA` / `BtnMonitorB` (`View02Plot`, `MainWindow.xaml.cs:3200`) | Escribe `Preamp: 0 dB` (modo bypass) o el perfil activo en `config.txt` | **Sí** (además ya envía IPC) | `bypass` `target="game"` (`value`: bool) |
| `OnWatcherProcessDetected` (`MainWindow.xaml.cs:3224`) | Al detectar un juego, exporta el perfil activo a `config.txt` | **Parcial** (el motor tiene 3 presets fijos por IPC, no carga los perfiles JSON de APO) | `load_preset` (`competitive-fps`, `immersive`, `music-flat`) |
| `Preamp` automático de APO (`ApoManager.cs:125-127`) | Atenúa `-0.4 × maxBoost` dB antes de los filtros para evitar clipping | **Parcial** (el motor tiene ajuste manual de ganancia de entrada, no preamp automático) | `set_param` `target="game"` `name="trim"` (`-12` a `12` dB) |

### 5.1 Líneas exactas que `ApoManager` escribe en `config.txt` (solo lectura)

Valores por defecto de `MainWindow.xaml.cs:966-970` sobre el perfil base `arena_breakout` (`ProfileManager.cs:134-160`):
`Footsteps = 85`, `Gunshots = 80`, `Jumpscare = 80` (`antiJumpscare = true`), `Bass = 70`, `Spatial = 70`.

> **Dos hallazgos clave al leer `ApoManager.cs`:**
> 1. La banda de `40 Hz` tiene `Type = "highpass"`, y `ApoManager.cs:135-138` escribe `Filter 1: ON HP Fc 40 Hz` **sin `Gain`**. Por tanto, el cálculo de `subCut` de `Bass` y el `-2.5 dB` de `Jumpscare` sobre `40 Hz` nunca se aplicaban en Equalizer APO.
> 2. El bloque `# --- Compresor Dinámico Inteligente ---` (`ApoManager.cs:150-155`) está **comentado con `#`**, por lo que `Threshold`, `Ratio`, `Attack`, `Release` y `MakeupGain` nunca se aplicaban en Equalizer APO.

#### Tabla por control de `View01Signal` (líneas exactas en `config.txt`)

| Control | Valor por defecto → líneas exactas en `config.txt` | Valor alto (`100`) → líneas exactas en `config.txt` |
|---|---|---|
| **`Footsteps`** (`2800 Hz`, `Q=2.0`) | `85` → `Filter 5: ON PK Fc 2800 Hz Gain +6.0 dB Q 2.00` *(fórmula: `85/100 × 7.0 = +5.95`, redondeado `+6.0 dB`)* | `100` → `Filter 5: ON PK Fc 2800 Hz Gain +7.0 dB Q 2.00` |
| **`Gunshots`** (`6000 Hz`, `Q=1.8`, con `Jumpscare=80` por defecto) | `80` → `Filter 7: ON PK Fc 6000 Hz Gain -6.0 dB Q 1.80` *(fórmula: `-(0.8×4.5 + 0.8×3.0) = -6.0 dB`)*<br>`# Threshold: -22.8 dBFS | Ratio: 6.0:1 | Attack: 0.8ms | Release: 90.0ms` *(comentado, sin efecto)* | `100` (con `Jumpscare=80`) → `Filter 7: ON PK Fc 6000 Hz Gain -6.9 dB Q 1.80`<br>`# Threshold: -25.2 dBFS | Ratio: 6.7:1 | Attack: 0.8ms | Release: 90.0ms` *(comentado, sin efecto)* |
| **`Jumpscare`** (`6000 Hz`, `Q=1.8` + `40 Hz` HPF, con `Gunshots=80`) | `80` → `Filter 7: ON PK Fc 6000 Hz Gain -6.0 dB Q 1.80`<br>`Filter 1: ON HP Fc 40 Hz` *(ignora `-2.5 dB`)*<br>`# Threshold: -22.8 dBFS | Ratio: 6.0:1 | Attack: 0.8ms | Release: 90.0ms` *(comentado)* | `100` (con `Gunshots=80`) → `Filter 7: ON PK Fc 6000 Hz Gain -6.6 dB Q 1.80` *(con `Gunshots=100` y `Jumpscare=100`: `-7.5 dB`)*<br>`Filter 1: ON HP Fc 40 Hz` *(ignora `-2.5 dB`)*<br>`# Threshold: -23.6 dBFS | Ratio: 6.3:1 | Attack: 0.5ms | Release: 90.0ms` *(comentado)* |
| **`Bass`** (`400 Hz`, `Q=1.1` + `40 Hz` HPF) | `70` → `Filter 3: ON PK Fc 400 Hz Gain -3.2 dB Q 1.10` *(fórmula: `-0.7×4.5 = -3.15`, redondeado `-3.2 dB`)*<br>`Filter 1: ON HP Fc 40 Hz` *(ignora `subCut = -10.9 dB`)* | `100` → `Filter 3: ON PK Fc 400 Hz Gain -4.5 dB Q 1.10`<br>`Filter 1: ON HP Fc 40 Hz` *(ignora `subCut = -14.5 dB`)* |
| **`Spatial`** (`1000 Hz`, `Q=1.2` + `4000 Hz`, `Q=1.6`) | `70` → `Filter 4: ON PK Fc 1000 Hz Gain +1.8 dB Q 1.20` *(fórmula: `0.7×2.5 = 1.75`)*<br>`Filter 6: ON PK Fc 4000 Hz Gain +3.2 dB Q 1.60` *(fórmula: `0.7×4.5 = 3.15`)* | `100` → `Filter 4: ON PK Fc 1000 Hz Gain +2.5 dB Q 1.20`<br>`Filter 6: ON PK Fc 4000 Hz Gain +4.5 dB Q 1.60` |
| **Bandas fijas del perfil** (no las mueve ningún dial) | `Filter 2: ON PK Fc 120 Hz Gain +2.0 dB Q 1.40`<br>`Filter 8: ON HSC 6 dB Fc 10000 Hz Gain -1.0 dB` | Idénticas |
| **`Preamp`** (automático, `ApoManager.cs:125-127`) | `Preamp: -2.4 dB` *(`-round(6.0 × 0.4, 1)`)* | `Preamp: -2.8 dB` *(con `Footsteps=100`)* |

#### Volcado completo con valores por defecto (`Footsteps=85, Gunshots=80, Jumpscare=80, Bass=70, Spatial=70`)

```text
Device: all

Preamp: -2.4 dB

# --- Ecualización Táctica Multibanda ---
# Sub-Bass & Blast Cut
Filter 1: ON HP Fc 40 Hz
# Footstep Body
Filter 2: ON PK Fc 120 Hz Gain +2.0 dB Q 1.40
# De-Mud
Filter 3: ON PK Fc 400 Hz Gain -3.2 dB Q 1.10
# Gear/Interact
Filter 4: ON PK Fc 1000 Hz Gain +1.8 dB Q 1.20
# Footstep Attack (CRITICAL)
Filter 5: ON PK Fc 2800 Hz Gain +6.0 dB Q 2.00
# Movement/Reloads
Filter 6: ON PK Fc 4000 Hz Gain +3.2 dB Q 1.60
# Heavy Shot Snap Cut
Filter 7: ON PK Fc 6000 Hz Gain -6.0 dB Q 1.80
# Air/Fatigue Reduction
Filter 8: ON HSC 6 dB Fc 10000 Hz Gain -1.0 dB

# --- Compresor Dinámico Inteligente (Atenuador de Disparos) ---
# Threshold: -22.8 dBFS | Ratio: 6.0:1 | Attack: 0.8ms | Release: 90.0ms
```

*(Nota: los botones `BtnSrcMute*` de `View01Signal` no escriben en `config.txt`.)*

---

## 6. Mapa de accesibilidad en U1.1 (cero filas sin acceso)

| Vista / grupo de controles | Cómo se llega desde la nueva navegación de 4 secciones (`Mixer`, `Clips`, `Rutas`, `Configuración`) |
|---|---|
| `AppShellView` (sidebar, barra superior, `AudioSummaryText`, `Bypass`, `Rutas`) | Siempre visible |
| `AudioStudioView` (perfiles rápidos, medidores Juego/Mic, `QuickTrimSlider`, `Bypass` Mic) | Sección **Mixer** (pantalla inicial) |
| `ViewClipsPlaceholder` (Clips) | Sección **Clips** |
| `View06Routes` (dispositivos, `INICIAR/DETENER` rutas, preset, `SldRouteFootsteps`, medidores, salud) | Sección **Rutas** (o botón `Rutas` en barra superior/inferior) |
| `View05Settings` (`CmbSettingsDevice`, controles desactivados `Próximamente`, `ABRIR RUTAS Y DISPOSITIVOS`) | Sección **Configuración** (o botón `Diagnóstico`) |
| `HomeView` (`BYPASS JUEGO/MIC`, presets, `Estándar/Máxima`, `HomeFootstepsSlider`, `HomeTrimSlider`) | **Configuración → Vistas anteriores → `Inicio (HomeView)`** |
| `GamingView` (presets, `GamingFootstepsSlider`, `ToggleBypassCommand`) | **Configuración → Vistas anteriores → `GamingView`** |
| `VoiceView` (`Bypass Mic`, `RNNoise/DFN3`, `VoiceGateSlider`, `EQ vocal`, `EqCurveView`) | **Configuración → Vistas anteriores → `VoiceView`** |
| `MixerView` (lista informativa de canales) | **Mixer → `Abrir Mixer`** o **Configuración → Vistas anteriores → `MixerView`** |
| `View01Signal` (consola clásica: dials, toggles, mutes) | **Configuración → Vistas anteriores → `Consola (View01Signal)`** |
| `View02Plot` (curva EQ, `BtnMonitorA`/`BtnMonitorB`) | **Configuración → Vistas anteriores → `Curva EQ (View02Plot)`** |
| `View03Mixer` (mezclador Windows clásico, `DIM -20`) | **Configuración → Vistas anteriores → `Mezclador Win (View03Mixer)`** |
| `View04Microphone` (grabación de prueba C#, `CmbMicNoiseLevel`, EQ, `BtnMicRoute`) | **Configuración → Vistas anteriores → `Micro legacy (View04)`** |

