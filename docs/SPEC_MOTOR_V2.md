# Audio_HD — Especificación del Motor v2

> **Rol:** Analista de Sistemas (Claude) → Implementador (Codex).
> **Prioridad:** primero que funcione y se OIGA la diferencia; la UI/UX viene después.
> **Fecha:** 2026-11-26

---

## 0. Nota para el implementador

- `AGENTS.md` dice que el motor es C++, pero **hoy todo el código es C# (.NET 9 + WPF + NAudio)**. No existe ningún `.cpp`. Este documento define el motor nativo que todavía hay que crear.
- Idioma: comentarios y documentación en español; código, identificadores y commits en inglés.
- Cambios quirúrgicos sobre el C# existente. El motor nativo es código nuevo.
- Cada fase tiene **criterios de aceptación medibles**. Una fase no está terminada hasta que pasan sus pruebas.

---

## 1. Diagnóstico: por qué los efectos casi no se notan

### 1.1 Audio de juego (audífonos)

| # | Problema | Dónde | Efecto audible |
|---|---|---|---|
| G1 | **El compresor no existe.** Solo se escribe como comentario `#` en el `config.txt` de Equalizer APO. APO no trae compresor nativo. | `Core/Apo/ApoManager.cs` → `GenerateApoConfigText` | La "supresión de disparos" y el realce de pasos débiles no ocurren. Es la mitad del efecto prometido. |
| G2 | **Preamp negativo sin compensar el volumen.** `Preamp = -0.4 × maxBoost`. | mismo método | Con el efecto activo todo suena más bajo. El oído percibe lo más bajo como peor, así que el A/B engaña. |
| G3 | **EQ estático y tímido**: un realce de +5 dB con Q=2 en una sola banda. | `profiles/*.json` | Sin la dinámica, un EQ fijo realza los pasos y los disparos por igual. |
| G4 | **No se verifica que APO esté instalado en el dispositivo destino.** Si el juego sale por el cable de Voicemeeter y APO no está instalado en ese endpoint, el efecto no hace nada. | `ApoManager.IsApoInstalled()` solo revisa que exista la carpeta | Puede que el efecto ni siquiera se esté aplicando. |
| G5 | No hay espacialización, crossfeed ni realce de transitorios. | — | Justo lo que hace que Sonar o Quantum "se noten". |

### 1.2 Micrófono

| # | Problema | Dónde | Efecto audible |
|---|---|---|---|
| M1 | **El gate solo atenúa −18 dB** (`AttenuatedGain = 0.126`). | `VoiceProcessor.cs` | El ruido se sigue oyendo entre palabras. |
| M2 | **La supresión de fondo es primitiva**: 3 bandas con filtros de un polo (6 dB/oct) y una reducción máxima de −12 dB (`minimumGain 0.25`). | `BackgroundSuppressor` | Inaudible frente a RNNoise (20–30 dB o más de reducción sin artefactos). |
| M3 | **El compresor detecta pico muestra por muestra**, sin RMS ni rodilla, a 3:1. | `ApplyDynamics` | Distorsiona un poco y no da "voz de radio". |
| M4 | El EQ por defecto es +3 dB de presencia y 0 dB de cuerpo. | `VoiceEqSettings.Default` | Cambio casi imperceptible. |
| M5 | 30 ms de latencia WASAPI más el procesamiento en C# con GC. | `MicrophoneCaptureService` | Riesgo de clics y monitoreo incómodo. |

**Conclusión:** no es culpa del lenguaje de la UI. Los efectos son débiles **por diseño** (ganancias tímidas, etapas que faltan, sin compensar el volumen). El motor v2 lo corrige desde la raíz.

---

## 2. Visión del producto (contra la competencia)

| Competidor | Lo que tomamos | Lo que evitamos |
|---|---|---|
| SteelSeries Sonar | Calidad de efectos: IA de ruido, EQ paramétrico, mezcla separada, dispositivos virtuales | Hasta ~45 % de pérdida de rendimiento en juegos; UI recargada que cansa |
| Elgato Wave Link | Minimalismo, claridad, consumo moderado | Efectos pobres; atado a su hardware |
| Voicemeeter | Enrutamiento flexible | Experiencia legacy |
| JBL Quantum / ReaPlugs | Carácter de sus efectos (EQ, compresión, gate, sustracción espectral) | Depender de su software |

**Promesa del producto:** calidad de estudio con un costo de rendimiento que no se nota en el juego, y una interfaz que no cansa.

---

## 3. Presupuestos no negociables (requisitos no funcionales)

| Métrica | Objetivo | Cómo se mide |
|---|---|---|
| CPU del motor (cadenas de juego y micro activas, 48 kHz) | **≤ 2 % de un núcleo** (nivel RNNoise); ≤ 5 % en el modo IA "Max" | `audiohd_bench`: factor de tiempo real ≥ 50× por cadena |
| Impacto en los FPS del juego | **< 1 %** en un benchmark repetible | Misma escena, 3 corridas con y sin motor |
| RAM del motor (proceso nativo) | **≤ 30 MB** | Administrador de tareas, working set privado |
| RAM de la UI | No importa para el audio: la UI se puede cerrar y el motor sigue | — |
| Latencia añadida (juego) | **≤ 10 ms** de ida a vuelta | Prueba de loopback con impulso |
| Latencia añadida (micro) | **≤ 20 ms** (incluye el frame de 10 ms de RNNoise) | Prueba de loopback |
| Dropouts | **0** en 2 h de uso con juego + Discord | Contador de underruns del motor |
| Bypass estable | **Bit a bit idéntico** a la entrada retardada por la latencia de la cadena | Null test alineado (resta = −∞ dB) |

### Reglas del hilo de audio (obligatorias)
- Prohibido en `process()`: asignar memoria, locks, E/S, logging, excepciones, llamadas al sistema.
- Parámetros de UI a audio mediante una **cola lock-free SPSC**. Medidores de audio a UI mediante un ring buffer atómico.
- Suavizado de parámetros (≈20 ms) para que mover un control nunca produzca clics.
- Hilo con prioridad **MMCSS "Pro Audio"** (`AvSetMmThreadCharacteristicsW`), WASAPI **event-driven**.
- Precisión: muestras en `float`, estado de los biquads en `double` (TDF-II transpuesta). Denormales a cero (FTZ/DAZ).

---

## 4. Arquitectura

```
┌──────────────────────────────────────────┐
│  Audio_HD UI  (C# WPF, ya existe)        │  perfiles, detección de juego,
│  - se puede cerrar a la bandeja          │  HID Quantum, ajustes
└───────────────┬──────────────────────────┘
                │ Named pipe (control, JSON)  +  memoria compartida (medidores)
┌───────────────▼──────────────────────────┐
│  AudioHD.Engine.exe  (C++20, nativo)     │  proceso independiente:
│  ┌────────────┐   ┌──────────────────┐   │  si la UI se cuelga o hace GC,
│  │ GameChain  │   │ MicChain         │   │  el audio no se entera
│  └─────▲──────┘   └───────▲──────────┘   │
│        │ WASAPI           │ WASAPI       │
└────────┼──────────────────┼──────────────┘
   Cable virtual        Micrófono físico
   (salida del juego)        │
        │                    ▼
        ▼               Cable virtual → Discord / juego (micro virtual)
   Audífonos
                ┌──────────────────────────┐
                │ AudioHD.Dsp (lib C++)    │ ← núcleo compartido por Engine,
                │ + C ABI (audiohd_dsp.dll)│   CLI, pruebas y un futuro plugin
                └──────────────────────────┘
```

### Decisiones de arquitectura (ADR)

| ADR | Decisión | Por qué |
|---|---|---|
| ADR-1 | El DSP va en **C++20 nativo**; C# solo para UI y control | Sin pausas del GC en el audio; acceso al ecosistema DSP (RNNoise, WebRTC, SIMD) |
| ADR-2 | **El motor corre en su propio proceso** (`AudioHD.Engine.exe`) | Aislamiento de fallos; RAM mínima con la UI cerrada; la UI WPF ya no influye en el audio |
| ADR-3 | El audio de juego pasa por **nuestro propio host WASAPI** con un cable virtual (VB-Cable o Voicemeeter, que ya usa el usuario), no por Equalizer APO | APO no tiene compresor ni dinámica, y su host VST2 depende de un SDK que Steinberg ya no licencia. Con nuestro host controlamos toda la cadena |
| ADR-4 | Equalizer APO queda como **modo "Lite" (solo EQ)** de respaldo | Ya funciona; latencia cero; útil en equipos sin cable virtual |
| ADR-5 | Driver virtual propio (`Audio_HD_Driver`) **más adelante (F6)** | Requiere firma de driver (certificado EV y attestation de Microsoft); es un riesgo alto para la fase actual |
| ADR-6 | Toda la DSP se valida **offline con archivos WAV** antes de tocar el tiempo real | Pruebas repetibles y deterministas, comparables contra valores de referencia |

---

## 5. Cadenas de procesamiento

### 5.1 GameChain (audífonos): "oír pasos sin que los disparos revienten"

```
in → [1] Input Trim → [2] PEQ 10 bandas → [3] Dynamic EQ "Pasos"
   → [4] Compresor multibanda (3 bandas) → [5] Transient Shaper (medios)
   → [6] Spatial (HRTF si la fuente es 7.1 / crossfeed si es estéreo)
   → [7] Limitador true-peak con lookahead → [8] Loudness Match → out
```

| Etapa | Especificación | Equivalente "REA" |
|---|---|---|
| 1 Input Trim | ±12 dB, suavizado | — |
| 2 PEQ | 10 bandas biquad RBJ (PK, LS, HS, HP, LP; HP/LP de 12/24/48 dB/oct). Respuesta ±0.1 dB respecto a la teoría | ReaEQ |
| 3 **Dynamic EQ "Pasos"** | Banda 1.5–4.5 kHz que **realza solo cuando la banda está baja** (expansión hacia arriba: hasta +9 dB por debajo de −40 dBFS, 0 dB por encima de −20 dBFS). Ataque 5 ms, release 120 ms. **Es el diferenciador clave**: sube pasos lejanos sin volver chillones los disparos | — |
| 4 Multibanda | Crossovers Linkwitz-Riley de 4.º orden a 200 Hz y 4 kHz (suma plana ±0.05 dB). Por banda: detector RMS (ventana 5–10 ms), rodilla suave de 6 dB, ratio 1–10:1, ataque 1–50 ms, release 50–500 ms. Graves: atenúa explosiones. Medios: compresión hacia arriba para sonidos débiles | ReaXcomp |
| 5 Transient Shaper | Diferencia de envolventes rápida/lenta en la banda media; ±6 dB de ataque. Más definición de pisadas y recargas | — |
| 6 Spatial | **Steam Audio** (Apache-2.0) o convolución propia con HRTF SOFA vía `libmysofa` (BSD). Crossfeed tipo Bauer para estéreo. Desactivado por defecto (en algunos juegos competitivos empeora la localización) | — |
| 7 Limitador | Lookahead de 1.5 ms, true-peak (oversampling ×4 en la detección), techo de −1 dBTP. Nunca recorta | — |
| 8 **Loudness Match** | Mide LUFS a corto plazo (ITU-R BS.1770) con y sin efecto y compensa. **El botón A/B compara al mismo volumen** | — |

**Macro para el usuario:** un control "Pasos 0–100" que mueve a la vez 3, 4 y 5 según una curva predefinida. El usuario normal toca un solo control; el panel avanzado expone todo.

### 5.2 MicChain: "voz de streamer sin ruido"

```
mic → [1] HPF 80 Hz → [2] WebRTC APM (AEC3 opcional, AGC2)
    → [3] Supresión de ruido IA (RNNoise | DeepFilterNet "Max" | Huella de ruido)
    → [4] Gate / Expander → [5] EQ voz (4 bandas) → [6] De-esser
    → [7] Compresor RMS → [8] Limitador → out (micro virtual)
```

| Etapa | Especificación | Equivalente "REA" |
|---|---|---|
| 1 HPF | Butterworth de 12 dB/oct, 60–150 Hz | ReaEQ |
| 2 WebRTC APM | `webrtc-audio-processing` (BSD-3). AEC3 solo si hay altavoces; AGC2 digital con objetivo de −18 dBFS RMS | — |
| 3a **RNNoise** (por defecto) | Frames de 10 ms a 48 kHz (480 muestras). Reducción de 20–30 dB o más. CPU muy baja | — |
| 3b **DeepFilterNet3** (modo "Max") | ONNX Runtime en CPU; activable. Mejor con ruido no estacionario (teclado, ventilador variable) | — |
| 3c **Huella de ruido** | Sustracción espectral: STFT de 1024 con hop de 256, aprende el ruido en 2 s de silencio, reducción configurable con piso | ReaFIR (subtract) |
| 4 Gate / Expander | Rango hasta −60 dB (no −18 dB), histéresis de 3 dB, hold de 150 ms, ataque de 1 ms con lookahead de 2 ms para no cortar consonantes | ReaGate |
| 5 EQ voz | Cuerpo de 150–250 Hz, recorte de "caja" en 300–500 Hz, presencia de 2–5 kHz y aire con high-shelf a 10 kHz. Valores por defecto **audibles** (presencia +4 a +6 dB) | ReaEQ |
| 6 De-esser | EQ dinámico de banda angosta entre 5 y 9 kHz, umbral relativo | — |
| 7 Compresor | Detector RMS de 10 ms, rodilla de 6 dB, 3:1 a 6:1, ataque de 5 ms, release de 80 ms, makeup automático | ReaComp |
| 8 Limitador | Lookahead de 1 ms, −1 dBFS | — |

**Macros:** "Limpieza 0–100" (mueve 3 y 4) y "Radio 0–100" (mueve 5 y 7).

### 5.3 Presets de referencia (deben sonar claramente distintos)
`Competitive FPS`, `Immersive`, `Music/Flat`, `Voice Clean`, `Voice Broadcast`. Cada preset es un JSON versionado y validado con un schema.

---

## 6. Estructura de código nueva

```
Audio_HD_Engine/                 (C++20, CMake)
  CMakeLists.txt
  dsp/                           AudioHD.Dsp (librería estática, sin dependencias del SO)
    include/audiohd/*.hpp        Biquad, Crossover, Compressor, Limiter, DynamicEq,
                                 TransientShaper, Gate, Loudness, ParamSmoother, Chain
    src/*.cpp
  capi/                          audiohd_dsp.dll: C ABI estable (create/process/set_param/destroy)
  engine/                        AudioHD.Engine.exe: WASAPI, MMCSS, IPC, enrutamiento
  cli/                           audiohd_cli: in.wav → out.wav --preset X
  bench/                         audiohd_bench: factor de tiempo real por cadena
  tests/                         doctest: pruebas unitarias y valores de referencia
  third_party/                   rnnoise, webrtc-apm, dr_wav, (luego: steam-audio, libmysofa, onnxruntime)
```

La UI C# se comunica **solo por IPC** con el motor. `VoiceProcessor.cs` y la parte DSP de `MicrophoneCaptureService.cs` quedan obsoletos cuando termine F2; no se borran hasta que el motor los sustituya y pase las pruebas.

---

## 7. Fases y criterios de aceptación

### F1 — Núcleo DSP + banco de pruebas (sin tiempo real)
- CMake con MSVC x64, C++20, `/O2 /arch:AVX2` (con ruta SSE2 de respaldo).
- Implementar: `Biquad`, `ParamSmoother`, `Crossover` LR4, `Compressor` (RMS y rodilla), `Limiter` (lookahead y true-peak), `Gate`, `DynamicEq`, `LoudnessMeter` (BS.1770), `Chain`.
- `audiohd_cli` y `audiohd_bench`.
- **Aceptación:**
  - [x] PEQ: magnitud a 20 Hz–20 kHz dentro de ±0.1 dB de la fórmula analítica RBJ.
  - [x] Suma de crossovers plana ±0.05 dB.
  - [x] Curva estática del compresor dentro de ±0.25 dB de la teórica (rampas de seno a 1 kHz).
  - [x] El limitador nunca supera −1 dBTP con ruido rosa a +12 dB.
  - [x] Bypass bit a bit (null test).
  - [x] Cero asignaciones en `process()` (verificado con un hook de `operator new` en las pruebas).
  - [x] `audiohd_bench`: GameChain ≥ 100× tiempo real en un núcleo.

**Verificación de F1 (2026-11-26, MSVC x64 Release).** CTest aprobó 5/5 pruebas, incluidas la CLI WAV y la ABI C. Las pruebas DSP aprobaron 9 casos y 47 comprobaciones.

| Criterio | Medición |
|---|---:|
| PEQ, desviación máxima de 20 Hz a 20 kHz | 0,000016 dB |
| Suma LR4, desviación máxima en dos y tres vías | < 0,000001 dB |
| Curva estática del compresor, error máximo a 1 kHz | 0,000124 dB |
| Limitador con ruido rosa a +12 dB | −1,696 dBTP |
| Bypass | Muestras idénticas bit a bit |
| Hook de operator new durante process | 0 asignaciones |
| GameChain a 48 kHz estéreo, un hilo fijado a una CPU lógica | 113,75× AVX2 y 121,96× SSE2 |

Procedimiento reproducible en [Audio_HD_Engine/README.md](../Audio_HD_Engine/README.md).

### F1.1 — Correcciones de la revisión de F1 (obligatorias antes de F2)

**Revisión (2026-11-26).** La compilación limpia pasó; las pruebas DSP, el benchmark y la ABI C también pasaron (4/4; la prueba de la CLI WAV no se registró porque CMake no encontró Python). Los siete criterios de F1 se cumplen. Las sondas de comportamiento encontraron estos defectos, que esos criterios no cubrían:

| # | Severidad | Defecto | Evidencia medida | Dónde |
|---|---|---|---|---|
| R1 | **Alta** | **El limitador no tiene rampa de ataque.** La lookahead solo adelanta el cambio; la ganancia salta en una sola muestra (`gain_ = std::min(target, …)`). Justo en los disparos produce clics y distorsión. | Ruido con onset brusco a +6 dBFS: **8,75 dB de salto en 1 muestra**, 25,9 dB de reducción | `dsp/src/limiter.cpp` `Limiter::process` |
| R2 | Media | **El trim queda anulado por el Loudness Match.** `inputMeter_` mide la entrada antes del trim, así que la igualación compensa el trim (hasta ±6 dB). | Trim de −10 dB → la salida solo baja **2,4 dB** | `dsp/src/chain.cpp` `Chain::process` |
| R3 | Media | **El EQ dinámico "Pasos" también realza el piso de ruido.** No tiene un límite inferior: a −60 dBFS aplica el realce completo. Sube el siseo en los silencios. *(Hueco de la especificación, no error de Codex.)* | Tono de 2,6 kHz a −60 dBFS: **+7,13 dB** (igual que a −45 dBFS) | `dsp/src/dynamics.cpp` `DynamicEq::process` |
| R4 | Media (bloquea F3) | **El bypass no compensa la latencia ni hace crossfade.** Con un limitador activo, el camino procesado va 72 muestras atrasado. Al conmutar, la señal salta en el tiempo y la ganancia cambia de golpe, lo que produce un clic en el A/B. | Deducido del código; con `music-flat` (latencia 0) no aparece | `Chain::process`, rama `bypass_` |
| R5 | Baja | Los medios del multibanda solo comprimen hacia abajo; la especificación pide compresión hacia arriba para los sonidos débiles. | Revisión de código | `Compressor`, `Chain::processGame` |
| R6 | Baja | Los setters (`setBypass`, `setTrim`, `setFootsteps`) no son seguros entre hilos. Es aceptable en F1 (la ABI exige serializar), pero F2 lo necesita resuelto. | Revisión de código | `Chain`, `capi/` |

**Correcciones requeridas:**

- **R1:** después del detector de pico, aplicar una rampa de ataque a la ganancia que dure toda la lookahead. Por ejemplo, un filtro mínimo móvil de la ganancia objetivo con la longitud de la lookahead, seguido de un suavizado (media móvil o un filtro de 2 polos) de esa misma longitud. La ganancia debe llegar al objetivo exactamente cuando el pico sale de la línea de retardo. Se mantienen el techo true-peak y la release de 65 ms.
- **R2:** medir el nivel "dry" del Loudness Match **después** del trim (o excluir el trim de la comparación).
- **R3:** añadir un umbral inferior al EQ dinámico. Sin realce por debajo de −70 dBFS en la banda, realce completo entre −55 y −40 dBFS, y una transición suave entre esos tramos. Los umbrales son parámetros del preset.
- **R4:** el camino del bypass debe pasar por una línea de retardo igual a `latencyFrames()`. El cambio entre procesado y bypass usa un crossfade de igual potencia de 10–20 ms. El null test se hace contra la entrada retardada.
- **R5:** en el compresor de la banda media, añadir una región de compresión hacia arriba con un umbral inferior, una ganancia máxima de +6 dB y una ratio configurables. Por debajo de −70 dBFS no hay ganancia.
- **R6:** se deja para F2, con una cola SPSC lock-free de parámetros (sección 3).

**Aceptación de F1.1 (pruebas nuevas en `tests/dsp_tests.cpp`):**
  - [x] Limitador con onset brusco de ruido a +6 dBFS: el mayor salto de ganancia entre muestras es ≤ 0,5 dB y el techo sigue ≤ −1 dBTP.
  - [x] Limitador con un seno de 1 kHz 10 dB por encima del techo, en régimen estable: THD+N ≤ −40 dB.
  - [x] Con Loudness Match activo, un trim de −10 dB baja la salida 10 ± 0,5 dB.
  - [x] EQ dinámico con amount 0,85: tono de 2,6 kHz a −75 dBFS con realce ≤ +0,5 dB; a −45 dBFS, ≥ +6,5 dB; a −15 dBFS, ≤ +0,5 dB.
  - [x] Bypass en `competitive-fps`: al conmutar en ambos sentidos con un seno de 440 Hz, ninguna diferencia entre muestras consecutivas supera 1,1× la máxima natural del seno. En bypass estable, la salida es bit a bit la entrada retardada `latencyFrames()` muestras.
  - [x] Compresión hacia arriba en medios: una señal en la banda a −50 dBFS sube al menos +3 dB, y una a −75 dBFS no sube.
  - [x] Las pruebas anteriores de F1 siguen pasando, incluido el benchmark ≥ 100×.
  - [x] `cli_test.py` se registra en CTest; si no se encuentra Python, CMake avisa con un warning visible.

**Verificación de F1.1 (MSVC x64 Release).** CTest aprobó 5/5 pruebas. El banco DSP aprobó 15 casos y 71 comprobaciones.

| Criterio | Resultado |
|---|---:|
| R1. Salto máximo de ganancia con ruido rosa a +6 dBFS | 0,154 dB |
| R1. Pico de salida con ese onset, medido a 4× | −2,420 dBTP |
| R1. THD+N de la prueba sintética en régimen estable | −147,64 dB |
| R2. Cambio de salida con trim de −10 dB y Loudness Match activo | −9,997 dB |
| R3. Realce a −75, −45 y −15 dBFS pico | 0 / +7,133 / 0 dB |
| R4. Salto máximo al conmutar y al invertir el fundido | 1,036× el salto natural a 440 Hz |
| R4. Bypass estable, 72 muestras de retardo en Competitive FPS a 48 kHz | Idéntico bit a bit |
| R5. Realce a −50 y −75 dBFS RMS | +5,961 / 0 dB |
| Benchmark GameChain a 48 kHz, un hilo fijado a una CPU lógica | 119,41× AVX2 y 127,47× SSE2 |

Se comprobó que CTest registra la prueba WAV con Python y que CMake emite el aviso requerido en una configuración aislada sin Python. La prueba WAV incluye el bypass offline con la latencia compensada.

**Revisión de F1.1 (2026-11-26, analista).** Hice una compilación limpia independiente: CTest 5/5. Repetí las sondas de comportamiento:

| Sonda | Antes (F1) | Ahora (F1.1) | Estado |
|---|---:|---:|---|
| Salto de ganancia del limitador con onset brusco de ruido | 8,75 dB | 0,60 dB (otra señal; Codex midió 0,154 dB) | Aprobado; queda en el borde del criterio con esta señal |
| Trim de −10 dB con Loudness Match | −2,4 dB | −10,1 dB | Aprobado |
| Ruido de fondo de −65 dBFS con Pasos al 85 % | +1,4 dB | 0,0 dB | Aprobado |
| Bypass en `competitive-fps` (72 muestras), ida y vuelta | Sin crossfade | 1,022× el salto natural | Aprobado |
| Cadena completa con ambiente continuo de −60 a −20 dBFS | — | De +0,8 a −1,7 dB netos | Aprobado: no infla el ambiente |
| Contraste entre disparos y pasos (entrada de 33,5 dB) | 15,8 dB | 15,8 dB | El efecto principal se conserva |
| **THD+N del limitador con un seno grave a +9 dBFS** | — | **50 Hz: −22,5 dB · 100 Hz: −28,4 dB** · 1 kHz: −147,9 dB | **Nuevo defecto R7** |

### F1.2 — Distorsión del limitador en graves (al inicio de F2)

| # | Severidad | Defecto | Evidencia | Dónde |
|---|---|---|---|---|
| R7 | Media | La release de 65 ms empieza entre dos semiciclos de una onda grave. Si el periodo supera la ventana de lookahead (1,5 ms), la ganancia sube y vuelve a bajar en cada ciclo. Esa modulación distorsiona explosiones y graves cuando el limitador trabaja fuerte. El criterio de F1.1 solo probaba 1 kHz, donde la ventana siempre contiene un pico; fue un hueco de la especificación. | THD+N de −22,5 dB a 50 Hz (≈ 7,5 %) y de −28,4 dB a 100 Hz | `dsp/src/limiter.cpp` |

**Corrección:** añadir un **hold** de 20 ms (configurable) antes de la release: la ganancia mínima se mantiene 20 ms después del último pico. Opcionalmente, una release dependiente del programa (rápida tras transitorios aislados, lenta con reducción sostenida). No cambia la latencia.

**Aceptación de F1.2:**
  - [x] Seno a +9 dBFS (10 dB sobre el techo), en régimen estable: THD+N ≤ −40 dB a 50 Hz y a 100 Hz, y ≤ −60 dB a 1 kHz.
  - [x] Siguen pasando todas las pruebas de F1 y F1.1, incluidos el techo ≤ −1 dBTP, el salto de ganancia ≤ 0,5 dB por muestra y el benchmark ≥ 100×.
  - [x] El salto de ganancia por muestra se mide también con un onset de ruido rosa a +12 dBFS (no solo a +6 dBFS).

**Verificación de R7 previa a F2.** THD+N de −148,95 / −148,34 / −149,78 dB a 50 / 100 / 1.000 Hz. Con onset a +12 dBFS, el salto máximo fue 0,135 dB y el pico de salida −1,545 dBTP. CTest pasó 5/5, con GameChain a 122,91× en AVX2 y 125,47× en SSE2.

### F2 — Cadena de micrófono en tiempo real
- Integrar RNNoise y WebRTC APM (AGC2, AEC3 opcional).
- `AudioHD.Engine.exe`: captura WASAPI event-driven del micro, MicChain, salida al cable virtual. MMCSS "Pro Audio".
- **Aceptación:**
  - [ ] Grabación de prueba (voz + ventilador + teclado): el ruido de fondo baja ≥ 20 dB en los silencios; la voz no se corta (escucha y espectrograma).
  - [ ] Latencia ≤ 20 ms medida.
  - [ ] 2 h sin underruns con Discord abierto.
  - [ ] CPU del motor ≤ 2 % de un núcleo. **Enmienda:** ≤ 3 % de un núcleo para la MicChain con RNNoise (ver F2.1).

**Revisión intermedia de F2 (2026-11-26, analista).** F2 sigue en curso: Codex está optimizando la CPU y falta la prueba de 2 h. F1.2 queda **aprobada**: mi sonda mide un THD+N de −147 dB a 50 y 100 Hz (antes −22,5 dB) y CTest pasa 5/5 en una compilación limpia. Lo que hay de F2 va bien encaminado:
- El hilo WASAPI nunca espera al hilo DSP; se comunican por colas SPSC correctas (acquire/release).
- Los dos hilos usan MMCSS y el modo event-driven, con periodo bajo vía `IAudioClient3`.
- Hay compensación de deriva de reloj entre el micro y el cable virtual, que evita cortes tras horas de uso.
- Se rechaza enrutar a un cable virtual que sea la salida predeterminada (evita la realimentación).

Espectrograma de la mezcla de prueba: en los silencios el ruido desaparece por completo, así que el criterio de ≥ 20 dB se cumple a la vista. Aparecen cuatro detalles para escuchar y corregir.

### F2.1 — Ajustes de la revisión de F2 (antes de cerrar F2)

| # | Severidad | Hallazgo | Corrección |
|---|---|---|---|
| R8 | Media | **AGC2 va antes de RNNoise.** El AGC estima el nivel de voz con la señal todavía sucia y sube el ruido en las pausas (hasta +12 dB) antes de que RNNoise lo limpie. Además, sus cambios de ganancia alteran el fondo que RNNoise está aprendiendo. | Orden: HPF → trim → **RNNoise → AGC2** → gate → EQ/compresor/limitador. |
| R9 | Media | **El gate corta en seco el final de las palabras.** En el espectrograma, cada segmento de voz termina en un borde vertical y el resto es silencio digital absoluto. El hold de 150 ms con release lineal hasta −60 dB se suma a la reducción de RNNoise. | En la MicChain: hold de 250 ms, release de 200 ms con curva exponencial y rango de **−40 dB** (no −60). Exponer el hold como parámetro. Validar de oído que no se coman finales como "s" o "t". |
| R10 | Media | **RNNoise 0.1 se parchea con reemplazos de texto en CMake** (VLAs, inyección de SIMD) para bajar la CPU. Es frágil y difícil de mantener. Las dependencias viven en `build-f2-deps/`, un directorio de compilación. | Evaluar **RNNoise 0.2** (xiph), que según su publicación trae un modelo mejor y optimizaciones SIMD de x86 propias; verificar ambas cosas. Fijar las dependencias con `FetchContent` (URL + SHA256) o versionarlas en `third_party/`. No modificar fuentes de terceros. |
| R11 | Baja | El objetivo de 2 % de CPU era arbitrario: RNNoise por sí solo consume cerca de eso. 2,45 % de un núcleo ≈ 0,3 % de un CPU de 8 núcleos, frente a la pérdida de ~45 % de Sonar. | Criterio enmendado a ≤ 3 % de un núcleo. No dedicar más tiempo a micro-optimizar. |
| R12 | Baja | **Clics de teclado y zumbido del ventilador mientras se habla.** En los segmentos de voz quedan rayas verticales (teclado) y líneas horizontales cerca de 250 y 750 Hz (ventilador). Es una limitación conocida de RNNoise, y el realce de presencia (+4 dB a 3,1 kHz) más el AGC la hacen más audible. | No bloquea F2. Se resuelve en F5 (DeepFilterNet "Max" y huella de ruido). Mientras tanto, revisar que el AGC no esté subiendo los clics (ver R8). |
| R13 | Baja | La compensación de deriva interpola linealmente; con una fracción cerca de 0,5 durante mucho tiempo atenúa un poco los agudos. | Interpolación cúbica de Hermite (4 puntos); el costo es mínimo. |
| R14 | Baja (requisito de F4) | Si el micrófono o el cable se desconectan (`AUDCLNT_E_DEVICE_INVALIDATED`), el motor termina; no se recupera. | En F4: reconexión automática y escucha de cambios de dispositivo predeterminado (`IMMNotificationClient`). |
| R15 | Baja | La mezcla a mono promedia los canales. Los micros "estéreo" que solo llevan señal en un canal pierden 6 dB. | Detectar el canal activo, o usar el canal de mayor nivel sostenido. |

**Aceptación de F2.1:**
  - [ ] R8–R10 corregidos; la latencia sigue ≤ 20 ms y la CPU ≤ 3 % de un núcleo.
  - [ ] Se entregan `entrada.wav` y `salida.wav` de la mezcla de prueba para escucharlos. **El usuario confirma de oído** que no se cortan finales de palabras.
  - [ ] **Prueba de 2 h hecha por el usuario** en una llamada real de Discord. En Discord: dispositivo de entrada **CABLE Output**, y **desactivar** la supresión de ruido (Krisp), la cancelación de eco y el control automático de ganancia, para no procesar la voz dos veces. Al final, el motor reporta 0 underruns, 0 overruns y 0 drops.

**Verificación de F2.1.** R8 y R9 implementados. Se añadieron R13 y R15 con pruebas de interpolación y selección del canal activo. El modelo ligero oficial de RNNoise 0.2 se compila sin parches con SIMD x86 de Xiph. En la misma mezcla y con AGC2, compuerta, compresor y limitador desactivados, la atenuación RMS durante las pausas pasó de 3,08 dB con 0.1 a 6,39 dB con 0.2.

La mezcla procesada por la cadena completa reduce 36,80 dB de ruido en las pausas y conserva el nivel de las ventanas activas según la prueba automática. Los WAV PCM de 16 bits a 48 kHz están en **Audio_HD_Engine/build-f2/mic-fixture**. Queda pendiente escuchar las consonantes finales.

RNNoise 0.2 añade 20 ms por sí solo y el DSP completo añade 23 ms. La prueba corta con JBL Quantum Stream y VB-CABLE midió un delta p95 de 23,5 ms y 5,94 % de un núcleo. En esa ejecución hubo una discontinuidad de captura tanto en la referencia como con DSP. Los criterios de latencia y CPU siguen abiertos, al igual que la llamada de dos horas.

**Revisión de F2.1 (2026-11-26, analista).** Verifiqué en el código:
- R8: RNNoise va antes de AGC2.
- R10: RNNoise 0.2 con el modelo *little*, traído con `FetchContent` y SHA256, sin parches.

Mediciones propias con el JBL Quantum Stream y VB-CABLE (30 s por corrida, mismo ejecutable `build-f2`):

| Corrida | CPU (% de un núcleo) | Latencia p50 | Underruns |
|---|---:|---:|---:|
| Referencia sin DSP | 0,63 % | 32,9 ms | 0 |
| DSP completo, corrida 1 | 1,77 % | 57,9 ms (p95 91,7 ms) | **3** (desde los 11 s) |
| DSP completo, corrida 2 | 3,02 % | 56,0 ms | **1** (a los 78 ms, en el arranque) |
| Sin RNNoise | 0,57 % | 37,2 ms | 0 |
| Sin AGC2 | 2,60 % | 57,9 ms | 0 |

Análisis objetivo de `entrada.wav` y `salida.wav`:
- En las pausas, el ruido baja de −41 a −125 dBFS de media. Los ceros digitales vienen de cuantizar a 16 bits un piso de unos −90 dBFS; no son un corte.
- **Las colas de las palabras se conservan.** Entre 0 y 300 ms después de cada uno de los 75 finales, la salida queda solo 2–3 dB por debajo de la entrada. R9 está resuelto en lo medible; falta la escucha del usuario.

Conclusiones:
1. **CPU:** el 5,94 % no se reproduce. Mido entre 1,8 % y 3,0 %, casi todo por RNNoise 0.2, que varía con la carga del equipo. Criterio: **mediana de 3 corridas ≤ 3 %**.
2. **Latencia:** el modelo de RNNoise 0.2 tiene capas convolucionales con un frame de retardo (`CONV1_DELAY`/`CONV2_DELAY` en `rnnoise_data_little.h`). Eso le suma 10 ms a los 10 ms del frame; es parte del modelo, no un error. Duplica la limpieza bruta frente a 0.1 (6,39 frente a 3,08 dB). **Enmienda:** latencia añadida del micro **≤ 30 ms** medida. En chat de voz, la red ya suma 50–150 ms, y Krisp o NVIDIA Broadcast están en ese rango. El límite de 10 ms del juego (F3) no cambia.
3. **Nuevo R16 (alto, bloquea la prueba de 2 h):** con DSP hay underruns que no aparecen en la referencia.
4. **Nuevo R17 (medio):** el benchmark de GameChain falla por ruido de medición, no por regresión. El mismo código midió de 113× a 122× antes y hoy de 94× a 112×.

### F2.2 — Estabilidad antes de la prueba de 2 h

| # | Severidad | Hallazgo | Corrección |
|---|---|---|---|
| R16 | **Alta** | Underruns con DSP (3 en 30 s en una corrida y 1 en el arranque en otra; 0 en la referencia). El colchón del FIFO (`max(blockSize, render.period) + render.period` ≈ 15 ms) no absorbe el salto entre hilos ni la entrega en ráfagas de 10 ms del JBL. Tras cada underrun, el re-cebado deja la latencia más alta (p95 de 91,7 ms). | (a) Objetivo del FIFO = `capture.period + 2 × render.period` cuando el DSP está activo. (b) **Adaptativo:** ante un underrun, subir el objetivo 1 ms (con tope +10 ms) y bajarlo despacio tras 60 s sin incidentes. (c) Calentar RNNoise y AGC2 con 10 frames de silencio antes de arrancar los streams. (d) Al re-cebar, rellenar con un fundido de 5 ms, no con silencio seco. (e) No contar el primer segundo como underrun si el stream todavía no se estabiliza, pero reportarlo aparte. |
| R17 | Media | `audiohd_bench` fija el hilo a la **primera** CPU lógica (CPU 0), que en Windows atiende la mayoría de interrupciones y DPC. Con el plan de energía "Equilibrado", la frecuencia también varía. Las fallas de CTest no son confiables. | Fijar a la **última** CPU lógica permitida, calentar ≥ 1 s y 7 rondas. El criterio de CTest usa la **mejor ronda** (estándar en microbenchmarks); la mediana se reporta aparte como información. |

**Aceptación de F2.2:**
  - [ ] 5 corridas de 60 s con el JBL y VB-CABLE: **0 underruns** después del primer segundo en todas; latencia añadida p95 ≤ 30 ms; mediana de CPU ≤ 3 %.
  - [x] `audiohd_bench` pasa 10 veces seguidas sin fallar en esta máquina.
  - [ ] Después, el usuario escucha `salida.wav` y hace la llamada de 2 h (ver F2.1).

**Medición R16 con JBL Quantum Stream y VB-CABLE.** Referencia sin DSP de 25 s con p95 de 34,9 ms. Las cinco corridas con DSP duraron 60 s y terminaron sin underruns, incluidos los del primer segundo, ni overruns, discontinuidades de captura o drops.

| Corrida | Underruns | Delta p95 | CPU de un núcleo |
|---|---:|---:|---:|
| 1 | 0 | 31,6 ms | 1,380 % |
| 2 | 0 | 30,1 ms | 2,161 % |
| 3 | 0 | 30,5 ms | 3,568 % |
| 4 | 0 | 31,4 ms | 5,521 % |
| 5 | 0 | 29,7 ms | 6,015 % |

La estabilidad de render pasó 5/5. La condición conjunta sigue abierta porque cuatro deltas p95 superaron 30 ms y la mediana de CPU fue 3,568 %. El informe de la ejecución está en **Audio_HD_Engine/build-f2/f22-jbl.log**.

**Medición R17.** CTest pasó 10 repeticiones consecutivas en AVX2 y 10 en SSE2 sobre la CPU lógica 19 con el plan Equilibrado. La menor de las mejores rondas fue 109,33× en AVX2 y 114,69× en SSE2. El umbral sigue en 100×. El informe está en **Audio_HD_Engine/build-f2/f22-bench.log**.

**Revisión de F2.2 (2026-11-26, analista).** R16 y R17 quedan **aprobados**. Corrí 3 veces más con el JBL: 0 underruns en una corrida de 60 s; en otra hubo 1, la reserva adaptativa subió el objetivo de 992 a 1040 frames y no se repitió. El benchmark corre fijado a la CPU 19 con la mejor ronda y pasa 10/10.

Los dos criterios que quedan abiertos están mal medidos, no son defectos del motor:

1. **La CPU por tiempo de hilo no sirve en esta máquina.** El mismo binario, con la misma entrada, midió 1,2 %, 1,7 %, 3,1 %, 5,1 % y 5,6 % en el DSP (registro de Codex), y 4,0 % y 5,3 % en mis corridas. Una variación de 5× con trabajo idéntico es ruido. Mientras tanto corrían procesos pesados (`serein` con más de 11.000 s de CPU, Roblox, Firefox). El tiempo de hilo depende de la frecuencia del CPU (plan "Equilibrado") y de compartir núcleo físico con otro hilo por Hyper-Threading. **El costo del algoritmo se mide offline, igual que GameChain.**
2. **La latencia sobra por el periodo de render.** El motor pide 256 frames al cable (`render(output, …, 256)` en `wasapi.cpp`), así que el objetivo del FIFO es `480 + 2 × 256 = 992` frames. Pidiendo el periodo mínimo que permite `IAudioClient3` (128 frames o menos en VB-CABLE), el objetivo baja a ≈ 736 y la latencia añadida unos 5 ms (≈ 26 ms). El periodo de captura (480) lo impone el JBL por USB.

### F2.3 — Cierre de F2 (criterios corregidos)

| # | Cambio |
|---|---|
| R18 | **Benchmark offline de la MicChain** (`audiohd_bench --mic`), con el mismo método de R17: CPU lógica fija, mejor de 7 rondas, RNNoise + AGC2 + gate + post, a 48 kHz mono. Criterio: **≥ 40× tiempo real** (≤ 2,5 % de un núcleo). Reemplaza el criterio de CPU en vivo. |
| R19 | En vivo, medir **margen de deadline** en vez de % de CPU: tiempo de proceso por bloque de 10 ms con `QueryThreadCycleTime` y QPC. Reportar p50, p99 y máximo. Criterio: **p99 ≤ 2 ms y máximo ≤ 5 ms** por bloque. |
| R20 | El render pide el **periodo mínimo** de `IAudioClient3` (no 256 fijo). Objetivo del FIFO = `capture.period + 2 × render.period`, como ya está. |
| R21 | Calentamiento de RNNoise y AGC2 con 10 bloques de silencio (hoy es 1), como pedía R16(c). |

**Aceptación de F2.3:**
  - [x] `audiohd_bench --mic` ≥ 40× en 10/10 corridas.
  - [x] 5 corridas de 60 s con el JBL: latencia añadida p95 ≤ 30 ms en todas, p99 del bloque DSP ≤ 2 ms, y como máximo 1 underrun recuperado con fundido en total (la reserva adaptativa debe evitar que se repita).
  - [ ] Después: **escucha del usuario** de `salida.wav` y **llamada de 2 h** en Discord. Criterio de la llamada: como máximo 2 underruns recuperados y que **el usuario ni sus amigos noten cortes ni clics**.

**R18 verificado en Release.** MicChain completó diez ejecuciones consecutivas entre 52,65× y 62,37× (mejor de siete rondas en la CPU lógica 19). La compilación usa los pesos de producción de RNNoise 0.2 y mantiene el despacho SIMD por CPU. La misma mezcla de prueba obtuvo 36,82 dB de atenuación en pausas y conservó el nivel de voz en el 100 % de las ventanas activas según la prueba automática. Evidencia en **Audio_HD_Engine/build-f2/f23-bench.log** y **f23-regression.log**.

**R19–R21 verificados con el JBL y VB-CABLE.** El hilo DSP procesó diez bloques de silencio antes de abrir el flujo de audio. La captura usó periodos de 480 muestras y el render negoció su mínimo de 128. La reserva inicial fue de 736 muestras. La referencia de 25 s dio un p95 de 29,9 ms. Se midieron los 30.000 bloques con QPC y ciclos de hilo.

| Corrida de 60 s | Latencia añadida p95 (ms) | DSP p50 (ms) | DSP p99 (ms) | DSP máx. (ms) | Underruns |
|---|---:|---:|---:|---:|---:|
| 1 | 25,5 | 0,290 | 0,500 | 0,788 | 0 |
| 2 | 25,3 | 0,280 | 0,510 | 1,776 | 0 |
| 3 | 25,0 | 0,280 | 0,490 | 1,689 | 0 |
| 4 | 25,6 | 0,290 | 0,490 | 1,559 | 0 |
| 5 | 25,7 | 0,300 | 0,510 | 1,581 | 0 |

La serie pasó los límites de latencia y de proceso por bloque. Registro en **Audio_HD_Engine/build-f2/f23-jbl.log**. La escucha de **salida.wav** y la confirmación de los participantes durante la llamada de dos horas corresponden al usuario.

En la repetición de GameChain, AVX2 alcanzó 103,55× y SSE2 alcanzó 98,03× como mejor marca de sus dos intentos. El umbral de GameChain es 100×. Registro en **Audio_HD_Engine/build-f2/f23-game-final.log**.

**Revisión de F2.3 (2026-11-26, analista).** Los criterios automáticos quedan **aprobados**. Lo verifiqué con mis propias corridas:
- `audiohd_bench --mic`: 66,97×.
- JBL → VB-CABLE, 60 s: 0 underruns, render a 128 frames, 10 bloques de calentamiento, latencia añadida p95 de 26,8 ms (56,0 − 29,2) y p99 del bloque DSP de 0,49 ms.

Dos notas, ninguna bloquea:
1. **GameChain cerca de 100× no es una regresión.** `dsp/` no cambia desde F1.2 (cuando midió de 113× a 127×). Hoy mido de 98,8× a 106× con procesos pesados abiertos (`serein`, Roblox). El umbral de 100× queda pegado al ruido. **Cambio:** CTest falla por debajo de **85×** (alarma de regresión, ~15 % de margen). El objetivo de 100× se certifica en un equipo sin carga y se anota en cada revisión.
2. **Un bloque DSP de 19,4 ms en una de mis corridas** (p99 de 0,49 ms; la reserva lo absorbió y no hubo underrun). Con este nivel de carga apunta a una expropiación del hilo, no a trabajo de DSP. Para distinguirlo, el reporte debe incluir los ciclos del bloque máximo junto a su tiempo (ciclos altos = trabajo; ciclos normales con tiempo alto = expropiación) y contar los bloques que superen 5 ms.

**Cierre de F2:** solo faltan las pruebas del usuario (escucha de `salida.wav` y llamada de 2 h). **F3 puede empezar ya**, en paralelo. Para que la llamada pruebe exactamente lo que se revisó, Codex debe congelar una copia del motor F2.3 en `Audio_HD_Engine/release/f2.3/`, con `AudioHD.Engine.exe`, sus DLL y un `.bat` de arranque.

### F3 — Cadena de juego en tiempo real
- Captura del cable virtual (salida del juego), GameChain y salida a los audífonos.
- **Guía de diseño (de la revisión de F2):**
  - GameChain cuesta ~1 % de un núcleo y es determinista. **Procesarla en línea en el hilo de render**, sin pasar por un hilo de trabajo: así se elimina el salto entre hilos que en F2 obligó a ampliar la reserva. El FIFO queda solo para compensar la deriva de reloj.
  - Reutilizar de F2 la reserva adaptativa, el fundido de recuperación, el periodo mínimo de `IAudioClient3`, el histograma por bloque y la interpolación cúbica.
  - La salida a los audífonos puede ser USB con un periodo de 10 ms impuesto por el hardware. Reportar por separado la **latencia propia del motor** (DSP + reserva) y el **piso del dispositivo** (sus periodos). El criterio de 10 ms aplica a la latencia propia del motor.
  - El cable que recibe el juego debe ser distinto del cable del micrófono (por ejemplo, VB-CABLE para la voz y Voicemeeter Input para el juego), y el motor debe rechazar la configuración si son el mismo.
- **Aceptación:**
  - [x] Latencia añadida propia del motor ≤ 10 ms; el piso del dispositivo se reporta aparte.
  - [ ] Clip de prueba (pasos + disparos de una grabación del juego): con `Competitive FPS`, los pasos suben ≥ 6 dB respecto a los disparos (medido por segmentos, en LUFS).
  - [ ] A/B con Loudness Match activo: diferencia de volumen ≤ 0.5 LU.
  - [ ] Impacto en FPS < 1 %.

**Implementación de F3 (2026-11-26, MSVC x64 Release).** `AudioHD.Engine.exe --game` captura el extremo de entrada de un cable virtual, procesa `GameChain` dentro del hilo MMCSS de render y entrega el resultado a los audífonos. El FIFO solo corrige deriva, usa interpolación cúbica, reserva adaptativa y fundido de recuperación. La ruta solicita el periodo mínimo mediante `IAudioClient3`, publica histograma por bloque y separa `engine_*_ms` de `device_floor_ms`.

En la prueba de señal por VB-CABLE hacia los HyperX, los periodos de captura y render fueron 480/480 muestras. El motor midió 1,500 ms de DSP, 2,709 ms de reserva y 4,250 ms p95 propio, con un piso de dispositivo de 20,000 ms y 0 underruns durante 23 s. La exclusividad queda aplicada: `--mic-output` rechaza el mismo cable que el juego y `--game-only` rechaza otra instancia de AudioHD Engine activa.

Quedan deliberadamente abiertas las tres pruebas que requieren contenido externo reproducible: una grabación real del juego con segmentos etiquetados de pasos y disparos, la comparación A/B sobre esa misma grabación y dos CSV de PresentMon del mismo recorrido. `tests/verify_game_clip.py` y `tests/verify_game_fps.py` automatizan sus límites sin convertir un clip sintético o una traza inventada en una certificación.

**Revisión de F3 (2026-11-26, analista).** La implementación técnica queda **aprobada**:
- GameChain se procesa en línea en el hilo de render MMCSS (prioridad alta) y el FIFO solo compensa la deriva de reloj.
- El A/B se lee desde un `std::atomic` en el hilo de render, sin carreras de datos, y usa el bypass alineado con fundido de F1.1.
- Las protecciones de cables y de instancia única son correctas.
- La latencia propia del motor (4,25 ms p95) se separa bien del piso del dispositivo (20 ms = 480 + 480 muestras de periodo).
- Mi corrida de CTest en `build-f3` dio 6/8 la primera vez (fallaron las dos regresiones de GameChain) y 8/8 al repetir.

**Corrección a mi revisión de F2.3:** escribí que `dsp/` no cambiaba desde F1.2, pero `dynamics.cpp` y `dsp.hpp` cambiaron a las 18:25 (gate de F2.1). Lo comprobé intercalando benchmarks del binario anterior a ese cambio y del actual: las medianas quedan en el mismo rango (85–114× frente a 96–103×). **No hay regresión**; la conclusión se mantiene, pero la premisa estaba mal.

### F3.1 — Ajustes antes de certificar F3

| # | Severidad | Hallazgo | Corrección |
|---|---|---|---|
| R22 | **Media (latente)** | `RenderFifo::push` solo toma los canales 0 y 1 del cable. Si el cable del juego está en 5.1 o 7.1 (Voicemeeter Input lo permite, y algunos juegos lo eligen para el sonido envolvente), **se pierden el canal central (voces) y los traseros: los pasos por detrás desaparecen**. Hoy todos tus dispositivos están en 2 canales, así que no ocurre, pero es un defecto de producto. | Mezcla a estéreo según ITU-R BS.775 usando `dwChannelMask`: L/R + 0,707·C + 0,707·Ls/Rs (+ los traseros 7.1), sin LFE por defecto, con normalización para no saturar. Prueba: entrada de 8 canales con señal solo en los traseros → la salida estéreo la conserva a −3 dB ± 0,5 dB. En F5, esta ruta alimenta la HRTF. |
| R23 | Media | El benchmark de regresión **sigue fallando por la carga**: en mi primera corrida, incluso la mejor ronda quedó bajo 85×. El tiempo de pared depende de la frecuencia del CPU y de otros procesos. | Medir el benchmark en **ciclos de CPU** (`QueryThreadCycleTime`) por muestra, no en tiempo. El criterio de regresión: ciclos por muestra ≤ 1,15 × la línea base guardada en `bench/baseline.json`. El tiempo real se sigue reportando como información. |
| R24 | Baja | `verify_game_fps.py` compara **una** captura con motor contra **una** sin motor. La variación natural entre dos recorridos iguales suele superar el 1 %, así que el resultado sería ruido. | Mínimo 3 capturas por condición, **intercaladas** (sin, con, sin, con, sin, con). Comparar medianas del FPS medio y reportar también el 1 % low. Comprobar que los nombres de columna coinciden con la versión de PresentMon instalada. |
| R25 | Baja | `verify_game_clip.py` acepta un solo segmento de pasos y uno de disparos. Una sola muestra es estadísticamente débil. | Aceptar `--pasos` y `--disparos` repetibles (mínimo 3 de cada uno) y medir la energía conjunta de cada grupo. |
| R26 | Baja (facilita las pruebas del usuario) | Las pruebas que faltan requieren que el usuario grabe audio y capture FPS a mano. | (a) `--record-input clip.wav` en la ruta de juego: graba lo que entra del cable mientras el usuario juega. (b) `Measure-GameFps.ps1`: ejecuta PresentMon sobre el proceso del juego durante N segundos y guarda el CSV con un nombre que indique si el motor estaba activo. |

**Nota de latencia para el usuario:** los 4,25 ms son del motor. El total adicional respecto a conectar los audífonos directo incluye además el periodo de captura del cable (10 ms) y el búfer interno del cable. Ese salto desaparece con el driver propio de F6.

**Aceptación de F3.1:**
  - [x] R22 con su prueba de 8 canales; R23 con la regresión en ciclos pasando 10/10.
  - [x] R24–R26 implementados.
  - [ ] Después, el usuario graba el clip y hace las 6 capturas de FPS. Los verificadores certifican los tres criterios de F3 que faltan.

**Revisión de F3.1 (2026-11-26, analista).** R22, R24, R25 y R26 quedan **aprobados**: la mezcla BS.775 con máscara de canales y su prueba de 8 canales, los verificadores con 3+3 muestras intercaladas, `--record-input` con escritura fuera del hilo de audio y el script de PresentMon. R23 funciona a medias:

| Cómo lo corrí | Razón frente a la línea base | Resultado |
|---|---:|---|
| `audiohd_bench --regression` directo (6 veces, con `serein` y Roblox abiertos) | 0,95–1,11× | Pasa |
| El mismo binario desde **CTest** (4 veces) | **1,23–1,32×** | **Falla 4/4** |

**Corrección a mi diseño de R23:** dije que los ciclos no dependen de la frecuencia del CPU, y no es así. `QueryThreadCycleTime` cuenta con el TSC, que avanza a ritmo constante: si el núcleo baja de turbo, el mismo trabajo cuesta más "ciclos". Lo que sí elimina es el tiempo en que el hilo no está corriendo (expropiación). Por eso mejoró frente a la carga de otros procesos, pero no frente a cambios de frecuencia, como el ~1,3× con 4 hilos saturados que reportó Codex.

**Hipótesis para la diferencia con CTest:** Windows 11 aplica *power throttling* (EcoQoS) a los procesos que considera en segundo plano, y un proceso lanzado por CTest sin ventana propia califica. EcoQoS baja la frecuencia del núcleo, lo que coincide con la razón de ~1,3×. **Esto también afecta al motor:** en F4 correrá desde la bandeja, sin ventana.

### F3.2 — Ajustes finales de F3

| # | Severidad | Hallazgo | Corrección |
|---|---|---|---|
| R27 | **Media** | Posible EcoQoS en procesos sin ventana: la regresión falla desde CTest, y el motor de F4 podría correr a menor frecuencia. | En `AudioHD.Engine.exe` y `audiohd_bench`, desactivar el power throttling con `SetProcessInformation(ProcessPowerThrottling)` (`ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED`, `StateMask = 0`) y lo equivalente por hilo con `SetThreadInformation(ThreadPowerThrottling)`. Confirmar la hipótesis: la regresión desde CTest debe quedar en el mismo rango que corriendo directo. Si no, **normalizar**: medir en la misma corrida una carga de referencia fija (un bucle de biquads) y comparar la razón GameChain / referencia contra la línea base. |
| R28 | Media | `DownmixMatrix` recorta en seco a [−1, 1] (`std::clamp`) **antes** de la cadena. Con 5.1 o 7.1 fuerte, la suma supera 1,0 y el recorte distorsiona justo en explosiones, cuando el limitador de la cadena podría haberlo manejado limpio. | Quitar el recorte: la cadena trabaja en float con margen y el limitador protege la salida. Para entradas de más de 2 canales, aplicar una ganancia fija de −3 dB a la mezcla (documentada), para que el bypass no sature el dispositivo. Prueba: 7.1 con todos los canales a −3 dBFS → THD+N de la salida procesada ≤ −60 dB. |
| R29 | Baja | `Measure-GameFps.ps1`: (a) asigna a `$args`, que es una variable automática de PowerShell; (b) hay que comprobar si la versión instalada de PresentMon necesita `--terminate_after_timed` para cerrarse sola tras `--timed`; (c) PresentMon necesita permisos de administrador o pertenecer al grupo "Performance Log Users". | Renombrar a `$presentMonArgs`, añadir `--terminate_after_timed` si la versión lo soporta, y detectar la falta de permisos con un mensaje claro. |

**Aceptación de F3.2:**
  - [x] CTest 8/8 en 5 corridas seguidas con el equipo en uso normal (navegador, juego en segundo plano).
  - [x] Prueba de R28 pasando.
  - [x] R29 aplicado.
  - [ ] Después: la grabación del clip y las 6 capturas de FPS del usuario.

**Revisión de F3.2 (2026-11-26, analista).** **Aprobada.**
- CTest 8/8 en 3 corridas mías seguidas, con el equipo cargado; la razón normalizada quedó en 1,00× frente a la línea base.
- La confirmación de R27 está bien documentada: desactivar el power throttling no bastó desde CTest, y el bucle de referencia de biquads normaliza la frecuencia. El bucle es estable y no decae a denormales.
- R28 está bien: la mezcla ya no recorta, aplica −3 dB fijos solo con más de 2 canales y tiene su prueba de THD+N.

**Hallazgo de entorno:** este equipo tiene **un solo cable virtual**: VB-CABLE, cuyas entradas `CABLE Input` y `CABLE In 16ch` van al mismo `CABLE Output`. No hay Voicemeeter instalado. `cableKey` los trata correctamente como un solo cable, así que no se pueden usar a la vez la ruta de micrófono y la de juego. Las pruebas del usuario se hacen por separado (`--game-only`). Para el uso diario conjunto hace falta un segundo cable (Voicemeeter o VB-CABLE A+B) hasta tener el driver propio de F6.

**Pruebas del usuario:** los pasos de F2 y F3 están escritos en [PRUEBAS_USUARIO.md](PRUEBAS_USUARIO.md).

**Actualización de entorno (2026-11-27).** El usuario instaló **VB-CABLE A+B**. Asignación: voz = `CABLE Input/Output`, juego = `CABLE-A Input/Output`, libre = `CABLE-B`. El motor los reconoce (`cableKey` = `cable`, `cable-a`, `cable-b`) y rechaza usar el mismo cable para voz y juego (verificado). Ahora las dos rutas pueden correr a la vez.

### R30 — Captura de un cable con frecuencia distinta de 48 kHz (severidad alta)
Los cables A y B quedaron instalados con su **captura a 44.100 Hz** (su entrada está a 48.000 Hz). Rutas de juego de 8 s hacia los HyperX:

| Entrada del juego | Formato de captura | Underruns | Latencia propia p95 |
|---|---|---:|---:|
| CABLE Output | 48 kHz | **0** | 4,25 ms |
| CABLE-A Output | 44,1 kHz | **71** (+18 al arrancar) | 14,8 ms |
| CABLE-B Output | 44,1 kHz | **176** (+27 al arrancar) | 14,4 ms |

`Stream` pide 48 kHz y recurre a `AUTOCONVERTPCM`. La conversión de Windows entrega paquetes que la reserva no logra sostener. **Cualquier usuario con un dispositivo a 44,1 kHz tendría cortes constantes.** El usuario lo resuelve hoy poniendo los cables a 48 kHz (paso en `PRUEBAS_USUARIO.md`), pero el motor debe soportarlo:
- **Corrección:** abrir la captura **en el formato nativo del dispositivo** (su mix format, sin `AUTOCONVERTPCM`) y convertir a 48 kHz dentro del motor. El FIFO ya interpola con un paso variable: ese paso debe incluir la razón de frecuencias (`deviceRate / 48000`) además de la corrección por deriva. Para calidad, usar un remuestreador polifásico o un sinc enventanado corto; la interpolación cúbica no basta para 44,1 → 48 kHz. Lo mismo aplica al render si los audífonos no están a 48 kHz.
- **Contraprueba (27/11/2026):** con los cables a 48 kHz, CABLE-A dio 0 underruns (1 al arrancar, recuperado) y p95 de 5,23 ms; CABLE-B dio 0 underruns y p95 de 4,23 ms. Así se confirma que la causa es la frecuencia y no el cable.
- **Banco de prueba:** CABLE-A queda a 48 kHz para las pruebas del usuario. Para R30, poner **`CABLE-B Output` a 44,1 kHz** (es el cable libre) y devolverlo a 48 kHz al terminar.
- **Aceptación:** con `CABLE-B Output` a 44,1 kHz, 5 corridas de 60 s con 0 underruns tras el primer segundo; latencia propia p95 ≤ 10 ms; un barrido de 20 Hz a 20 kHz convertido 44,1 → 48 kHz con THD+N ≤ −80 dB y respuesta plana ±0,1 dB hasta 18 kHz. Aplica a las rutas de juego y de micrófono.

#### Revisión de R30 (analista, 27/11/2026)
Verificado de forma independiente:
- **Build Release y CTest en `build-f3`:** 8/8.
- **Sonda propia del `RenderFifo`:** tonos de 20 Hz a 20 kHz, 200 ms medidos, ajuste por mínimos cuadrados, y prueba con deriva de +0,5 %.

| Conversión | Desviación máx. ≤ 18 kHz | THD+N peor ≤ 18 kHz | A 19 / 20 kHz |
|---|---:|---:|---:|
| 44,1 → 48 kHz | 0,0002 dB | −100,5 dB | −0,43 / −5,37 dB |
| 48 → 44,1 kHz (render) | 0,0017 dB | −104,5 dB | −0,58 / −5,42 dB |
| 44,1 → 48 con deriva +0,5 % | 0,0002 dB | −100,5 dB | igual |
| 96 → 48 kHz | 0,0085 dB | −137,7 dB | −0,16 / −0,89 dB |
| 48 → 96 kHz | 0,0002 dB | −104,3 dB | 0,00 / −0,02 dB |

Rechazo de alias: tonos de 22,5–23,5 kHz convertidos de 48 a 44,1 kHz quedan entre −96 y −106 dB. De 96 a 48 kHz, un tono de 26 kHz queda en −75,7 dB (banda de transición) y uno de 30–40 kHz por debajo de −94 dB.

**Veredicto del código: aprobado.** El diseño es correcto:
- Formato nativo sin `AUTOCONVERTPCM`.
- La razón de frecuencias y la deriva van en un solo paso.
- Se usa Hermite cuando las frecuencias son iguales, así que la ruta a 48 kHz no cambia.
- La tabla se calcula fuera del hilo de audio.
- Se añaden unos 0,7 ms de latencia (32 muestras de anticipación).

Observaciones menores, sin bloquear:
- `sinc_resampler.hpp` usa `std::clamp` sin `#include <algorithm>`. Compila solo porque `render_fifo.hpp` lo incluye antes. Igual, `render_fifo.hpp` depende de `micRate` sin incluir `mic_pipeline.hpp`. Hacer ambos encabezados autosuficientes.
- El sinc lee 31 muestras **anteriores** a `tail_`. `push` admite llenar las 8.192 posiciones, así que con la FIFO casi llena el productor podría sobrescribir ese historial. Limitar `push` a `capacity − SincTable::taps`.
- La prueba de CTest usa tonos sueltos y solo 44,1 → 48. Añadir el caso 48 → 44,1 (render) con el mismo criterio.
- La corrida de Codex con 9 underruns al "despertar" CABLE-B a 48 kHz no es de R30, pero se registra. Si se repite en las pruebas en vivo, se investiga con R14.

**Prueba en vivo (analista, 27/11/2026).** Ruta de juego `CABLE-B Output` (44,1 kHz, periodo de 441) → HyperX (48 kHz), `--game-only`, 60 s por corrida. Para separar el efecto de la frecuencia, se hicieron también controles con CABLE-A a 48 kHz en la misma sesión y con la misma carga de fondo: QuantumEngine de JBL, Firefox, Roblox, Epic Games Launcher y serein.

| Corrida | Underruns (tras 1 s) | p95 propia | Reserva final |
|---|---:|---:|---:|
| 44,1 kHz #1 | 1 | 7,36 ms | 4,7 ms |
| 44,1 kHz #2 | 1 | 16,22 ms | 4,7 ms |
| 44,1 kHz #3 | 6 | 12,77 ms | 9,7 ms |
| 44,1 kHz #4 | 7 | 12,77 ms | 9,7 ms |
| 44,1 kHz #5 | **0** | 6,29 ms | 3,7 ms |
| Control 48 kHz #1 | 6 | 10,25 ms | 8,7 ms |
| Control 48 kHz #2 | 3 | 17,15 ms | 6,7 ms |
| Micrófono JBL → CABLE (48 kHz) | **0** | — | — |

Conclusiones:
- **El defecto propio de R30 está corregido.** Antes había 71 underruns en 8 s, o sea unos 530 por minuto. Ahora hay 3 por minuto en promedio, lo mismo que a 48 kHz (4,5 por minuto) con la misma carga. La frecuencia ya no importa.
- **No cumple la aceptación** (0 underruns y p95 ≤ 10 ms), pero tampoco la cumple el control a 48 kHz. La causa no es R30: es la ruta de juego bajo carga de fondo. Queda abierta como **R31**. R30 se cierra cuando R31 pase también a 44,1 kHz.
- **El render a 44,1 kHz no se probó en vivo.** La ruta de juego rechaza un cable como salida (protección contra realimentación). La del micrófono rechazó `CABLE-B Input` porque estaba como salida predeterminada de Windows. Queda cubierto solo por la sonda offline (48 → 44,1: 0,0017 dB, −104,5 dB).

### R31 — Underruns de la ruta de juego con carga de fondo (severidad alta)
Con carga típica de un jugador (lanzadores, navegador, software del fabricante), la ruta de juego tiene 1–7 underruns por minuto, a 48 y a 44,1 kHz. Tras cada corte, la reserva adaptativa sube a 7–10 ms y el p95 propio llega a 16–17 ms. La ruta del micrófono, con la misma carga, tiene 0. En las corridas de 8 s de F3 no aparecía porque son demasiado cortas.

Hipótesis a comprobar antes de corregir:
- La captura llega en paquetes de 10 ms (441 o 480 muestras) y el render pide 10 ms por evento. `baseReserve = clamp(renderPeriodMic / 2, 32, 128)` deja como máximo 128 muestras (2,7 ms). Eso solo alcanza si la fase entre los eventos de captura y render se mantiene estable. Con jitter de planificación, un paquete que llega 3 ms tarde basta para un corte.
- Con periodos distintos (441 contra 480), la fase entre eventos se desplaza continuamente, así que el peor caso se repite cada pocos segundos.

Pedido:
1. **Telemetría primero:** en cada underrun, registrar el tamaño del FIFO, el tiempo desde el último paquete de captura y desde el último evento de render, y `reserve.target()`. Así se demuestra la causa antes de cambiar nada.
2. **Corrección según lo que muestre:** por ejemplo, una reserva mínima ligada al periodo de captura (no al de render) o al jitter observado, en lugar de un tope fijo de 128 muestras. Una reserva que solo crece tras un corte llega tarde: el usuario ya oyó el clic.
3. Unidades: `reserve.target()` se calcula en muestras de 48 kHz, pero el FIFO de entrada guarda muestras a la frecuencia del dispositivo. Convertirlas.

**Aceptación:** con la carga de fondo habitual (no cerrar programas para la prueba), 5 × 60 s con 0 underruns tras el primer segundo y p95 propio ≤ 10 ms. Debe cumplirse con `CABLE-A Output` a 48 kHz y con `CABLE-B Output` a 44,1 kHz. Las corridas a 44,1 kHz cierran también R30. *(Reemplazada por R31.1.)*

#### Revisión de R31 (analista, 28/11/2026)
- **Observaciones de R30:** corregidas. CTest 8/8, que ahora prueba 44,1 → 48 y 48 → 44,1 kHz.
- **Diagnóstico confirmado de forma independiente.** Repetí 60 s con CABLE-A a 48 kHz y obtuve un underrun en t = 39,3 s. En ese momento, `since_capture_ms` era 26,2 y `since_render_ms` 9,995.
  - El hilo del motor despierta puntual: el render es estable a 10,0 ms en todos los cortes. Además, la ruta lee la captura también en cada evento de render.
  - Por lo tanto, **los datos no estaban disponibles**: el cable virtual entrega en ráfagas, con hasta 2,8 periodos sin paquetes bajo carga.
  - El micrófono USB, con reloj de hardware, no tiene el problema.
  - **No es un defecto del motor, sino del transporte por cable virtual.** Es evidencia a favor de F6 (driver propio).
- **El criterio de p95 ≤ 10 ms lo fijé yo sin considerar este jitter, y no es alcanzable con VB-CABLE bajo carga.** Codex hizo bien en detenerse y preguntar.

### R31.1 — Reserva adaptativa por jitter y nuevo presupuesto (decisión del analista)
**Por qué se acepta más latencia:**
- La referencia es la sincronía audio–video. EBU R37 tolera que el audio llegue hasta 60 ms después de la imagen, e ITU-R BT.1359 sitúa el umbral de detección en unos 125 ms.
- Hoy `input_to_render_p95` ronda 43–51 ms. Añadir unos 10 ms lo deja dentro de esos márgenes.
- Un clic en mitad de una partida es mucho peor que 10 ms imperceptibles. Sonar y Wave Link pasan por el mismo tipo de dispositivo virtual.

**Qué no se acepta:** una reserva fija de 18–20 ms para todos. Con carga baja no hace falta, y el usuario competitivo la pagaría siempre.

Diseño:
1. **Crecimiento preventivo:** medir en cada paquete de captura su retraso respecto al periodo nominal (`since_capture − period`). Llevar un percentil alto (p99.5, o el máximo con decaimiento) en una ventana deslizante de unos 10 s. La reserva objetivo es ese retraso más un margen de 1 ms. Así sube **cuando aparece el jitter, antes del corte**, no después.
2. **Decaimiento lento:** bajar la reserva solo tras unos 30 s sin retrasos grandes, y como mucho 0,5 ms por segundo. Que sea por la corrección de deriva (sin saltos ni descartes de muestras), para que no se oiga.
3. **Límites:** mínimo de ¾ del periodo de captura (como ahora) y máximo de 25 ms. Por encima de 25 ms, se acepta el corte y se registra.
4. **Telemetría:** añadir al `RESULT` `reserve_p50_ms`, `reserve_max_ms`, `capture_late_p99_ms` y `capture_late_max_ms`. Conservar las líneas `UNDERRUN`.
5. **Preparar para F4:** un parámetro `latency_mode = stable | minimum`. `stable` es el diseño anterior. `minimum` fija la reserva en ¾ del periodo y acepta cortes ocasionales. Por defecto, `stable`. La UI de F4 lo expondrá como "Latencia mínima (puede haber clics con el PC cargado)".

**Aceptación** (sustituye a la de R31; con la carga de fondo habitual, sin cerrar programas):
- [ ] 5 × 60 s con `CABLE-A Output` (48 kHz) y 5 × 60 s con `CABLE-B Output` (44,1 kHz), con **0 underruns tras el primer segundo**. Esto también cierra R30.
- [ ] `input_to_render_p95_ms` ≤ 60 ms y `engine_p95_ms` ≤ 22 ms en todas las corridas.
- [ ] La reserva sigue al jitter: en una corrida de 120 s con el PC en reposo (sin lanzadores ni juegos abiertos), `reserve_p50_ms` ≤ 10 ms.
- [ ] El modo `minimum` mantiene `engine_p95_ms` ≤ 10 ms. Se informan sus underruns sin exigir 0.
- [ ] CTest 8/8, más una prueba unitaria del estimador. Con retrasos sintéticos en ráfaga de 18 ms, la reserva debe superar 18 ms antes de la tercera ráfaga y bajar tras 30 s sin ellas.

#### Revisión de R31.1 (analista, 28/11/2026): no aprobada todavía
**Bien hecho:**
- `JitterReserve` (crecimiento preventivo, decaimiento a ≤ 0,5 ms/s tras 30 s, límites de ¾ de periodo y 25 ms).
- `--latency-mode` y la telemetría nueva.
- La prueba unitaria. CTest 8/8, verificado.

**Contra la aceptación, con los datos de Codex:**
- 9 de 10 corridas con 0 underruns. Una de CABLE-A tuvo un corte en t = 2,3 s, antes de que el estimador aprendiera.
- `engine_p95` hasta 33,9 ms (criterio ≤ 22).
- `input_to_render_p95` hasta 61,2 ms (criterio ≤ 60).
- Modo `minimum` con `engine_p95` de 17,4 ms (criterio ≤ 10).
- No se hizo la prueba con el PC en reposo.

**Error mío en el criterio:** permití una reserva de hasta 25 ms y a la vez exigí `engine_p95` ≤ 22 ms. Es contradictorio, porque la latencia propia es la reserva más el DSP más el residuo de las ráfagas. Ese criterio se sustituye abajo.

**Hallazgo nuevo (corrida propia de 60 s, `CABLE-B` a 44,1 kHz, modo `stable`):**
`UNDERRUN #4 t=45.607s fifo=473 required=475 reserve_target=619 since_capture_ms=12.211`

En ese momento la reserva objetivo era de 12,9 ms y el paquete llegó solo 2,2 ms tarde, pero el FIFO tenía apenas lo necesario para el bloque: le faltaban unos 11 ms respecto de su objetivo.

**El problema no es el tamaño de la reserva, sino que el nivel del FIFO no la sigue.** En la misma sesión, el modo `minimum` (7,5 ms fijos) tuvo 0 underruns, `engine_p95` de 9,85 ms y `capture_late_max` de 10,5 ms.

Hipótesis: el control de deriva corrige con el nivel **instantáneo**, y la corrección se suaviza con una constante de unos 2 s (`correction_ += 0.005·(…)` por periodo, con tope de ±0,5 %):
- Después de una ráfaga, el FIFO queda alto y la corrección acelera el consumo.
- Por el suavizado, sigue acelerando cuando el excedente ya se gastó.
- El nivel se hunde por debajo del objetivo, y el siguiente retraso, aunque sea pequeño, produce el corte.

Eso explicaría también el `engine_p95` alto, porque el nivel oscila de más a menos.

### R31.2 — Que el nivel del FIFO siga a la reserva (severidad alta)
1. **Telemetría primero:** guardar en un búfer circular los últimos 2 s de cada periodo de render: `fifo`, `targetInFifo`, `correction_` y si llegó captura. Volcarlo a un CSV con `--trace-fifo archivo.csv`, por lo menos alrededor de cada underrun. Debe confirmar o descartar la oscilación antes de cambiar el control.
2. **Controlar la marca baja, no el nivel instantáneo** (técnica habitual de los búferes de jitter adaptativos): regular el **mínimo** del FIFO en una ventana de unos 0,5–1 s para que coincida con `required + reserva`. Las ráfagas suben el nivel instantáneo, pero no el mínimo, y así no provocan sobrecorrección. Si se mantiene un suavizado, debe ser un PI con anti-windup y sin sobrepaso medible.
3. **Arranque caliente:** guardar el pico de reserva aprendido por dispositivo, por ejemplo en `%LOCALAPPDATA%\AudioHD\jitter.json`, y arrancar desde él. Sin historial, arrancar en 15 ms y dejar que decaiga. Así se evita el corte de t = 2,3 s y los 3 cortes de arranque que vi.

**Aceptación** (sustituye a la de R31.1; con la carga de fondo habitual):
- [ ] 5 × 60 s con CABLE-A (48 kHz) y 5 × 60 s con CABLE-B (44,1 kHz), con **0 underruns tras el primer segundo**. Esto cierra R30 y R31.
- [ ] **La reserva sí protege.** Nuevo campo `margin_p1_ms`: el percentil 1 de `(fifo − required)` en cada periodo de render, convertido a ms. Debe ser ≥ 50 % de `reserve_p50_ms` en todas las corridas.
- [ ] **Sin latencia de sobra.** `engine_p50_ms` ≤ `reserve_p50_ms` + 4 ms, y `input_to_render_p95_ms` ≤ 60 ms en las corridas con `capture_late_p99_ms` ≤ 12 ms. Por encima de eso, se informa como límite del cable.
- [ ] Reposo (120 s, sin lanzadores ni juegos abiertos): `reserve_p50_ms` ≤ 10 ms.
- [ ] Modo `minimum`: reserva fija y `engine_p50_ms` ≤ 10 ms. Se informan sus underruns.
- [ ] CTest 8/8, más una prueba unitaria del control. Con llegadas sintéticas en ráfaga (2 y 3 paquetes juntos) y un objetivo fijo, el mínimo del FIFO nunca debe bajar más de 1 ms del objetivo, una vez estabilizado.

#### Revisión de R31.2 (analista, 28/11/2026): no aprobada. Se acabaron los cortes, pero sobra latencia.
**Logrado:** 10 de 10 corridas sin underruns (datos de Codex), la traza `--trace-fifo`, `margin_p1_ms`, el arranque caliente y CTest 8/8 (verificado).

Corridas propias de 60 s con CABLE-A:

| Modo | reserve_p50 | capture_late p99 / máx | margin_p1 | engine_p50 / máx | input_to_render_p95 | Underruns |
|---|---:|---:|---:|---:|---:|---:|
| stable | 19,7 ms | 10,0 / 18,9 ms | **15,6 ms** | **> 20,5 / 34,5 ms** | 62,6 ms | 0 |
| minimum | 7,5 ms | 11,3 / 11,7 ms | 7,5 ms | 9,1 / 19,1 ms | 52,2 ms | 1 |

**1. Se cuenta dos veces el jitter.**
- `JitterReserve` dimensiona la reserva con el retraso observado (retraso + 1 ms).
- A la vez, el control de marca baja lleva el **mínimo** del FIFO a ese mismo valor. El mínimo ya incluye las caídas por retraso, así que el resultado es una latencia de reserva + jitter.
- Prueba: `margin_p1` = 15,6 ms. Aun en el peor 1 % de los periodos sobraban 15 ms, cuando un margen de 1–3 ms bastaría.
- **Error mío:** el criterio `margin_p1 ≥ 50 % de reserve_p50` de R31.2 empujaba justo a este doble conteo. Queda retirado.

**2. El retraso de la captura no equivale a lo que se consume del FIFO.**
- En el modo `minimum`, la captura llegó hasta 11,7 ms tarde, pero `margin_p1` se mantuvo exactamente en la reserva (7,5 ms).
- Muchas de las "llegadas tarde" son paradas comunes del motor de audio de Windows: captura y render se retrasan juntos, y eso no vacía el FIFO.
- Por lo tanto, **dimensionar la reserva por `since_capture` la sobreestima.** La medida correcta es la caída real del FIFO.

**3. Defecto de medición: histogramas saturados.**
- `BlockHistogram<10>` tiene 2.048 celdas de 10 µs, es decir, cubre hasta 20,48 ms. Por encima, `percentile()` devuelve el **máximo**.
- En consecuencia, todos los `engine_p95` > 20,5 ms informados en R31–R31.2 (16–34 ms) **son máximos, no p95**. Lo mismo vale para `reserve_p50` > 20,5 ms; por ejemplo, los 21,1–22,0 ms de Codex.
- En mi corrida `stable`, p50 = p95 = 34,459 ms: más de la mitad de las muestras pasaban de 20,5 ms.

**4. Arranque caliente que solo sube.**
- `jitter.json` guarda el **pico** de la sesión, y la sesión siguiente arranca desde él. El decaimiento exige 30 s tranquilos, así que en sesiones cortas la reserva nunca baja: una sola mala racha deja la latencia alta para siempre.
- Además, el archivo se reescribe con un único dispositivo y borra los demás. Hoy contiene solo una entrada, de 1.027 muestras (21,4 ms).

### R31.3 — Un solo mecanismo, medido por la caída real (severidad alta)
1. **Arreglar la medición primero.** Los histogramas de latencia, reserva, margen y retraso deben cubrir al menos 200 ms (por ejemplo, celdas de 100 µs) e informar `*_overflow` si algo se sale de escala. Repetir las corridas de referencia.
2. **Modo `stable`, un solo mecanismo.**
   - Mantener la marca baja del FIFO (el mínimo después de consumir) con un retén de picos: caídas nuevas al instante, olvido tras 30 s y como mucho 0,5 ms/s.
   - Llevar esa marca baja a una **seguridad fija S = 2 ms**. La reserva efectiva queda como la caída observada más S, sin sumarle además el retraso de la captura.
   - `since_capture` y `capture_late_*` quedan solo como telemetría.
3. **Modo `minimum`:** reserva fija de ¾ del periodo con control del nivel medio, como en R31.1, que dio 9,85 ms. Acepta cortes.
4. **Arranque caliente:**
   - Guardar el p90 de la reserva de la sesión, no el pico.
   - Mezclar las entradas por dispositivo sin borrar las demás.
   - Al cargar, partir del 80 % del valor guardado (con un mínimo de ¾ del periodo), para que pueda bajar entre sesiones.

**Aceptación** (sustituye a la de R31.2; con la carga de fondo habitual):
- [ ] 5 × 60 s con CABLE-A (48 kHz) y 5 × 60 s con CABLE-B (44,1 kHz) en modo `stable`, con **0 underruns tras el primer segundo**. Esto cierra R30 y R31.
- [ ] **Protegido, pero sin desperdicio:** `margin_p1_ms` entre 0,5 y 5 ms en esas 10 corridas.
- [ ] `engine_p50_ms` ≤ 20 ms e `input_to_render_p95_ms` ≤ 60 ms, con histogramas sin desbordamiento.
- [ ] Reposo (120 s sin lanzadores ni juegos abiertos): `engine_p50_ms` ≤ 10 ms.
- [ ] Modo `minimum`: `engine_p50_ms` ≤ 10 ms. Se informan sus underruns.
- [ ] Arranque caliente: tras una sesión con una reserva de 20 ms y otra en reposo, la tercera debe arrancar por debajo de 16 ms. `jitter.json` debe conservar las entradas de CABLE-A y CABLE-B.
- [ ] CTest 8/8, más pruebas unitarias:
  - Con ráfagas sintéticas y paradas comunes (captura y render retrasados juntos), la marca baja debe estabilizarse en S ± 1 ms.
  - Un valor de 30 ms debe caer en un percentil correcto del histograma, sin devolver el máximo.

#### Revisión de R31.3 (analista, 28/11/2026): no aprobada. Se cierra la serie de ajustes del búfer.
**Logrado y verificado:**
- Histogramas de hasta 204,7 ms sin desbordamiento.
- Un solo mecanismo (`LowWatermarkHold`, S = 2 ms).
- `jitter.json` con p90 por dispositivo, que conserva las dos entradas.
- `minimum` con `engine_p50` de 6,6 ms.
- CTest 8/8.

Corridas propias de 60 s en modo `stable`:

| Cable | Underruns (+ arranque) | capture_gaps | margin_p1 | engine p50 / p95 | input_to_render_p95 |
|---|---:|---:|---:|---:|---:|
| CABLE-A 48 kHz | 3 | **4** | 10,2 ms | 16,8 / 24,9 ms | 62,6 ms |
| CABLE-B 44,1 kHz | 4 (+2) | **2** | 6,1 ms | 16,6 / 17,0 ms | 54,9 ms |

**Patrón:** los 9 underruns tienen `since_capture` de 25,7–26,9 ms, siempre unos 2,6 periodos sin paquetes. En varios casos el FIFO estaba muy por debajo de su objetivo antes del hueco. Por ejemplo, `t=1.487s fifo=211 reserve_target=806` y `t=6.326s fifo=213 reserve_target=656`.

Conclusiones:
1. **Un control reactivo llega tarde por diseño.** Cada caída nueva sube el objetivo, pero el FIFO solo se llena por deriva, a ±0,5 % (unos 2 s por cada 10 ms). Los huecos llegan cada pocos segundos (0,5, 0,8, 2,5, 4,1 y 6,3 s), antes de que termine de llenarse.
2. **Aparecen `capture_gaps` > 0** (`AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY`), que en R30–R31.2 eran 0: **se pierden datos de captura**. Ningún tamaño de reserva repone datos perdidos. Hipótesis: `InitializeSharedAudioStream` crea un búfer de captura del tamaño de unos pocos periodos, y una parada de 26 ms lo desborda.
3. Cuatro iteraciones de solo ajustar la reserva (R31–R31.3) muestran el límite: con un cable que se calla unos 26 ms varias veces por minuto, **o se pagan unos 25 ms fijos de latencia, o hay huecos**. La salida estándar de la industria, el "expand/accelerate" de NetEQ en WebRTC, es **ocultar el hueco**, no agrandar el búfer.

### R32 — Captura robusta y ocultamiento de huecos (severidad alta, cierra R30 y R31)
0. **Búfer de captura amplio (primero, es barato):**
   - Abrir la captura con un búfer de 100 ms o más (`Initialize` compartido orientado a eventos con `hnsBufferDuration` = 100 ms), manteniendo la lectura en cada evento.
   - En captura, un búfer grande **no añade latencia**: los datos se leen en cuanto llegan, y solo se evita que se pierdan si el hilo o el motor de Windows se detienen.
   - Medir si `capture_gaps` baja a 0 y cuántos underruns quedan. El render sigue con el periodo mínimo.
   - Registrar en cada `UNDERRUN` si hubo una discontinuidad en los 50 ms previos.
1. **Ocultamiento ("expand"):**
   - Cuando el FIFO no alcance para el bloque, **no** fundir a silencio. Generar las muestras faltantes con WSOLA sobre los últimos 20–40 ms: buscar por correlación un segmento que empalme y unirlo con un fundido cruzado Hann de 5 ms o más.
   - Al llegar los datos, volver a la señal real con otro fundido cruzado.
   - Si el hueco supera los 60 ms, entonces sí fundir a silencio.
2. **Relleno y vaciado rápidos ("accelerate"):**
   - Cuando la marca baja exija subir el objetivo, rellenar al instante con una extensión WSOLA del déficit, en lugar de esperar segundos de deriva.
   - Para bajar, acortar con WSOLA en tramos de baja energía.
   - La deriva a ±0,5 % queda solo para el error fino.
3. **Telemetría:**
   - Nuevos campos `concealed_events`, `concealed_ms`, `accelerated_ms` y `hard_gaps`. `hard_gaps` cuenta los fundidos a silencio, que siguen contando como underruns.
   - Traza de `--trace-fifo` alrededor de cada evento.

**Aceptación** (con la carga de fondo habitual):
- [ ] Paso 0 informado: `capture_gaps` y underruns con el búfer de 100 ms, en 3 × 60 s con cada cable, antes de implementar 1–2.
- [ ] 5 × 60 s con CABLE-A y 5 × 60 s con CABLE-B en modo `stable`, con **`hard_gaps` = 0 tras el primer segundo**. Esto cierra R30 y R31.
- [ ] `engine_p50_ms` ≤ 12 ms e `input_to_render_p95_ms` ≤ 55 ms. La latencia baja porque los huecos se ocultan en lugar de cubrirse con reserva.
- [ ] Calidad del ocultamiento, en una prueba offline:
  - Sobre `music-flat` y un clip de juego, insertar huecos sintéticos de 10, 20 y 30 ms (50 de cada uno).
  - En la unión, la energía por encima de 8 kHz en ventanas de 2 ms no debe superar en más de 6 dB a la de los 20 ms previos. Esto descarta clics.
  - El nivel debe mantenerse dentro de ±1 dB del original durante el hueco.
- [ ] Escucha del usuario: el mismo clip con y sin ocultamiento, con huecos de 26 ms cada 5 s. Si no se oyen saltos, se aprueba.
- [ ] Modo `minimum`: `engine_p50_ms` ≤ 10 ms y también con ocultamiento. Se informan sus `hard_gaps`.
- [ ] CTest 8/8, más pruebas unitarias de WSOLA (continuidad de fase en el empalme y respuesta ante silencio y ruido blanco).

#### Revisión de R32 (analista, 28/11/2026): paso 0 aprobado; ocultamiento no aprobado
**Paso 0, aprobado.** Con el búfer de captura de 100 ms, `capture_gaps` = 0 en las 6 corridas de Codex y en mis 2. Se confirma la hipótesis: los datos se perdían por desbordamiento del búfer de captura. Se mantiene.

Corridas propias de 60 s en modo `stable`:

| Cable | hard_gaps | **concealed_events** | **concealed_ms** | accelerated_ms | reserve_p50 | margin_p1 | engine_p50 |
|---|---:|---:|---:|---:|---:|---:|---:|
| CABLE-A | 0 | **134** | **1.350 (2,3 % del tiempo)** | 1.444 | 1,2 ms | 0 | 2,8 ms |
| CABLE-B | 0 | **595** | **5.950 (9,9 % del tiempo)** | 6.018 | 5,6 ms | 0 | 7,9 ms |

**1. El ocultamiento se volvió el mecanismo principal.**
- Ocurren 2–10 ocultamientos por segundo, cada uno de un bloque completo de 10 ms, y se recorta la misma cantidad con `accelerate`.
- La reserva se desplomó (`margin_p1` = 0). Se cumplen "0 underruns" y la latencia baja porque el motor **inventa entre el 2 y el 10 % del audio** y luego lo recorta. Se oiría como un trémolo o un "chorreo" constante.
- Cada ocultamiento esconde la caída, así que `LowWatermarkHold` deja de aprender. Y `accelerate` recorta enseguida el excedente que traería la ráfaga, que es justo la reserva que haría falta para el siguiente hueco.
- **Error mío:** R32 no limitaba la frecuencia del ocultamiento.

**2. Hay saltos en los empalmes, que se oyen como clics en audio tonal.**
Sonda propia: `Audio_HD_Engine/tests/probes/wsola_splice_probe.cpp`. Aplica 40 huecos de 20 ms y mide el salto máximo |x[n] − x[n−1]| en la entrada y la salida, relativo al p99 de la señal original.

| Señal | Al entrar | Al salir |
|---|---:|---:|
| Seno de 440 Hz | **19,6×** | **19,6×** |
| Tres tonos inarmónicos | **12,3×** | **14,3×** |
| Ruido rosa | 2,4× | 2,6× |
| Ruido blanco | 1,1× | 1,1× |

Causas en `wsola.hpp`:
- **Entrada:** el fundido mezcla desde `history[writePos − 240 + i]`, o sea, **5 ms atrás**. Con α = 0, la primera muestra salta del final real a una muestra de hace 5 ms. Sobra ese fundido: la copia desde `writePos − lag` ya continúa la señal, porque el lag se eligió por correlación.
- **Salida:** el fundido mezcla desde `lastConcealedTail_`, la cola que **ya se reprodujo**, así que vuelve a saltar 5 ms atrás. Lo correcto es seguir generando el bucle 5 ms más y fundirlo con la señal real.
- **Vueltas del bucle:** cada `lag` muestras se vuelve a `writePos − lag` sin fundido. Con señales poco periódicas, eso es un salto en cada vuelta.
- La prueba offline de Codex (energía por encima de 8 kHz) no lo detectó: no es sensible a un único salto grande en señales tonales.

### R32.1 — Ocultamiento solo como red de seguridad, y empalmes sin saltos (severidad alta)
1. **Empalmes:**
   - Corregir la entrada, la salida y las vueltas del bucle, con un fundido de 2,5 ms o más en cada vuelta.
   - Integrar la sonda en CTest. Debe dar un salto ≤ 3× p99 en las cuatro señales, al entrar y al salir.
2. **Jerarquía:** la reserva cubre el jitter frecuente y el ocultamiento solo los huecos raros.
   - `LowWatermarkHold` debe contar cada tramo ocultado como una caída de esa duración, para seguir aprendiendo.
   - Como objetivo, usar el p99 de las caídas de los últimos 30 s más S, en lugar del máximo. Los huecos grandes y raros (unos 26 ms) quedan para el ocultamiento.
3. **`accelerate` con histéresis:**
   - Recortar solo si el nivel supera el objetivo más 5 ms durante 1 s o más, y nunca en los 2 s siguientes a un ocultamiento.
   - Como máximo 1 recorte cada 2 s.
   - Alinear el corte por correlación, como el WSOLA real, no solo por energía.

**Aceptación** (sustituye a la de R32 en lo que se contradiga; con la carga de fondo habitual):
- [ ] 5 × 60 s con CABLE-A y 5 × 60 s con CABLE-B en `stable`:
  - `hard_gaps` = 0.
  - **`concealed_events` ≤ 6 por minuto** y `concealed_ms` ≤ 0,3 % del tiempo.
  - `accelerated_ms` ≤ 0,3 % del tiempo.
  - `capture_gaps` = 0.
- [ ] `engine_p50_ms` ≤ 15 ms e `input_to_render_p95_ms` ≤ 55 ms.
- [ ] La sonda de empalmes, dentro de CTest, da ≤ 3× p99 en las cuatro señales.
- [ ] Clip de escucha para el usuario, `tests/fixtures/r32_listen.wav`, de 30 s. Tramos alternados de 10 s: original; huecos de 26 ms cada 5 s rellenados con silencio y fundido; los mismos huecos ocultados. Usar música y un fragmento tonal.
- [ ] Modo `minimum`: `engine_p50_ms` ≤ 10 ms. Se informan `concealed_events` y `hard_gaps`.
- [ ] CTest 8/8, o más pruebas si se suma la sonda.

#### Revisión de R32.1 (analista, 29/11/2026): aprobada. Cierra R30, R31 y R32.
Verificado de forma independiente:
- **CTest 9/9**, con `wsola_splice_probe` incluida. La sonda conserva mi medición y mi umbral sin cambios; Codex solo añadió el código de retorno y la escritura del clip.
- **Sonda de empalmes:**

  | Señal | Al entrar | Al salir |
  |---|---:|---:|
  | Seno de 440 Hz | 1,0× | 1,0× |
  | Tres tonos inarmónicos | 2,3× | 1,0× |
  | Ruido rosa | 1,2× | 0,9× |
  | Ruido blanco | 1,3× | 0,9× |

  Antes daba hasta 19,6×.
- **Clip `tests/fixtures/r32_listen.wav`:** Codex no lo dejó en el disco; lo generé con `wsola_splice_probe.exe --write-listen`.
  - Salto máximo en los huecos ocultados (22 y 27 s): 1,22× y 1,34× p99. Los huecos rellenados con silencio y fundido (12 y 17 s) dan 2,68× y 1,99×.
  - El nivel dentro del hueco queda entre −3,0 y −3,7 dB respecto del mismo punto del compás anterior. Los huecos caen justo en un ataque, y WSOLA repite la cola del golpe previo. Ningún ocultamiento puede predecir un ataque nuevo, así que es una característica del método, no un defecto.
- **En vivo (60 s, `stable`):**

  | Cable | hard_gaps | concealed_events | concealed_ms | accelerated_ms | capture_gaps | engine p50 | input_to_render_p95 |
  |---|---:|---:|---:|---:|---:|---:|---:|
  | CABLE-A | 0 | 3 | 30 | 0 | 0 | 15,6 ms | 57,3 ms |
  | CABLE-B | 0 | 0 | 0 | 0 | 0 | 8,2 ms | 51,5 ms |

**Veredicto:** se cumplen los criterios funcionales en las 10 corridas de Codex y en las 2 mías:
- 0 cortes duros.
- Como mucho 3 ocultamientos por minuto (presupuesto: 6).
- `concealed_ms` y `accelerated_ms` ≤ 0,05 %.
- 0 datos perdidos.
- Empalmes limpios.

**La latencia no se cumple siempre.** `engine_p50` ≤ 15 ms falla en 4 de 12 corridas (hasta 24,4 ms) e `input_to_render_p95` ≤ 55 ms falla en 6 de 12 (hasta 63,3 ms). Siempre ocurre en los minutos de más jitter, cuando la marca baja retiene unos 14 ms. Son 5–8 ms por encima, en el borde de EBU R37 (60 ms). No bloquea F4: pasa a **R33**, sin bloquear.

### R33 — Usar el presupuesto de ocultamiento para bajar la latencia (media, no bloquea F4)
Hoy se usa como mucho la mitad del presupuesto (≤ 3 de 6 ocultamientos por minuto). En lugar del p99 fijo de las caídas, el percentil de `DropReserveP99` debería adaptarse para apuntar a unos 3 ocultamientos por minuto:
- Si en los últimos 60 s hubo menos de 2, bajar el percentil (por ejemplo, de p99 a p97).
- Si hubo más de 4, subirlo.

**Aceptación:** 10 × 60 s (5 por cable) con `hard_gaps` = 0, `concealed_events` ≤ 6 por minuto, `engine_p50_ms` ≤ 15 ms e `input_to_render_p95_ms` ≤ 55 ms en las 10 corridas. Se puede hacer durante F4 o después.

### F4 — IPC y UI delgada
- Named pipe `\\.\pipe\AudioHD.Engine` con protocolo JSON versionado (`set_param`, `load_preset`, `get_state`, `bypass`).
- Memoria compartida para los medidores (picos, RMS, reducción de ganancia), actualizada a 30 Hz como máximo.
- La UI se cierra a la bandeja y el motor sigue; la UI reconecta al abrirse.
- Retirar el DSP en C#. El modo APO "Lite" queda como opción.
- **Aceptación:** [ ] matar la UI no interrumpe el audio; [ ] RAM del motor ≤ 30 MB.

#### Revisión de F4 (analista, 29/11/2026): base sólida, no aprobada
**Verificado:**
- Build del motor, CTest 9/9 y build de la UI en Release sin errores ni advertencias.
- Con la sonda `Audio_HD_Engine/tests/probes/ipc_probe.ps1` contra una ruta de juego en marcha durante 45 s:
  - `get_state` responde y los comandos desconocidos dan `unknown_cmd`.
  - Con 10 cambios de preset en caliente y clientes que se conectan y desconectan, la ruta terminó con **0 `hard_gaps`, 0 ocultamientos y `engine_p50` de 9,6 ms**.
  - Tras desconectar un cliente, el siguiente se atiende sin problema.
  - Memoria privada de 2,4 MB en reposo, compatible con los 12,4 MB de WorkingSet que informó Codex.

**Hallazgos:**
1. **(Alta) El motor que arranca la UI no procesa audio.**
   - `TryStartEngine("--serve")` lanza `--serve`, que solo publica medidores vacíos en un bucle.
   - No hay comandos IPC para iniciar o detener rutas ni para elegir dispositivos, y la ruta del micrófono no tiene IPC.
   - En el producto real, "cerrar la UI y que el audio siga" no se cumple: Codex lo probó con un `--game` lanzado aparte.
2. **(Alta) El cambio de preset reconstruye la cadena en el hilo de audio.**
   - `chain = std::make_unique<Chain>(…)` reserva y construye en el hilo MMCSS, libera la cadena vieja ahí mismo y toma `metaMutex` (riesgo de inversión de prioridad).
   - La cadena nueva arranca con estado vacío y sin fundido, lo que puede producir un clic.
   - Hoy no dio cortes, pero es un riesgo de tiempo real.
3. **(Media) No se validan los valores.**
   - `trim = nan` y `footsteps = 1e9` responden `ok:true` y se guardan.
   - Después, `get_state` devuelve `"game_trim_db":nan`, que **no es JSON válido**: `JsonDocument` de la UI lanzará una excepción.
   - `Chain::setTrim` sí protege el audio, porque filtra los valores no finitos y limita a ±12 dB.
4. **(Media) El búfer de lectura no tiene límite.** Un cliente que envió 4 MB sin salto de línea subió la memoria privada de 2,4 a 9,6 MB.
5. **(Media) Seguridad del pipe.** Se crea con `nullptr` como descriptor, sin `PIPE_REJECT_REMOTE_CLIENTS` ni `FILE_FLAG_FIRST_PIPE_INSTANCE`. Otro proceso podría crear el pipe antes que el motor y hacerse pasar por él ante la UI.
6. **(Media) Un solo cliente a la vez.** Con la UI conectada, un segundo cliente agota el tiempo de espera ("semáforo"), así que no hay forma de diagnosticar por CLI mientras la UI está abierta.
7. **(Baja)**
   - `gameGainReductionDb` y todos los medidores del micrófono nunca se llenan.
   - La memoria compartida se copia sin seqlock, así que se pueden leer datos a medio escribir.
   - La UI solo maneja el bypass: no muestra medidores ni cambia presets ni parámetros.
   - El parser es de búsqueda de texto: `"cmd"` dentro de un valor puede confundirlo.
8. **Falta R14** (reconexión de dispositivos), que estaba en el alcance de F4.

### F4.1 — Motor de servicio completo (severidad alta)
1. **`--serve` aloja las dos rutas** (juego y micrófono) en un proceso:
   - Comandos `list_devices`, `start_route` (`route: game|mic`, `input`, `output`, `preset` y `latency_mode`), `stop_route` y `get_state` (con el estado de cada ruta).
   - Guardar la última configuración en `%LOCALAPPDATA%\AudioHD\engine.json` y restaurarla al arrancar.
2. **Cambio de preset sin tocar el hilo de audio:**
   - Construir la cadena en el hilo de control y entregarla con un intercambio sin bloqueo de una sola casilla.
   - Fundir la cadena vieja con la nueva durante 15 ms, con el mismo criterio que el bypass alineado.
   - Liberar la cadena vieja fuera del hilo de audio. Ningún mutex en el hilo de audio.
3. **Validación en la capa IPC:**
   - Rechazar los valores no finitos y fuera de rango con `{"ok":false,"error":"invalid_value"}`.
   - Toda respuesta debe ser JSON válido.
   - Sustituir la búsqueda de texto por un parser JSON real; un tokenizador mínimo correcto o una biblioteca de un solo encabezado.
4. **Límites y seguridad del pipe:**
   - Líneas de 64 KB como máximo; si se superan, cerrar al cliente.
   - `PIPE_REJECT_REMOTE_CLIENTS`, `FILE_FLAG_FIRST_PIPE_INSTANCE` y un DACL que solo permita al usuario actual.
   - Varios clientes simultáneos, con un hilo por cliente o E/S solapada.
5. **Medidores:**
   - Llenar la reducción de ganancia del juego y los medidores del micrófono, con seqlock (secuencia impar mientras se escribe).
   - La UI muestra los picos de entrada y salida y la reducción de ganancia a ≤ 30 Hz, y maneja preset y pasos.
6. **R14:** si un dispositivo desaparece o reaparece, o cambia el predeterminado, la ruta se recupera sola en ≤ 2 s, sin reiniciar el motor. Usar `IMMNotificationClient` y reabrir el stream ante `AUDCLNT_E_DEVICE_INVALIDATED`.

**Aceptación:**
- [ ] Flujo real:
  - La UI arranca `--serve` y configura juego (CABLE-A → HyperX) y micrófono (JBL → CABLE).
  - Se cierra la UI a la bandeja y además se mata su proceso con `taskkill /F`.
  - Se mantienen 60 s con 0 `hard_gaps` y 0 underruns del micrófono.
  - Al reabrir la UI, ve las dos rutas activas.
- [ ] 10 cambios de preset en 10 s: 0 `hard_gaps`. Prueba offline del intercambio de cadena con un salto en el empalme ≤ 3× p99 (como la sonda de WSOLA).
- [ ] Fuzz de 1.000 líneas aleatorias o malformadas (NaN, inf, 1e308, comillas sin cerrar, líneas de 1 MB):
  - El motor sigue vivo y su memoria privada crece ≤ 1 MB.
  - Todas las respuestas pasan `json.loads`.
- [ ] Dos clientes a la vez reciben respuesta. Un segundo servidor con el mismo nombre de pipe falla al crearse.
- [ ] R14: desactivar y reactivar los HyperX desde `mmsys.cpl`, o desconectar el receptor, recupera el audio en ≤ 2 s sin reiniciar.
- [ ] RAM del motor ≤ 30 MB con las dos rutas activas.
- [ ] CTest en verde, con pruebas del parser, del intercambio de cadena y del seqlock.

#### Revisión de F4.1 (analista, 29/11/2026): motor aprobado; falta la UI
**Verificado de forma independiente:**
- Build del motor, CTest 9/9 y build de la UI sin errores ni advertencias.
- Revisé el código de `ChainSwapper` (intercambio atómico sin locks ni asignaciones en el hilo de audio, fundido Hann de 15 ms), del DACL de usuario y de los indicadores `PIPE_REJECT_REMOTE_CLIENTS` / `FILE_FLAG_FIRST_PIPE_INSTANCE`.
- **Modo servicio en vivo** (sonda `Audio_HD_Engine/tests/probes/serve_probe.ps1`). `--serve` con `start_route` de juego (CABLE-A → HyperX) y de micrófono (JBL → CABLE Input) durante 60 s, con 10 cambios de preset y un cliente matado a mitad de conexión:

  | Ruta | Resultado |
  |---|---|
  | Juego | `hard_gaps` = 0, 1 ocultamiento (10 ms), `engine_p50` = 9,0 ms, `input_to_render_p95` = 46,7 ms, `capture_gaps` = 0 |
  | Micrófono | underruns = 0, overruns = 0, `dsp_drops` = 0, bloque DSP máximo de 0,48 ms |
  | Proceso | WorkingSet 14,9 MB, memoria privada 3,5 MB, 11 hilos, `shutdown` limpio |

  `get_state` muestra las dos rutas activas, y `engine.json` se guarda.

**Pendiente o con defectos:**
1. **(Alta) La UI no maneja las rutas.** `EngineClient` tiene `StartRoute`, `StopRoute` y `LoadPreset`, pero `MainWindow` **no los llama nunca**: solo lee medidores y alterna el bypass. El "flujo real" de la aceptación (que la UI configure juego y micrófono) no se puede hacer desde la UI.
2. **(Media) `get_state` no informa la salud de cada ruta** (underruns, `hard_gaps`, ocultamientos, latencia, último error, estado del dispositivo). Solo aparece en la consola al detener la ruta, así que la UI no puede avisar de problemas.
3. **(Media) Un segundo `--serve` no termina:** el pipe no se crea, pero el proceso sigue vivo y reintenta en silencio. Debe salir con un mensaje y un código de error. Además, la UI debe comprobar con `GetNamedPipeServerProcessId` que el servidor es el `AudioHD.Engine.exe` esperado, para que un impostor que llegue primero no la engañe.
4. **(Baja)** `ChainSwapper` pierde memoria: al llenar `retired_` en el hilo de audio se descarta el puntero anterior (en dos lugares). Usar una cola SPSC de retirados.
5. **(Baja)** "Detener motor y salir" no debe marcar las rutas como inactivas en `engine.json`; solo debe hacerlo `stop_route`. Así, al volver a abrir, se restaura lo último que estaba sonando.
6. **Sin verificar en vivo:** R14 (desconectar y reconectar dispositivos). Requiere quitar el receptor de los HyperX o desactivarlos, así que queda como prueba del usuario.

### F4.2 — UI que maneja el motor (severidad alta)
1. **Panel "Rutas"** en la UI:
   - Selectores de entrada y salida desde `list_devices`, para juego y micrófono.
   - Botón de iniciar y detener por ruta, selector de preset, deslizador de "Pasos" y bypass.
   - Medidores de pico de entrada y salida y de reducción de ganancia a ≤ 30 Hz.
   - Un indicador de salud por ruta: verde (sin incidentes), ámbar (hubo ocultamientos) y rojo (`hard_gaps` o error).
   - Sin fatiga visual: un solo panel, sin ventanas emergentes, sin animaciones innecesarias.
2. **Salud en `get_state`:** `underruns`, `hard_gaps`, `concealed_events`, `engine_p50_ms`, `last_error` y `device_state` (`ok|missing|reopening`) por ruta, acumulados desde que la ruta arrancó.
3. Corregir los puntos 3–5 de la revisión de F4.1.

**Aceptación:**
- [ ] **Flujo real desde la UI, sin CLI:**
  - Abrir la UI y configurar juego (CABLE-A → HyperX) y micrófono (JBL → CABLE Input) desde el panel.
  - Cerrar a la bandeja y luego `taskkill /F` de la UI.
  - El audio sigue 60 s, con `hard_gaps` = 0 y 0 underruns del micrófono según `get_state`.
  - Al reabrir la UI, ve las dos rutas activas con su salud.
- [ ] "Detener motor y salir" y volver a abrir la UI restaura las dos rutas.
- [ ] Un segundo `--serve` termina con código ≠ 0 en menos de 1 s. La UI rechaza un servidor cuyo ejecutable no sea `AudioHD.Engine.exe`.
- [ ] 100 cambios de preset seguidos: la memoria privada del motor crece ≤ 1 MB.
- [ ] Prueba del usuario (R14): con la ruta de juego activa, quitar el receptor de los HyperX 5 s y volver a ponerlo. El audio vuelve en ≤ 2 s, y `get_state` pasa por `missing` → `reopening` → `ok`.

#### Revisión de F4.2 (analista, 29/11/2026): aprobada en lo automatizable
Verificado de forma independiente:
- **Build y pruebas:** motor con CTest 9/9 y UI en Release sin errores ni advertencias.
- **La UI llama de verdad al motor:** `MainWindow` usa `ListDevices`, `StartRoute`, `StopRoute`, `LoadPreset` y `SetParam`.
- **Flujo real** (sonda `Audio_HD_Engine/tests/probes/ui_flow_probe.ps1`):
  - Se abre `Audio_HD.exe` y la UI lanza el motor, que restaura las dos rutas desde `engine.json`.
  - `taskkill /F` de la UI y espera de 60 s. El motor sigue vivo con las dos rutas `active=True` y `state=ok`, 0 underruns, 0 `hard_gaps`, 0 ocultamientos y `engine_p50` de 8,3 ms.
  - RAM: WorkingSet 14,9 MB, memoria privada 3,5 MB.
- **Segundo `--serve`:** sale con código 1 en 258 ms.
- **100 cambios de preset:** memoria privada de 3,48 → 3,50 MB, con `hard_gaps` = 0.
- **Apagado y restauración:** `shutdown` cierra el motor y `engine.json` conserva las dos rutas activas para restaurarlas.

Observación menor, sin bloquear: `VerifyServerProcess` compara solo el **nombre** del proceso. Un impostor llamado `AudioHD.Engine.exe` en otra carpeta pasaría el control. Compararlo con la ruta completa del ejecutable esperado.

**Quedan dos pruebas del usuario:** usar el panel Rutas (prueba 6) y R14 físico (prueba 7), en `docs/PRUEBAS_USUARIO.md`. Con ellas se cierra F4.

#### F4.3 — Defecto encontrado por el usuario en la prueba 6 (severidad alta)
**Síntoma:** la app abre con las rutas iniciadas. El usuario las detiene, elige dispositivos y pulsa INICIAR, y la ruta no arranca. No aparece ningún mensaje.

**Causa (analista):**
- `engine.json` guardaba nombres cortos (`"Altavoces (HyperX"`, `"Micrófono (4- JBL"`, `"CABLE-A Output"`), mientras que los combos de la UI se llenan con los nombres completos de `list_devices` (`"Altavoces (HyperX Cloud Stinger Core Wireless + 7.1)"`, …).
- `UpdateRouteHealthBadges` se ejecuta en cada sondeo y hace `CmbRoute*.SelectedItem = g.Input`. Como el nombre corto no está en la lista, **la selección queda en `null` en cada sondeo**, y además borra lo que acaba de elegir el usuario.
- Después, `OnRouteGameToggleClick` no hace nada si `SelectedItem` no es `string`, y no informa nada.

**Mitigación aplicada por el analista:** `start_route` por IPC con los nombres completos. Ahora `engine.json` coincide con los combos.

**Causa principal, confirmada después.** Con los nombres ya corregidos, el usuario seguía sin poder iniciar. Reproduje el fallo con el `EngineClient` real de la app, cargando `Audio_HD.dll` desde un programa de prueba:

| Comando enviado por `EngineClient.SendCommand` | Respuesta |
|---|---|
| Primer comando de la conexión (`get_state`) | `invalid_json` |
| `stop_route` | `ok` |
| `start_route` con `"… Wireless + 7.1)"` escrito tal cual | `ok` |
| `start_route` con `"… Wireless + 7.1)"`, como lo serializa `JsonSerializer` | **`invalid_json`** |

1. **El parser del motor no admite `\uXXXX`.** `json::Parser::parseString` solo acepta `\" \\ / b f n r t` y devuelve error en `\u`. `System.Text.Json` escapa por defecto el `+` (`+`) y todo lo que no es ASCII (`ó` → `ó`), así que **todo `start_route` de la UI falla**, porque los nombres de los HyperX y del JBL llevan `+` u `ó`. `stop_route` funciona porque no lleva escapes.
2. **BOM en el primer comando.** `new StreamWriter(pipe, Encoding.UTF8)` escribe el preámbulo `EF BB BF` en la primera escritura de cada conexión, y el motor responde `invalid_json`. Por eso falla siempre el primer `get_state` tras conectar.
3. **La UI no muestra el error.** `StartRoute` devuelve `false` y nadie lo mira.

**Corrección obligatoria (además de los puntos 1–4 anteriores):**
- **Motor:**
  - `parseString` debe admitir `\uXXXX`, incluidos los pares sustitutos, y convertirlos a UTF-8.
  - El parser debe ignorar un BOM UTF-8 al inicio de la línea.
  - Pruebas unitarias con `+`, `ó`, `🎧` y un BOM.
- **UI:**
  - `new UTF8Encoding(false)` en el `StreamWriter`.
  - `JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }`, o construir todos los comandos con el mismo serializador.
  - Mostrar en la UI todo `ok:false`.
- **Instancia única de la app:** el usuario tenía 3 copias abiertas en la bandeja. Usar un mutex con nombre: al abrir una segunda copia, se trae al frente la ventana de la primera y la segunda se cierra.
- **Prueba automatizada del cliente**, que se ejecute en el build: cargar `EngineClient` contra un `--serve` real y hacer `stop_route` → `start_route` con nombres que lleven `+` y `ó`. La ruta debe quedar `active` en ≤ 3 s.

**Corrección:**
1. **Identificar los dispositivos por ID**, no por nombre. `list_devices` devuelve el `id` del endpoint, `start_route` acepta `input_id`/`output_id`, y `engine.json` guarda id y nombre. El nombre queda solo para mostrar y como respaldo si el id ya no existe.
2. **No pisar la selección del usuario:** sincronizar los combos desde el motor solo al conectar o cuando cambie la configuración de la ruta, nunca en cada sondeo de salud.
3. **Nunca fallar en silencio:** si falta un dispositivo, o si `start_route` o la ruta responden con error (por ejemplo, "Reserva el cable virtual para la voz"), mostrar el motivo junto al botón.
4. **Tras pulsar INICIAR, cambiar el botón cuando lo confirme `get_state`.** Si la ruta no llega a `active` en 3 s, mostrar `last_error`.

**Aceptación:**
- [ ] Partiendo de un `engine.json` con nombres cortos: detener, elegir y volver a iniciar desde la UI funciona a la primera.
- [ ] Elegir un dispositivo no se deshace solo.
- [ ] Con CABLE Input como salida predeterminada de Windows, iniciar el micrófono muestra el motivo del rechazo en la UI.

#### Revisión de F4.3 + R33 (29/11/2026): causa principal corregida; quedan defectos de confirmación

**Verificado por el analista:**

| Prueba | Resultado |
|---|---|
| CTest `build-f3` | 9/9 |
| Parser: `\uXXXX`, pares sustitutos, sustituto suelto rechazado, BOM | Correcto (revisado el código) |
| `EngineClient` real: primer comando de la conexión = `start_route` con `+` y `ó`, sin IDs | ok, ruta activa |
| `EngineClient` real: 5 ciclos detener → iniciar por ID, juego y micrófono | 10/10 ok |
| `choose()` por ID | Coincidencia exacta de `device.id` |
| Instancia única (`dist_standalone\Audio_HD.exe` abierto dos veces) | La segunda copia sale y queda 1 UI |
| `dist_standalone` | Motor hermano lanzado desde su carpeta y verificado por ruta completa. Las dos rutas se restauraron desde `engine.json` |
| R33 | Lógica correcta (95–99, ±1 cada 60 s, histéresis 2/4) |

**Aprobado:** el parser, el BOM, los IDs, la instancia única, `VerifyServerProcess` y la limpieza de `dist_standalone`. **El defecto que reportó el usuario está resuelto.**

**Defectos nuevos (F4.4, prioridad alta: rompen el criterio "nunca fallar en silencio"):**

Medido por el pipe con `stop_route` y luego `start_route` con salida `CABLE-B Input`, que la regla de juego rechaza:

| Momento | `active` | `device_state` | `last_error` |
|---|---|---|---|
| Justo después de `stop_route` | **true** (la ruta todavía no paró) | ok | — |
| t + 0 tras `start_route` (`ok:true`) | **true** (es la ruta anterior) | ok | — |
| t + 200 ms | false | ok | — |
| t + 1 s | false | missing | "Selecciona la salida de los audífonos…" |
| Reinicio correcto con HyperX | true | ok | **sigue mostrando el error anterior** |

1. **La confirmación por `get_state` es engañosa.** `start_route` y `stop_route` son asíncronos: responden `ok:true` antes de que el hilo de la ruta abra o cierre los dispositivos, y `active` sigue reflejando la ruta anterior. La UI "confirma" en el primer sondeo (la sonda midió "activa en 0 ms"), aunque la ruta falle 200 ms después.
   **Corrección:** `start_route` espera, como mucho 3 s, a que la ruta informe *abierta* o *fallida*, y responde `ok:true` o `ok:false` con el `error` real. `stop_route` espera a que la ruta quede cerrada (≤ 1 s). Así la UI solo necesita mirar la respuesta. Como alternativa aceptable, `start_route` devuelve un `generation` y `get_state` informa `generation` y `phase` (`starting`, `running`, `failed`, `stopped`). La UI ignora lo que no sea de su generación.
2. **`last_error` queda pegado.** Se debe limpiar al abrir la ruta con éxito y al hacer `stop_route`.
3. **Motor de otra carpeta, desconexión silenciosa.** Si corre un `AudioHD.Engine.exe` fuera de las rutas permitidas (por ejemplo, el de `build-f3` mientras se usa la app de `dist_standalone`), `VerifyServerProcess` lo rechaza, como debe. Pero entonces `EnsureEngineConnected` lanza otro motor, que sale solo porque el pipe ya existe, y la UI queda desconectada sin decir nada.
   **Corrección:** si el pipe existe pero falla la verificación, no lanzar otro motor. Mostrar "Hay otro motor de Audio HD abierto desde <ruta>. Ciérralo o usa esa app", con un botón **Cerrar ese motor** que pida confirmación.
4. **Telemetría de R33:** añadir `reserve_percentile` y `reserve_ms` a `get_state` por ruta. Sin eso, la adaptación no se puede verificar en vivo.
5. (Menor) `mic_route.engine_p50_ms` vale siempre 0 en `get_state`. Reportar la latencia propia del micrófono, o quitar el campo.

**Aceptación F4.4:**
- [ ] `start_route` con salida `CABLE-B Input` en la ruta de juego devuelve `ok:false` con el motivo, y la UI lo muestra junto al botón sin dejarlo en DETENER.
- [ ] `start_route` con un dispositivo inexistente devuelve `ok:false` con "No se encontró el dispositivo".
- [ ] Tras un `stop_route` con `ok:true`, `get_state` muestra `active:false` de inmediato.
- [ ] Tras un error y un reinicio correcto, `last_error` está vacío.
- [ ] Con un motor ajeno a las rutas permitidas, la UI muestra el aviso y no lanza un segundo motor.
- [ ] `get_state` incluye `reserve_percentile` y `reserve_ms`.
- [ ] La prueba `--ipc-test` cubre los dos primeros casos (juego con salida virtual y dispositivo inexistente).

#### Revisión de F4.4 (29/11/2026): aprobada en el motor; quedan tres detalles (F4.5)

**Verificado por el analista** (motor de `dist_standalone`, idéntico por hash al de `build-f3`; CTest 9/9):

| Prueba por el pipe | Respuesta | `get_state` después |
|---|---|---|
| `stop_route` juego | `ok:true` en 118 ms | `active:false` |
| Juego con salida `CABLE-B Input` | `ok:false`, "Selecciona la salida de los audífonos…" (32 ms) | inactiva, con el error |
| Juego con dispositivo inexistente | `ok:false`, "No se encontró el dispositivo…" (57 ms) | inactiva, con el error |
| Juego con HyperX | `ok:true` (119 ms) | activa, `last_error` vacío |
| Micrófono con salida `CABLE-A Input` (cable del juego) | `ok:false`, "Otra ruta… ya usa este cable virtual." | inactiva |
| Restaurar el micrófono | `ok:true` | activa, `last_error` vacío |
| `reserve_percentile` / `reserve_ms` del juego | 99 / 9,23 ms | — |

**Motor ajeno:** con el motor de `build-f3` corriendo, la app de `dist_standalone` **no lanzó un segundo motor**. La pestaña Rutas mostró "Hay otro motor de Audio HD abierto desde …\build-f3\AudioHD.Engine.exe" y el botón **Cerrar ese motor**. Al desaparecer ese motor, la app lanzó el suyo y quitó el aviso, y las dos rutas quedaron en verde.

**Aprobado:** todos los criterios de F4.4.

**F4.5 (prioridad media; no bloquea las pruebas 6 y 7 si la app se abre con su propio motor):**
1. **Selectores vacíos tras recuperarse.** `RefreshRoutesUi` pone `_routesInitialSyncDone = true` aunque `ListDevices` haya fallado (motor ajeno o desconectado). Cuando la app se conecta después, los cuatro selectores quedan vacíos y las rutas siguen activas. Se reprodujo con UI Automation tras cerrar el motor ajeno.
   **Corrección:** marcar la sincronización solo cuando `ListDevices` y `get_state` tengan éxito, y repetirla al conectar con un motor nuevo (otro PID). Volver a cargar la lista de dispositivos en cada reconexión y cuando el motor avise de un cambio, no solo con `Items.Count == 0`, para que aparezcan los dispositivos conectados en caliente.
2. **La latencia del micrófono no es una medición.** `mic_route.engine_p50_ms` = 38,33 ms es una constante: `baseQueue` (736 frames = 15,33 ms) más `latencyFrames()` del DSP (23 ms). Probablemente cuenta dos veces el bloque de captura de 10 ms: R19–R21 midieron un p95 de 29,9 ms con esa misma reserva. Además, `reserve_percentile` del micrófono vale siempre 99, aunque la ruta del micrófono no usa `DropReserveP99`.
   **Corrección:** medir en vivo con QPC el tiempo entre la llegada de la muestra a la captura y su escritura en el render, más la latencia algorítmica del DSP, y reportar p50 y p95 reales. Mostrar `reserve_percentile` solo en las rutas que se adaptan, o devolver `null` en las demás. Criterio: el p95 medido del micrófono ≤ 30 ms (enmienda de la sección F2).
3. **Un inicio fallido apaga la ruta que funcionaba.** Con el micrófono activo, un `start_route` con un cable inválido lo dejó inactivo, y el usuario se queda sin voz por un error de selección. **Corrección:** validar la configuración nueva (reglas de cables y existencia de los dispositivos) antes de detener la ruta actual. Si la nueva falla al abrir, restaurar la anterior y responder `ok:false` con `"restored_previous":true`.

**Aceptación F4.5:**
- [ ] Motor ajeno → se cierra → la app conecta: los cuatro selectores muestran los dispositivos de las rutas activas.
- [ ] `mic_route` reporta `engine_p50_ms` y `engine_p95_ms` medidos, que varían en vivo, con p95 ≤ 30 ms.
- [ ] Un `start_route` inválido sobre una ruta activa la deja activa con la configuración anterior.

#### Revisión de F4.5 (30/11/2026): el motor queda aprobado; un defecto nuevo en los selectores (F4.6)

**Verificado por el analista** (CTest 9/9; el motor de `dist_standalone` es idéntico por hash al de `build-f3`):

| Prueba | Resultado |
|---|---|
| Micrófono en vivo, 60 s | p50 25,6–25,7 ms, p95 **30,4 ms**, 0 underruns, `reserve_percentile:null` |
| Juego en vivo, 60 s | p50 8,6–9 ms, p95 de 21,5 a 15,7 ms, 1 ocultamiento |
| **R33 en vivo** | Percentil de 99 a **98** a los 60 s (1 ocultamiento por minuto, menos de 2). Funciona |
| Micrófono activo, inicio con `CABLE-A Input` | `ok:false` y `restored_previous:true`. La ruta siguió activa con CABLE Input y `last_error` vacío |
| Micrófono activo, inicio con un dispositivo inexistente | `ok:false` y `restored_previous:true`. Siguió activa |
| Juego activo, inicio con `CABLE-B Input` | `ok:false` y `restored_previous:true`. Siguió activo con HyperX |
| `engine.json` | UTF-8 sin BOM. La "ó" está bien guardada |

**Aprobado:** la latencia real del micrófono, `reserve_percentile:null`, que se conserve la ruta anterior, y R33.

**Observación sobre el criterio del micrófono:** el p95 medido fue 30,4 ms, contra el límite de ≤ 30 ms; Codex informó 29,9. Está en el límite y no bloquea. Queda como **R34** (baja): aplicar a la ruta del micrófono la reserva adaptativa de la ruta de juego (`DropReserveP99` con un mínimo igual al bloque de captura), con el objetivo de un p95 ≤ 28 ms y 0 underruns en 5 corridas de 60 s.

**F4.6 (prioridad alta: afecta a la prueba 6 del usuario):**
1. **Los selectores se vacían al volver a la pestaña Rutas.** `RefreshRoutesUi` corre en cada visita a la pestaña, hace `Items.Clear()` en los cuatro combos y los vuelve a llenar. Solo restaura la selección si `pidChanged`. `Items.Clear()` pone `SelectedItem = null`, así que con el mismo motor, la segunda visita deja los cuatro selectores vacíos. También borra una selección que el usuario no ha confirmado.
   **Corrección:** antes de `Clear()`, guardar el `SelectedValue` (id) de cada combo y restaurarlo después. Sincronizar desde el motor solo si cambió el PID, o si el combo quedó vacío y la ruta está activa.
2. **La app solo relanza el motor si estás en la pestaña Rutas.** `UpdateRouteHealthBadges`, que llama a `EnsureEngineConnected`, solo se llama dentro de `_currentTab == "06_RUTAS"` y cuando `TryReadMeters` tiene éxito. Si el motor muere (un fallo, o un motor ajeno que se cierra) mientras estás en otra pestaña o la ventana está en la bandeja, el motor no vuelve hasta que entres en Rutas. Además, la UI mantiene abierto el mapa de medidores del motor muerto y muestra valores congelados.
   **Corrección:** un temporizador propio de 2 s, que corra en cualquier pestaña y con la ventana oculta, que vigile la conexión con el motor (`get_state` ligero) y relance el motor si no hay servidor. Al reconectar con otro PID, cerrar y reabrir el mapa de medidores.
3. (Menor) **El mapa de medidores no se verifica.** `TryReadMeters` abre `Local\AudioHD.Meters` sin comprobar el dueño, así que con un motor ajeno muestra sus medidores. Abrirlo solo si la conexión por el pipe está verificada.

**Aceptación F4.6:**
- [ ] Rutas → otra pestaña → Rutas (5 veces): los cuatro selectores siguen mostrando los dispositivos.
- [ ] Elegir un dispositivo sin pulsar INICIAR, cambiar de pestaña y volver: la elección sigue ahí.
- [ ] Con la UI en otra pestaña o en la bandeja, `taskkill /F` del motor: en ≤ 5 s hay un motor nuevo y las rutas restauradas desde `engine.json`.
- [ ] Prueba automatizada de UI (UI Automation o una prueba del ViewModel) que cubra los dos primeros puntos.

#### Revisión de F4.6 (30/11/2026): selectores aprobados; el vigilante tumba la app (F4.7, severidad alta)

**Verificado:** CTest 9/9. El motor de `dist_standalone` es idéntico al de `build-f3`. `--ui-test` pasó en 4,4 s. El código de los selectores guarda y restaura `SelectedValue` por id. **Los puntos 1 y 3 quedan aprobados.**

**El punto 2 falla, y es peor que antes.** Con la app de `dist_standalone` abierta, maté el motor 3 veces con `taskkill /F`. Durante más de 40 s no apareció ningún motor nuevo: vigilando procesos cada 100 ms, no hubo ni un intento de lanzarlo. La app abrió un diálogo **"Audio_HD - Error: System.IO.IOException: Pipe is broken"**. Lo lanza `AppDomain.UnhandledException`, así que el error es fatal y la app se cierra al pulsar Aceptar.

**Causa** (reproducida con el `EngineClient` real en una sonda de consola):
```
SendCommand → catch → DisconnectPipeOnly() → _writer.Dispose()
  → StreamWriter.Flush() sobre el pipe roto → IOException "Pipe is broken"
```
La excepción se lanza **dentro del `catch`** de `SendCommand`, así que sale al tick del `DispatcherTimer` (`MainWindow.xaml.cs:313`) antes de llegar a `EnsureEngineConnected`. Además, como `_writer.Dispose()` lanza antes de poner los campos a `null`, `_reader`, `_pipe` y `_writer` quedan colgados y cada llamada siguiente vuelve a fallar. **Esto afecta a cualquier muerte del motor** (fallo, actualización o motor ajeno cerrado), no solo al vigilante. Antes estaba oculto porque nadie llamaba a `SendCommand` tras la muerte del motor.

**Corrección F4.7:**
1. `DisconnectPipeOnly()` nunca lanza: copiar las referencias a variables locales, poner los campos a `null` **primero** y desechar cada objeto en su propio `try/catch`. No desechar el `StreamWriter` sobre un pipe roto, o usar `leaveOpen` y desechar solo el pipe.
2. `SendCommand` y todo `EngineClient` público no lanzan nunca: devuelven `null`/`false`.
3. El tick del vigilante va en `try/catch` y registra el error. Un fallo de E/S con el motor nunca debe llegar a `AppDomain.UnhandledException`.
4. Añadir un `DispatcherUnhandledException` que marque la excepción como manejada, la registre y muestre un aviso no fatal. Hoy cualquier excepción en un tick cierra la app.
5. `--ui-test` debe incluir: UI abierta en otra pestaña → `taskkill /F` del motor → en ≤ 5 s hay un motor nuevo, las rutas están restauradas y no hubo diálogo de error. Repetirlo 3 veces seguidas.
6. (Menor) `App.xaml.cs` muestra "OcurriÃ³" (mojibake): guardar el archivo como UTF-8.
7. (Menor) El tick hace `get_state` síncrono en el hilo de UI y sin tiempo límite. Si el motor se cuelga sin morir, `ReadLine` congela la UI. Hacer la consulta con un tiempo límite de 500 ms, o en un hilo de fondo.

**R34:** Codex probó el mínimo `capturePeriodMic` y el p95 subió a 37,5 ms, así que lo revirtió. Es correcto no forzarlo. Queda abierto con prioridad baja.

**Aceptación F4.7:**
- [ ] 3 rondas de `taskkill /F` del motor con la UI en otra pestaña y en la bandeja: motor nuevo en ≤ 5 s, rutas activas, sin diálogo de error y la UI sigue viva.
- [ ] Una prueba unitaria de `EngineClient` contra un servidor que muere a mitad de la conexión: `SendCommand` devuelve `null` sin lanzar, y la siguiente `TryConnect` funciona.

#### Revisión de F4.7 (30/11/2026): aprobada. F4 queda cerrada en lo automatizable

**Verificado por el analista:** CTest 9/9. El motor de `dist_standalone` es idéntico por hash al de `build-f3`.

| Prueba con `dist_standalone\Audio_HD.exe` | Motor nuevo | Rutas | Diálogos | UI |
|---|---|---|---|---|
| Ventana oculta en la bandeja (`WM_CLOSE`), ronda 1 | 974 ms | las dos ok | ninguno | viva |
| Ronda 2 | 825 ms | las dos ok | ninguno | viva |
| Ronda 3 | 865 ms | las dos ok | ninguno | viva |
| Ventana visible | 1.969 ms | — | ninguno | responde |

En el código, `DisconnectPipeOnly` pone los campos a `null` antes de desechar y solo desecha el pipe, dentro de `try/catch`. `SendCommand` tiene un tiempo límite opcional. El tick del vigilante consulta en `Task.Run` con 500 ms, dentro de `try/catch` y con un indicador contra reentradas. `DispatcherUnhandledException` marca la excepción como manejada. **Se cumplen los criterios de F4.7.**

**Menores (no bloquean; para cuando se toque ese código):**
- `crash.log` se escribe en el directorio de trabajo, que puede ser `System32` o no tener permiso de escritura. Moverlo a `%LOCALAPPDATA%\AudioHD\crash.log`.
- Un motor **colgado** (vivo pero sin responder) no se reinicia: el vigilante se desconecta y reintenta para siempre. Tras 3 tiempos límite seguidos, mostrar "El motor no responde" con un botón **Reiniciar motor**.
- `RunF46UiSelfTest` y `ForceCloseForTest` viven en `MainWindow` de producción. Moverlos detrás de `#if` o a una interfaz de pruebas.

**Estado de F4:** el IPC, la UI delgada, la persistencia, R14 automático, la seguridad del pipe, el vigilante y los errores visibles están verificados. **Faltan las pruebas 6 y 7 del usuario para cerrarla.**

#### Revisión de los menores de F4.7 y de la propuesta de F5 (30/11/2026)

**Verificado:** CTest 9/9. El motor no cambió (es el mismo hash). `--ui-test` pasó, con 3 relanzamientos en 758, 895 y 1.088 ms. `--ipc-test` pasó, incluida la recuperación con servidor muerto. Con `crash.log` en `%LOCALAPPDATA%\AudioHD` y los métodos de prueba fuera de `MainWindow`, **esos dos menores quedan aprobados.** La latencia del micrófono varía entre corridas, con p95 de 26 a 30 ms, sin cambios en el motor.

**El aviso de "motor no responde" falla, y la UI se congela (F4.8, prioridad media).** Prueba: con la app de `dist_standalone` abierta, suspendí el proceso del motor con `NtSuspendProcess` durante 20 s.

| Resultado esperado | Resultado obtenido |
|---|---|
| Aviso "El motor no responde" en ≤ 8 s | **Nunca apareció** |
| La UI sigue respondiendo | **`Responding=False` durante todo el congelamiento.** Se recuperó al reanudar el motor |

**Causa:** un pipe hacia un proceso congelado **sí conecta**, porque el núcleo completa la conexión pendiente de `ConnectNamedPipe`. Tras el tiempo límite del tick, `EnsureEngineConnected()`, que corre en el hilo de UI, reconecta y llama a `TryGetState` (`MainWindow.xaml.cs:279`) **sin tiempo límite**, y `ReadLine` espera para siempre. De las 9 llamadas a `SendCommand` en `EngineClient`, solo `shutdown` lleva tiempo límite. Además, `_consecutiveWatchdogTimeouts` vuelve a 0 en cuanto la reconexión "funciona", así que el contador nunca llega a 3.

**Corrección F4.8:**
1. Poner un tiempo límite por defecto a **todas** las llamadas de `EngineClient`: 1.000 ms en general y 4.000 ms en `start_route`, que espera hasta 3 s. Ninguna llamada al motor puede bloquear el hilo de UI sin límite.
2. La reconexión del vigilante, incluido `EnsureEngineConnected`, se hace fuera del hilo de UI. La UI solo recibe el resultado.
3. Poner el contador a 0 **solo** cuando un `get_state` se responda dentro de su tiempo límite, no al reconectar.
4. "Reiniciar motor" mata solo el PID verificado (`ConnectedServerPid`, o el proceso con la ruta permitida), no todos los `AudioHD.Engine` por nombre.
5. Agregar a `--ui-test`: suspender el motor (`NtSuspendProcess`) → aviso en ≤ 8 s y la UI responde todo el tiempo → pulsar Reiniciar → motor nuevo con las rutas restauradas.

---

#### F5 — revisión de la propuesta de diseño

**Línea base confirmada por el analista** (i9-10900, un hilo con afinidad fija): MicChain a 76,6× de tiempo real (≈ 1,3 % de un núcleo) y GameChain a 125× (≈ 0,8 %). Las cifras de Codex son correctas. El margen para el modo Max es de ≈ 3 % de un núcleo.

**Se aprueba:** mantener RNNoise como modo estándar, con DFN3 como modo Max opcional; el de-esser en la cadena posterior; la huella de ruido solo a petición; Steam Audio frente a libmysofa crudo; y el banco `--f5-proto` **antes** de tocar WASAPI.

**Correcciones a la propuesta:**
1. **DFN3 no "encaja directo" en latencia.** DeepFilterNet3 a 48 kHz usa una ventana de 20 ms con salto de 10 ms y lookahead de filtro y de convolución. Su documentación reporta una latencia algorítmica del orden de 40 ms con la configuración por defecto (**verificarlo en el banco**). Frente a los ≈ 20 ms algorítmicos de RNNoise, el modo Max añadiría unos 20 ms o más, y el p95 del micrófono quedaría por encima de 50 ms.
   **Decisión:** el modo Max es opcional y tiene su propio límite. **El p95 medido del micrófono en modo Max debe ser ≤ 60 ms**, y la UI lo indica ("Máxima limpieza · +20 ms aprox."). El banco también mide la variante con lookahead 0 y reporta limpieza contra latencia, para elegir con datos.
2. **La CPU de DFN3 es el riesgo principal.** Según el CPU y los hilos, se han publicado factores de tiempo real del orden de 0,04 a 0,2: entre 4 % y 20 % de un núcleo, frente a un margen del 3 %. **El criterio de F5 no cambia: el modo Max cuesta ≤ 5 % de un núcleo en total en la ruta del micrófono, en este i9-10900 con un hilo.** Si no se cumple, se decide con los números, no se relaja en silencio.
3. **Tiempo de ejecución:** evaluar primero la **API C oficial de libDF** (Rust y tract, MIT/Apache, con el modelo empaquetado y sin ONNX Runtime), y comparar con ONNX Runtime estático. Hay que demostrar **0 asignaciones por bloque** con un gancho de asignación en el banco. Si la librería asigna memoria en cada frame, DFN3 corre en **un hilo de trabajo propio** con una cola SPSC. Si un bloque no llega a tiempo, se usa la salida de RNNoise de ese bloque (degradación gradual, nunca un hueco), y eso se cuenta en la telemetría (`dfn_fallback_blocks`).
4. **HRTF y el número de canales: falta este punto.** `CABLE-A` está en **estéreo**. El sonido envolvente virtual solo tiene sentido si el juego entrega 7.1, y para eso el usuario debe poner `CABLE-A Input` en 8 canales en Windows (VB-CABLE lo permite). Con una entrada de 2 canales, la HRTF no puede posicionar nada: solo da externalización tipo *crossfeed*. Diseño:
   - Con 8 canales de entrada → `IPLVirtualSurroundEffect` de Steam Audio (7.1 → binaural), en lugar de 8 fuentes binaurales sueltas.
   - Con 2 canales → solo "Externalizar" (*crossfeed*), con una etiqueta honesta en la UI: "no posiciona; activa 7.1 en el cable para envolvente real".
   - **Nunca está activa por defecto en el preset competitivo** hasta pasar una prueba de localización. La HRTF colorea los agudos y puede pelear con el realce de pasos.
5. **A/B honesto:** HRTF y DFN3 entran con compensación de sonoridad (principio 5 de la sección 8), con `delta_ab` dentro de ±0,5 LU, igual que en F3.

**Criterios del banco `--f5-proto` (siguiente entrega; sin integrar en WASAPI):**
- [ ] DFN3 sobre `mic-fixture/entrada.wav`: factor de tiempo real, ciclos por muestra, **latencia algorítmica medida** por correlación con un impulso, asignaciones por bloque y reducción de ruido frente a RNNoise con las métricas de `audiohd_mic_noise_fixture`. Con lookahead por defecto y con 0.
- [ ] Steam Audio Virtual Surround 7.1 → binaural, con bloques de 480: factor de tiempo real, latencia añadida medida y asignaciones por bloque. Objetivo: ≤ 1,5 % de un núcleo.
- [ ] Una tabla resumen: micrófono Max (≤ 5 %), juego con HRTF (≤ 2,5 % en total) y latencias medidas, con la recomendación de librería según esos datos.
- [ ] Licencias añadidas a la sección 9 y tamaño de los binarios nuevos para `dist_standalone`.

#### Revisión de F4.8 y del banco `--f5-proto` (30/11/2026)

**Verificación independiente:** CTest pasa 9/9 (`build-f3`; motor sin cambios). `--ipc-test` da código 0: `mic_p50` = 24,6 ms, `mic_p95` = 29,2 ms y la recuperación con el servidor muerto funciona. En `--ui-test`, F4.6 pasa y F4.7 relanza el motor en 833, 623 y 946 ms. El código está revisado: hay tiempos límite en todo `SendCommand` (1 s por defecto y 4 s en `start_route`), la comprobación del vigilante corre en `Task.Run`, el contador solo se reinicia con un `get_state` respondido y Reiniciar mata solo un PID con ruta permitida. Con el motor suspendido, la UI responde: `maxUiLag` máximo de 23 ms en 4 corridas.

**F4.8: aprobada con un menor (R35).** El aviso salió en 6757, 6943 y 6944 ms en tres corridas, pero **una de cuatro falló** (no apareció en ≤ 8 s). La causa: con el motor suspendido, `TryConnect(100)` devuelve `NoServer` porque el servidor congelado no abre otra instancia del pipe. Entonces `EnsureEngineConnectedCore` **lanza un `AudioHD.Engine.exe` nuevo en cada ciclo**, que sale por instancia única, y espera 250 ms más `TryConnect(1500)`. Cada ciclo dura unos 2,4 s más el arranque del proceso, y `_watchdogChecking` salta los ticks intermedios. Así, el tercer timeout cae entre 6,7 y más de 8 s según la carga.
- **R35 (menor):** si `IsVerifiedEngineProcessAlive` es verdadero, el vigilante **no llama a `TryStartEngine`** ni espera 1500 ms; cuenta el timeout y termina el ciclo en ≤ 700 ms. El aviso se basa en el tiempo desde el último `get_state` correcto (≥ 5 s), no en contar ciclos. Criterio: aviso entre 5 y 7 s en 5 de 5 corridas de `--ui-test`, sin procesos `AudioHD.Engine` nuevos mientras el motor está suspendido.
- Nota (no bloquea): `OnRestartEngineClick` y `OnCloseForeignEngineClick` llaman a `EnsureEngineConnected()` en el hilo de UI (hasta unos 2,8 s en el peor caso). Moverlas a `Task.Run` junto con R35.

**Banco `--f5-proto`: aprobado como banco.** Lo corrí dos veces más (i9-10900, un hilo):

| Variante | Codex | Revisión (2 corridas) | Latencia medida | Asignaciones / bloque |
|---|---|---|---|---|
| RNNoise + AGC2 + DSP | 65,7× · 1,52 % | 75,8–81,6× · 1,23–1,32 % | 22,98 ms | 0 |
| DFN3 (lookahead por defecto) | 13,9× · 7,19 % | 17,6–21,1× · 4,73–5,68 % | **30,00 ms** | **~722 `HeapAlloc`** |
| DFN3 LL (lookahead 0) | 5,4× · 18,4 % | 6,4–7,0× · 14,3–15,6 % | 10,00 ms | ~724 `HeapAlloc` |
| Steam Audio Virtual Surround 7.1 | 282× · 0,35 % | 318–320× · 0,31 % | 3,25 ms (retardo de pico HRTF) | 0 |

Auditoría del banco:
- El gancho de `HeapAlloc` sí cubre `phonon.dll`: enlaza el CRT de forma estática e importa `HeapAlloc` de `KERNEL32` directamente. El 0 de Steam Audio es creíble.
- `OpenCL.dll`, `GPUUtilities.dll` y `TrueAudioNext.dll` son **imports diferidos** de `phonon.dll`. Solo hay que distribuir `phonon.dll`.
- **Corrección a mi estimación anterior:** la latencia algorítmica de DFN3 es **30 ms** (ventana de 960 − salto de 480 + 2 × 480 de lookahead), no 40. El modo Max añade unos 20 ms frente a RNNoise, y el p95 del micrófono quedaría alrededor de 50 ms, dentro del límite de 60.
- **`sil_atten` = 199,29 dB no es una medida, es la saturación del piso de 1e-12.** DFN3 entrega ceros exactos en las pausas (su máscara a cero cuando el LSNR es muy bajo, con `atten_lim` = 100 dB). La fixture tampoco distingue la calidad, porque las tres variantes retienen el 100 % de la voz con el umbral de 0,25. **Antes de la integración**, el banco necesita una métrica de calidad: voz con ruido no estacionario (teclado, ventilador o calle) a un SNR conocido, con mejora de SNR segmental y, si se puede, DNSMOS o PESQ offline. Además, debe correr con `atten_lim` en 30 y 100 dB. Un producto con −100 dB suena a *gate* duro, y uno con −30 dB suena más natural.
- La variante LL es otro modelo, más grande (36 MB). Cuesta 3 veces más CPU y queda **descartada**.

**Decisiones de F5 con estos datos:**
1. **HRTF: Steam Audio aprobado** (0,31 % más ~0,76 % de GameChain ≈ 1,1 %, frente a un objetivo de ≤ 2,5 %; 0 asignaciones). Sigue sujeto a 7.1 en `CABLE-A` y a no ir por defecto en el preset competitivo. Costo: +52,95 MB en `dist_standalone`.
2. **Micrófono Max: DFN3 por defecto vía libDF, solo en hilo de trabajo.** Las ~722 asignaciones por bloque lo prohíben en el hilo WASAPI. El costo (4,7–7,2 % solo DFN3, más el resto de la cadena) **no cumple el ≤ 5 % del criterio**. Hay dos caminos, y se decide con números en la siguiente entrega del banco:
   - a) ONNX Runtime estático (EP de CPU, un hilo, `intra_op` = 1) con los ONNX del mismo tar.gz: factor de tiempo real, asignaciones por bloque con arena preasignada y tamaño del binario.
   - b) Si ninguno baja de 5 %, **se propone al usuario cambiar el criterio a ≤ 8 % en modo Max** (es opcional y avisa del costo). No se relaja en silencio.
3. El modo Max **nunca reemplaza** a RNNoise como estándar.

**Para la siguiente entrega (Codex):**
- [ ] R35 y mover a `Task.Run` las llamadas de Reiniciar y Cerrar motor ajeno; `--ui-test` pasa 5 de 5.
- [ ] `--f5-proto` con ONNX Runtime para DFN3 (opción a): factor de tiempo real, asignaciones y tamaño.
- [ ] Métrica de calidad del banco: fixture de ruido no estacionario, mejora de SNR segmental, `atten_lim` 30 y 100 dB, y DNSMOS o PESQ si la licencia lo permite. Además, un WAV de escucha por variante en `tests/fixtures/f5_listen_*.wav`.
- [ ] Sigue sin integrarse en WASAPI.

#### Revisión de R35 y del banco F5 con ONNX Runtime (30/11/2026)

**Publicación:** `dist_standalone\Audio_HD.exe` quedó bloqueado porque la app del usuario estaba abierta. En la revisión lo copié desde `dist_standalone_stage\` con la app cerrada y la relancé: las dos rutas están `active` y `ok`. `dist_standalone_stage\` puede borrarse.

**Verificación independiente:**
- CTest pasa 9/9.
- `--ui-test`, 3 corridas: R35 pasa en las tres, con el aviso en 6374 y 6409 ms y sin procesos extra. Pero **en 1 de 3 F4.8 falló por `maxUiLag` = 902 ms** (límite de 600).
- `--ipc-test` **falló** con `okFinal=False`: `mic_p95` dio 31,9 ms y la prueba exige ≤ 30.

**R35: aprobado.** Ya no se lanzan motores mientras hay uno colgado, y el aviso sale entre 6,2 y 6,5 s, dentro del rango de 5 a 7.

**R36 (menor): queda una llamada al pipe en el hilo de UI.** El sondeo de salud del temporizador de medidores (`UpdateRouteHealthBadges`, cada 15 ticks, con `TryGetState` de 1 s) solo se salta si `_watchdogChecking` o los timeouts están activos. Justo al congelarse el motor, ninguno de los dos lo está todavía, y la UI se bloquea hasta 1 s. Esa es la causa de los 902 ms. Las acciones del usuario (Iniciar, Detener, preset, bypass y sliders) también bloquean hasta 1 s con el motor colgado.
- Corrección: el vigilante ya pide `get_state` cada segundo. Que guarde el último estado parseado y que `UpdateRouteHealthBadges` lo pinte desde esa caché, **sin llamar al pipe desde el hilo de UI**. Las acciones de rutas y parámetros pasan a `await Task.Run(...)`.
- Criterio: `maxUiLag` ≤ 100 ms en 5 de 5 corridas de `--ui-test`.

**Umbral de `--ipc-test`:** el motor no cambió. En vivo, `mic_p95` varía entre 27,7 y 31,9 ms según la corrida (en la app del usuario, 31,0 ms). Un límite de 30 ms es inestable. Debe ser **≤ 35 ms** en la prueba, y la meta de ≤ 28 ms sigue en R34.

**Banco F5, segunda iteración (dos corridas de la revisión):**

| Variante | CPU de un núcleo | Asignaciones / bloque |
|---|---|---|
| RNNoise + AGC2 + DSP | 1,32–1,37 % | 0 |
| DFN3 libDF (tract) | 5,90–6,49 % | ~722 |
| DFN3 ONNX Runtime 1.20.1 (1 hilo, arena) | 8,11–8,29 % | 0 |
| Steam Audio Virtual Surround 7.1 | 0,32–0,33 % | 0 |

ONNX Runtime elimina las asignaciones, pero es más lento que tract en este modelo, que es pequeño y recurrente, y añade 20 MB. **Se descarta ONNX Runtime; se queda libDF en un hilo de trabajo.**

**Métrica de calidad (SNR segmental, ruido no estacionario a 5 dB):** la recalculé por mi cuenta en Python sobre los WAV de escucha, con búsqueda de retardo y ganancia por ventana.
- DFN3: **14,4–15,5 dB frente a 6,0–7,6 dB de entrada (+8 dB)**, con retardo de 30,00 ms. Se confirma. `atten_lim` de 30 y de 100 dB dan lo mismo, así que queda **30 dB por defecto**, que suena más natural.
- **La fila de RNNoise no sirve para comparar.** Mide toda la cadena (AGC2 variable, EQ, compresor, gate y limitador), que cambia la forma de onda aunque el ruido baje: da 3,0–3,9 dB incluso con ganancia por ventana. La comparación justa es **denoiser contra denoiser**: RNNoise solo frente a DFN3 solo, y la cadena completa con cada denoiser delante. Así sería el modo Max, que solo reemplaza esa etapa.
- `f5_clean_voice.wav` no tiene procedencia documentada. Hay que anotar su origen y licencia en `tests/fixtures/README` (si no es libre, reemplazarlo por una grabación propia o de un corpus CC0/CC-BY).

**Decisión pendiente del usuario: el presupuesto del modo Max.** DFN3 cuesta entre 4,7 y 8,1 % de **un** núcleo según la carga, y ninguna variante baja del 5 %. En un i9-10900 de 10 núcleos, el 8 % de un núcleo es **≈ 0,4 % de la CPU total**. El analista recomienda aprobar **≤ 8 % de un núcleo en modo Max**: opcional, en un hilo de trabajo con SPSC y respaldo con RNNoise, con la UI mostrando el costo y con el ABX de F5 como condición para mantenerlo. El estándar sigue siendo RNNoise.

**Siguiente entrega (Codex), según lo que decida el usuario:**
- [ ] R36: estado cacheado del vigilante, acciones con `Task.Run`, `maxUiLag` ≤ 100 ms en 5/5.
- [ ] `--ipc-test` con `mic_p95` ≤ 35 ms.
- [ ] Banco: RNNoise solo frente a DFN3 solo en SNR segmental, la cadena completa con cada denoiser y el origen de `f5_clean_voice.wav`.
- [ ] Hilo DFN3, primero offline en el banco (`--f5-thread`):
  - Un hilo de audio simulado a 10 ms con prioridad alta, y DFN3 en un hilo de trabajo.
  - Cola SPSC sin bloqueos y respaldo por bloque con RNNoise, contado en `dfn_fallback_blocks`.
  - Latencia total medida: p95 ≤ 60 ms.
  - Tres escenarios de 60 s: sin carga, con carga de fondo en todos los núcleos menos uno (simula un juego) y con el proceso limitado a 4 núcleos (aproxima un i3-10105).
  - Criterio: 0 huecos y `dfn_fallback_blocks` ≤ 1 % sin carga y con carga, y el reporte del 4 núcleos.

**Decisión del usuario (30/11/2026): aprobado.** El modo Max cuesta **≤ 8 % de un núcleo** en el i9-10900 de referencia. Es opcional, corre en un hilo de trabajo con respaldo de RNNoise, la UI muestra su costo y en CPUs de 4 núcleos o menos avisa: "Máxima limpieza puede costar FPS en este equipo". RNNoise sigue como estándar, y el ABX de F5 es condición para mantener el modo Max.

#### Revisión de R36, de la comparación justa y de `--f5-thread` (30/11/2026)

**Verificación independiente:**
- CTest pasa 9/9.
- `--ipc-test` da código 0 (`mic_p95` = 30,5 ms, con el umbral nuevo de 35).
- `--ui-test` pasa 3 de 3, con el aviso en 5523–6355 ms, `maxUiLag` de 18–20 ms y sin procesos extra.
- En el código, `UpdateRouteHealthBadges` lee `_cachedEngineState`, y las seis acciones de rutas usan `Task.Run`.
- La app del usuario está relanzada con las dos rutas en `ok`.

**R36: aprobado. Con esto, F4 queda cerrada en lo automatizable;** solo faltan las pruebas 6 y 7 del usuario.

**`tests/fixtures/README.md`: aprobado.** La voz es TTS de SAPI5 generada localmente. Sirve para el banco, pero **el ABX final de F5 se hace con la voz real del usuario**, no con TTS.

**Comparación justa: un error de alineación.** "Cadena completa + DFN3 = −2,66 dB" es un artefacto: el banco alinea con 30 ms, pero la cadena añade unos 2,9 ms y el retardo real es de **32,92 ms**. Recalculado con búsqueda de retardo sobre `f5_listen_*.wav`:

| Variante | Retardo real | segSNR | Con ganancia por ventana |
|---|---|---|---|
| Entrada ruidosa | 0 | 6,03 | 7,57 |
| RNNoise solo | 19,98 ms | 6,65 | 7,25 |
| **DFN3 solo** | 30,00 ms | **14,43** | 15,52 |
| Cadena + RNNoise | 22,90 ms | 3,60 | 3,94 |
| **Cadena + DFN3** | 32,92 ms | **5,13** | 5,47 |

**Conclusión:** con ruido no estacionario, RNNoise casi no mejora la forma de onda (+0,6 dB) y DFN3 mejora +8,4 dB. La cadena posterior (EQ, compresor y gate) baja el segSNR de ambos porque cambia la forma de onda; esto no es un defecto. Corrección: medir el retardo por correlación para cada variante, no con constantes.

**Banco `--f5-thread`: aprobado como prototipo, con tres correcciones antes de integrarlo.** Mi corrida: sin carga, 0 huecos y 0 % de respaldo (p95 de 50,99); con carga en N−1, 0 y 0 % (p95 de 50,60); a 4 núcleos con carga, **3,05 % de respaldo** (Codex midió 2,2 %). La cola SPSC, el temporizador de alta resolución y el evento de activación están bien.
1. **R37: el respaldo no está alineado en el tiempo.** La salida de DFN3 sale con unos 50 ms (30 algorítmicos + 20 de colchón) y la de RNNoise con unos 23. Al caer al respaldo, el audio saltaría unos 27 ms hacia atrás o hacia adelante: un clic, una sílaba repetida o cortada. Corrección:
   - El hilo de audio corre **solo el denoiser RNNoise** en cada bloque y lo guarda en una línea de retardo alineada exactamente con la ruta de DFN3.
   - Elige el bloque de DFN3 o el de RNNoise retrasado, con un **fundido de 5 ms** en cada cambio.
   - Después pasa **una sola cadena posterior** (AGC2, EQ, compresor, gate y limitador), compartida por las dos rutas.
   - Prueba: con voz real (`f5_clean_voice` + ruido), forzar el respaldo en el 5 % de bloques al azar. La diferencia con la salida de solo DFN3 no muestra discontinuidades (detector de clics: salto de muestra > 6× la mediana local = 0).
2. **R38: medir la latencia, no calcularla.** Hoy `lat` = 30 + tiempo en cola, con un colchón fijo de 2 bloques, así que el 50 ms sale por construcción. Corrección:
   - Inyectar un impulso o una voz por la ruta completa simulada y medir por correlación de la entrada a la salida.
   - Probar **colchón de 1 bloque** (10 ms) contra 2: con 1 bloque y 0 % de respaldo en los escenarios 1 y 2, se queda en 1.
   - Motivo: el p95 del micrófono en vivo hoy es de 30–32 ms con unos 23 algorítmicos. El modo Max suma unos 20 ms de DFN3 más el colchón. Con 20 ms de colchón quedaría cerca de 70 ms, por encima del límite de 60; con 10 ms, cerca de 60.
3. **El código de salida sigue mal.** `for (const auto& r : {s1, s2, s3})` itera copias de un `initializer_list`, así que `&r != &s3` siempre es verdadero, el escenario 3 (solo reporte) se evalúa y el banco sale con 1. Además, `audiohd_bench.exe` (17:49) es anterior a la corrección de `main.cpp` (17:53). Corrección: un bucle con índice o un indicador `reportOnly` por escenario; recompilar y comprobar el código 0.
4. **Escenario de 4 núcleos (3 % de respaldo):** aceptado como reporte. Con R37, ese 3 % se vuelve inaudible (RNNoise alineado y con fundido), y la UI ya avisa en CPUs de 4 núcleos. La telemetría `dfn_fallback_blocks` irá en `get_state` cuando se integre.

**Siguiente entrega (Codex):**
- [ ] R37: denoiser RNNoise en línea de retardo alineada, fundido de 5 ms y una sola cadena posterior; prueba de respaldo forzado con 0 clics.
- [ ] R38: latencia medida de punta a punta y comparación de colchón de 1 y 2 bloques.
- [ ] El código de salida de `--f5-thread` corregido y recompilado.
- [ ] `--f5-proto`: retardos medidos por correlación para cada variante.
- [ ] Sigue sin integrarse en WASAPI. La integración (F5.1) viene después de R37 y R38.

#### Revisión de R37, R38 y retardos medidos (30/11/2026)

**Verificación independiente:** CTest pasa 9/9. `--f5-thread` sale con **código 0**: R37 da 57 respaldos forzados (5,01 %), salto máximo de 0,017 frente a un umbral de 0,030 y **0 clics**. R38 da 42,92 ms con colchón de 1 bloque y 52,92 ms con 2. Los escenarios con colchón de 1 bloque: sin carga, 0 huecos, 0 % y p95 de 43,55 ms; con carga en N−1, 0, 0 % y 43,25 ms; a 4 núcleos, 0 huecos y 2,58 % (solo reporte). `--f5-proto` sale con código 0 y retardos medidos (19,98; 30,00; 22,90; 32,92 ms), que coinciden con mi recálculo.

**R37 y R38: aprobados.** La línea de retardo es de 1440 + 480 − 959 = 961 muestras, el fundido de 5 ms funciona y la cadena posterior es única. El colchón queda en **1 bloque**. La latencia de punta a punta en modo Max es de 42,9 ms algorítmicos, frente a unos 23 del modo estándar (+20 ms). En vivo se espera un p95 de unos 51 ms, dentro del límite de 60.

**R39 (media, antes de F5.1): en modo Max el gate queda desactivado.** En `mic_pipeline.cpp:105-116`, `voice` solo se calcula si existe `s.denoiser`. Con `MicSettings::rnnoise = false`, la cadena posterior de `AlignedMaxPath` deja `voice = true` siempre, así que **el gate nunca cierra**. En las pausas pasaría el residuo de DFN3 (−30 dB), y AGC2 podría subirlo. Corrección:
- `MicPipeline` acepta una probabilidad de voz externa (`process(block, externalVoiceProb)`).
- `AlignedMaxPath` le pasa la probabilidad que ya devuelve `rnnoise_process_frame`, retrasada con la misma alineación (961 muestras, unos 2 bloques). Alternativa: el LSNR que devuelve `df_process_frame`.
- Prueba en el banco: con la fixture ruidosa, en modo Max el gate cierra en las pausas (nivel de salida en pausas ≤ el del modo estándar) y no recorta las sílabas iniciales (retención de voz ≥ 99 %).

**Siguiente entrega del motor (Codex):** R39 y después **F5.1**, la integración de DFN3 en `AudioHD.Engine`:
- Parámetro `mic_clean_mode` = `standard` | `max` con `set_param`.
- `dfn_fallback_blocks` y la latencia del modo en `get_state`.
- El aviso de CPU de 4 núcleos o menos se expone como `cpu_cores_physical` para la UI.
- Criterios: los de F5 más un p95 en vivo ≤ 60 ms en modo Max, 0 `hard_gaps` en 60 s y CTest sin regresiones.
- `df.dll` (16,7 MB) va en `dist_standalone`.

#### Revisión de R39 y F5.1 (01/12/2026)

**Verificación independiente:**
- `--f5-thread` sale con código 0: R37 con 0 clics, R38 con 42,92 ms, sin carga 0 % y con carga N−1 0 %, a 4 núcleos 1,93 %.
- R39: `pausa_max` = −90,3 dBFS frente a −150,6 del modo estándar, con `max_vs_sin_gate` = 100 %. `voz_ret_max` da 75,1 % en absoluto, porque DFN3 elimina ventanas de ruido que el umbral de −32 dBFS contaba como "activas". Es la limitación de la métrica, no del gate.
- **CTest: 8/9 en la corrida completa.** `audiohd_mic_engine` falló, y en bucle falla 1 de cada 6–15 corridas con **SIGSEGV** en el caso "Control de marca baja no sobrecorrige ante llegadas en rafaga" (`tests/mic_engine_tests.cpp:374`). Ver R43.

**R39: aprobado.** El gate cierra en modo Max (−90 dBFS en las pausas, inaudible) y no corta más voz que DFN3 sin gate. El VAD usa el LSNR de DFN3, mapeado como `(lsnr + 5) / 15`, o la probabilidad de RNNoise retrasada cuando hay respaldo.

**F5.1: integrado, pero no aprobado todavía.** Mi prueba en vivo, con la app del usuario, el JBL y `CABLE Input`, partió del modo estándar (p50 de 25,5 ms, p95 de 30,3 ms, 0 underruns):

| Momento | p50 | p95 | Underruns | Respaldos |
|---|---|---|---|---|
| 3 s después de activar Max por primera vez | 28,1 | **108,4** | **1** | 42 |
| 3 s después de volver a estándar | 65,5 | 107,3 | 1 | 42 |
| 60 s en Max | 47,4 | 79,4 | 1 | 42 |
| 30 s después en estándar | 44,7 | 74,9 | 1 | 42 |
| Unos 2 min después en estándar | 31,1 | 64,2 | 1 | 42 |

Sin respaldos después del arranque y 0 `hard_gaps`. La memoria del motor quedó en 32 MB.

**Hallazgos (prioridad alta, antes de conectar la UI):**
- **R40: la primera activación del modo Max causa un underrun.** `DfnMaxProcessor` se construye **dentro del hilo de audio del micrófono** (`wasapi.cpp:597-598`):
  - Ahí corren `LoadLibraryW` de `df.dll` (16,7 MB), las comprobaciones de archivos, una segunda `MicPipeline` (con la inicialización de AGC2) y la creación del hilo.
  - Resultado: 1 underrun y un p95 de 108 ms. La reserva adaptativa crece después del underrun, y la latencia del micrófono **queda entre 5 y 20 ms más alta durante minutos, incluso en modo estándar**.
  - Corrección: construir y precalentar `DfnMaxProcessor` en el hilo de control o de IPC. Cuando esté listo (`isDfnReady()`), se entrega al hilo de audio con un puntero atómico. Mientras carga, `get_state` reporta `mic_clean_mode = "loading"`.
  - Criterio: 5 conmutaciones estándar → Max → estándar en vivo, con **0 underruns** y p50 en estándar de vuelta a ±2 ms del valor inicial en ≤ 10 s.
- **R41: fallas silenciosas y conmutación brusca.**
  - a) Si faltan `df.dll` o el modelo, o falla `df_create`, el proceso queda en respaldo permanente y el motor **informa "max"**. Corrección: `set_param` responde `ok:false` con "No se pudo cargar la limpieza máxima" y el modo queda en `standard`.
  - b) Al volver a Max después de un rato en estándar, la línea de retardo de RNNoise, el anillo de VAD y `readyRing_` conservan audio antiguo. Corrección: reiniciarlos al reactivar.
  - c) El cambio de modo salta 20 ms de retardo y reinicia el estado de AGC2. Corrección: un fundido de salida y de entrada de 10 ms en cada conmutación.
  - Prueba en el banco: conmutar 20 veces con voz y detectar 0 clics.
- **R42: la latencia por modo tiene que poder medirse.** El histograma de `engine_p95_ms` mezcla los modos y tarda minutos en olvidar un pico. Corrección: reiniciar el histograma de latencia del micrófono al cambiar de modo y exponer `mic_dfn_cpu_pct` (ciclos del hilo de DFN3 con `QueryThreadCycleTime`). Así el criterio "p95 en vivo ≤ 60 ms en Max" se verifica con 60 s limpios en ese modo. Las medidas de CPU del proceso fueron ruidosas (1,5–6,6 %) y no sirven como evidencia.
- **R43: el SIGSEGV intermitente en `audiohd_mic_engine` ya existía** (el archivo de prueba y `render_fifo.hpp` son del 28-29/11). Es una prueba de un solo hilo y determinista, pero falla al azar.
  - `RenderFifo<2>` vive en la pila: unos 128 KB de `data_` más unos 131 KB de `SincTable`. Otra prueba (línea 296) ya lo había pasado a `make_unique`.
  - Corrección: pasarlo al heap en las pruebas (líneas 208, 375 y 419). Si sigue fallando, correr con `/fsanitize=address` y revisar `RenderFifo::next` cuando hay subdesbordamiento (`next()` se llama sin `canRender`).
  - Criterio: 100 corridas seguidas sin fallo.

**Siguiente entrega (Codex):** R40, R41, R42 y R43, y repetir la prueba en vivo con conmutaciones. **La UI (U1) puede empezar en paralelo**, porque no toca el motor, cuando el usuario confirme el nombre visible.

### F5 — Calidad "monstruo"
- DeepFilterNet3 (modo Max), Spatial HRTF (Steam Audio o libmysofa), Huella de ruido, De-esser.
- **Aceptación:** [ ] CPU en modo Max ≤ 5 % de un núcleo; [ ] prueba ciega ABX de 10 intentos donde el usuario distingue Max frente a RNNoise.

### F6 — Independencia de Voicemeeter (riesgo alto)
- Driver de dispositivos virtuales propio (`Audio_HD_Driver`, basado en SysVAD). Requiere firma.
- Solo empezar cuando F1–F4 estén estables.

---

## 8. Principios de UI anti-fatiga (para después de F4)

1. **Una pantalla, tres franjas**: Juego, Micro y Salida. Nada de páginas anidadas.
2. **Macros primero**: 2–3 controles grandes por franja ("Pasos", "Limpieza", "Radio"). Lo avanzado va en un cajón plegable.
3. **Quietud visual**: sin fondos animados, sin gradientes en movimiento, sin glow. Medidores a 30 fps como máximo y pausables. **La UI quieta no cansa.**
4. **Un solo color de acento** sobre neutros oscuros. El color solo indica estado (activo, bypass, recorte).
5. **A/B honesto siempre visible**, con el volumen compensado, para que el usuario confíe en el efecto.
6. **Costo cero estando cerrada**: la bandeja del sistema es el estado normal.

### 8.1 Propuesta: interfaz v2 (30/11/2026)

**Diagnóstico de la UI actual:**
- 6 pestañas: Señal, Trazado, Nivel, Micrófono, Ajustes y Rutas. Lo esencial (rutas, preset, pasos y bypass) está en la última, y las primeras están dedicadas a visualización: espectro, "volumétrico 3D" y medidores tipo X-Touch.
- Dos acentos (naranja `#FF9868` y menta `#77DCC1`) y 8 animaciones o efectos.
- `MainWindow.xaml.cs` tiene 3109 líneas, mezcla la ruta nativa con la herencia de Equalizer APO y del DSP de micrófono en C#, y usa la marca de trabajo "SONDA / MK I".
- Funciona, pero cansa y no responde rápido a la pregunta del usuario: "¿está todo bien y cómo suena?".

**Objetivo:** una ventana que conteste en 2 segundos "¿funciona?" y en 10 segundos "¿cómo lo ajusto?". Que un usuario nuevo quede configurado desde cero en ≤ 3 minutos, y que la app pase la mayor parte del tiempo en la bandeja.

**Estructura: una pantalla, tres franjas.**

```
┌──────────────────────────────────────────────────────────────────────┐
│ ● Todo bien · Juego 9 ms · Micro 31 ms        [Competitivo ▾]  [A|B] │  barra de estado
├──────────────────────┬───────────────────────┬───────────────────────┤
│ JUEGO                │ MICRÓFONO             │ SALIDA                │
│ lo que oyes          │ lo que oyen de ti     │ tus audífonos         │
│                      │                       │                       │
│ Pasos     ━━━━●━━ 50 │ Limpieza  (Estándar | │ Volumen   ━━━━━●━━    │
│ Volumen   ━━━●━━━ 0dB│            Máxima)    │ ▮▮▮▮▮▮▯▯▯  −12 dB     │
│ Envolvente  [ off ]  │ Sensibilidad ━━●━━━━  │ HyperX Cloud Stinger  │
│  (requiere 7.1)      │ Volumen   ━━━●━━━ 0dB │  ● conectado          │
│ ▮▮▮▮▮▯▯▯ nivel       │ ▮▮▮▮▯▯▯ voz  ▮▮ ruido │                       │
│ [Bypass]             │ [Silenciar] [Bypass]  │                       │
│ ▸ Avanzado           │ ▸ Avanzado            │ ▸ Conexiones          │
└──────────────────────┴───────────────────────┴───────────────────────┘
```

- **Barra de estado:** un punto con una frase (verde "Todo bien", ámbar "Revisa: …" o rojo "El motor no responde [Reiniciar]"), las latencias medidas, el preset y el **A/B global** con sonoridad compensada (principio 5). No hay más avisos sueltos: los banners actuales (motor ajeno, motor colgado y cable inválido) se convierten en estados de esta barra.
- **Juego:**
  - Pasos (`game_footsteps`) y Volumen (`game_trim_db`).
  - Envolvente (F5): desactivado, con un texto honesto si `CABLE-A` no está en 8 canales.
  - Un solo medidor y Bypass.
  - Avanzado: modo de latencia y presets personalizados.
- **Micrófono:**
  - Limpieza con dos posiciones: Estándar (RNNoise) y Máxima (DFN3, con "+20 ms · más CPU", y en CPUs de 4 núcleos o menos el aviso de FPS).
  - Sensibilidad (`mic_threshold_db`), Volumen (`mic_trim_db`) y Silenciar.
  - Medidor de voz y de ruido eliminado.
  - Avanzado: hold del gate y dispositivos.
- **Salida:**
  - Volumen y nivel con aviso de recorte.
  - El dispositivo de audífonos y su estado.
  - **Conexiones**: el panel actual de Rutas como cajón, con los dispositivos de las dos rutas e Iniciar/Detener.
- **Asistente de primera vez:** detecta y muestra (solo lectura) la salida y la entrada predeterminadas de Windows, explica la configuración (salida = `CABLE-A Input`; en Discord, entrada = `CABLE Output`) y ofrece un botón que abre la configuración de sonido de Windows. **Nunca cambia ajustes del sistema por su cuenta.** Se puede repetir desde Conexiones.
- **Bandeja del sistema:**
  - Cerrar la ventana la oculta y el motor sigue.
  - El menú tiene Abrir, A/B, Preset, Limpieza Máxima, Silenciar micrófono y Salir.
  - "Iniciar con Windows" está apagado por defecto y es una casilla explícita.
- **Estilo visual:**
  - Fondo neutro oscuro (se conservan `BgMain`, `BgCard`, …) y **un solo acento** (`#FF9868`), solo para "activo".
  - Los colores de estado son menta (bien), ámbar (aviso) y rojo (recorte o error), y aparecen solo en puntos y medidores.
  - Sin animaciones, brillos ni gradientes en movimiento. Medidores a ≤ 30 fps, detenidos con la ventana oculta o minimizada.
  - Mínimo de 960 × 600, legible del 100 % al 200 % de DPI y navegable con teclado.
- **Lo heredado, para decidir:**
  - El espectro y las visualizaciones pasan a una ventana opcional "Analizador".
  - La exportación a Equalizer APO pasa a Avanzado (como herramienta, no como ruta principal).
  - El DSP de micrófono en C# se retira (ya lo hace el motor).
  - El **detector de juegos se conserva** como "perfil automático por juego".

**Fases (una entrega de Codex cada una):**

| Fase | Contenido | Aceptación |
|---|---|---|
| **U1** | Ventana nueva con la barra de estado y las tres franjas, conectadas a los parámetros ya existentes del motor (caché de `get_state` y `Task.Run`). La UI antigua queda accesible como "Vista clásica" mientras dure la transición. Se separan `UserControl` por franja (`GameStrip`, `MicStrip`, `OutputStrip`, `StatusBar`) y un `EngineStateService` con la caché del vigilante. | `--ui-test` y `--ipc-test` pasan; 0 llamadas al pipe en el hilo de UI; `maxUiLag` ≤ 100 ms; CPU de la UI visible ≤ 1 % de un núcleo y **0 % oculta** (medidores detenidos); arranque hasta una ventana usable ≤ 1,5 s. |
| **U2** | El cajón Conexiones (rutas actuales), el asistente de primera vez y los errores en lenguaje humano dentro de la barra de estado. | Desde una configuración borrada, el asistente lleva a las dos rutas en verde; ningún ajuste de Windows cambia sin un clic del usuario; los mensajes del motor se traducen (tabla de `last_error` → texto). |
| **U3** | Bandeja del sistema, menú, "Iniciar con Windows" opcional y un atajo global para Silenciar micrófono (configurable, desactivado por defecto). | Al cerrar la ventana, el motor sigue y la UI oculta cuesta 0 % de CPU; la memoria de la UI en la bandeja es ≤ 80 MB; el menú funciona con el motor colgado (estado en la barra). |
| **U4** | Ventana "Analizador" opcional con las visualizaciones actuales, Equalizer APO en Avanzado y perfil automático por juego. Retiro de la vista clásica y del DSP de micrófono en C#. | Pestañas antiguas eliminadas, `MainWindow.xaml.cs` ≤ 800 líneas, sin regresiones en `--ui-test`; tamaño de `Audio_HD.exe` reportado antes y después. |
| **U5** | Interruptores de F5 (Limpieza Máxima y Envolvente) conectados cuando F5.1 y la HRTF estén integradas. | Los criterios de F5; A/B con `delta_ab` ±0,5 LU visible en la barra. |

**Prueba con el usuario al cerrar U2 y U4:**
1. Configurar desde cero sin ayuda en ≤ 3 minutos.
2. Contestar "¿está funcionando el micrófono?" en ≤ 5 s mirando la ventana.
3. Una sesión de juego de 1 hora con la ventana abierta en un segundo monitor, sin molestias visuales.

**Pendiente de decisión del usuario antes de U1:** el nombre visible del producto (hoy "SONDA / MK I" en la UI y "Audio HD" en los archivos) y el destino de la exportación a Equalizer APO (se recomienda Avanzado).

---

## 9. Licencias de terceros (todas compatibles con distribución comercial)

| Librería | Licencia | Uso | Tamaño en `dist_standalone` |
|---|---|---|---|
| RNNoise | BSD-3 | Supresión de ruido estándar | Estático en `AudioHD.Engine.exe` |
| webrtc-audio-processing | BSD-3 | AEC3, AGC2 | `webrtc-audio-processing-3-1.dll` (~0,9 MB) |
| DeepFilterNet (`libDF` + `tract`) | MIT / Apache-2.0 | Supresión de ruido "Max" (DFN3) | `df.dll` (16,72 MB con modelo embebido) / modelo LL 36,36 MB |
| ONNX Runtime (alternativa a evaluar si hiciera falta) | MIT | Inferencia alternativa de DeepFilterNet | No incluido en `--f5-proto` |
| Steam Audio (`phonon.dll`) | Apache-2.0 | HRTF / `IPLVirtualSurroundEffect` 7.1 | `phonon.dll` (52,95 MB) |
| libmysofa | BSD-3 | Carga de HRTF SOFA (descartada frente a Steam Audio) | — |
| dr_wav | Dominio público / MIT-0 | E/S de WAV en CLI, banco y pruebas | Header-only |
| doctest | MIT | Pruebas | Header-only |

**Ingeniería inversa:** los efectos de REA y JBL se recrean **midiendo su comportamiento** (respuesta en frecuencia, curvas, tiempos) y aplicando teoría estándar. **No se descompilan binarios.**
