<!-- costwise-session:start (managed by `costwise skill` — do not edit) -->
## costwise-session
This project is connected to the **costwise** MCP server. Keep window small:
- Route large content out of context with `stash_context` / `recall`.
- Prefer narrow retrieval (`find_symbol`, `search_code`, `get_repository_summary`) over reading whole files.
- Start with `session_brief(sessions=5)`.
<!-- costwise-session:end -->

# Audio_HD (Audio HD Native)

## Qué es
Suite de audio para Windows (EQ de juegos y procesamiento de micrófono) con UI en C# y un núcleo DSP nativo en C++ validado offline.

> **Especificación vigente:** [docs/SPEC_MOTOR_V2.md](docs/SPEC_MOTOR_V2.md). Léela antes de tocar audio: define la arquitectura, los presupuestos de rendimiento y las fases F1–F6 con sus criterios de aceptación.

## Stack
- **UI / Control (actual):** C# .NET 9 + WPF + NAudio (`Audio_HD_Native/Audio_HD.csproj`). A pesar del nombre de la carpeta, **no contiene C++**.
- **Motor DSP:** C++20 + CMake en `Audio_HD_Engine/`: librería `AudioHD.Dsp`, `audiohd_dsp.dll` (C ABI), CLI, benchmarks y pruebas. El host `AudioHD.Engine.exe` se integra en F2. Ver la sección 6 de la especificación.
- **Builds:** `Compilar_Nativo.bat` = `dotnet publish` single-file self-contained → `dist_standalone/Audio_HD.exe`.
- **Legacy:** `src/` (prototipo en Python, `run.bat`). No se desarrolla más.

## Estructura clave
- `/Audio_HD_Native/` → App C# WPF: `MainWindow`, `Core/Apo` (escribe el `config.txt` de Equalizer APO), `Core/Microphone` (DSP del micro en C#, se retira en F2), `Core/Dsp` (curvas para la UI), `Core/Profiles`, `Core/Detector`.
- `/Audio_HD_Tests/` → Runner de pruebas en C# (ISO 25001).
- `/Audio_HD_Driver/` → Base para un driver virtual (SysVAD). Corresponde a la fase F6; no tocar antes.
- `/profiles/`, `/config/` → Perfiles JSON y configuración.
- `/bin/` y `/dist_standalone/` → Binarios compilados.

## Estado actual (actualizar semanalmente)
- [x] App C# WPF funcional: perfiles, detección de juegos, exportación a Equalizer APO, DSP básico del micro.
- [ ] Efectos débiles: diagnóstico en la sección 1 de la especificación (compresor de juego inexistente, gate de −18 dB, supresión de ruido primitiva).
- [x] F1: núcleo DSP C++ y banco de pruebas offline. Los siete criterios de aceptación pasaron con MSVC x64 en Release.
- [x] F1.1: R1–R5 corregidos y verificados. Pasan también las regresiones de F1.
- [x] F1.2: hold del limitador para corregir la distorsión en graves (R7). Las pruebas de F1 y F1.1 pasaron antes de iniciar F2.
- [ ] F2: host de micrófono WASAPI implementado con RNNoise y AGC2. F2.1 revisada: R8–R10, R13 y R15 hechos. R16 y R17 aprobados. F2.3 pasó sus pruebas automáticas. R18 alcanzó 52,65–62,37× en diez ejecuciones. R19–R21 pasaron cinco corridas de 60 s con el JBL y VB-CABLE, con cero underruns, delta p95 máximo de 25,7 ms y bloque DSP máximo de 1,776 ms. F2.3 aprobada en la revisión (umbral de regresión de GameChain en CTest: 85×). Quedan la escucha del usuario y la llamada real de dos horas, con el motor congelado en `Audio_HD_Engine/release/f2.3/`.
- [ ] F3: ruta nativa de juego implementada con GameChain en línea, A/B, telemetría de latencia y protección de cables. **F3.1 (R22–R26) y F3.2 (R27–R29) implementados** y validados en CTest (8/8 en 5 corridas seguidas). F3.2 aprobada en la revisión. Quedan la grabación del usuario y sus 6 capturas de FPS (ver `docs/PRUEBAS_USUARIO.md`). Cables: voz = `CABLE`, juego = `CABLE-A`, libre = `CABLE-B` (VB-CABLE A+B instalado).
- [x] **R30–R32.1** cerrados (29/11/2026):
  - Formato nativo con sinc Kaiser.
  - Búfer de captura de 100 ms (`capture_gaps` = 0).
  - Reserva por marca baja con p99 + 2 ms.
  - Ocultamiento WSOLA como red de seguridad: 0 cortes duros y ≤ 3 ocultamientos por minuto, con empalmes ≤ 2,3× p99.
  - Pendiente de escucha del usuario: `Audio_HD_Engine/tests/fixtures/r32_listen.wav`.
- [ ] **R33** implementado: percentil adaptativo de 95 a 99, expuesto en `get_state` (`reserve_percentile`, `reserve_ms`). Falta verlo bajar de 99 en una sesión larga.
- [ ] F4: IPC y UI delgada. **F4.2 quedó aprobada en la revisión en lo automatizable**: la UI lanza el motor, restaura las dos rutas y, tras `taskkill /F` de la UI, el audio sigue 60 s con 0 `hard_gaps` y 0 underruns (14,9 MB). Hay salud por ruta en `get_state`, un segundo servidor sale en 258 ms y 100 presets suman +0,02 MB. **F4.3 aprobada (29/11/2026):** INICIAR/DETENER funciona, con el parser `\u`, sin BOM, con IDs de dispositivo y con instancia única. `dist_standalone` está limpio: la app y el motor van juntos. **F4.4 aprobada (29/11/2026):** `start_route`/`stop_route` responden con el resultado real, `last_error` se limpia y la app avisa de un motor ajeno sin lanzar otro. **F4.5 aprobada en el motor (30/11/2026):** la latencia del micrófono se mide en vivo (p50 de 25,7 ms y p95 de 30,4 ms) y un inicio fallido conserva la ruta anterior. R33 se vio adaptarse de 99 a 98. **F4.6 y F4.7 aprobadas (30/11/2026):** los selectores son persistentes y hay un vigilante de 2 s. Con `taskkill /F` del motor, uno nuevo aparece en 0,8–2 s, las rutas se restauran y no sale ningún diálogo, con la ventana oculta o visible. Los menores de F4.7 están cerrados, salvo el aviso de motor colgado. **F4.8 aprobada (30/11/2026):** con el motor suspendido, la UI ya no se congela (lag ≤ 23 ms). El aviso sale en unos 6,9 s, pero falló 1 de cada 4 veces: queda R35 (menor), porque el vigilante lanza un motor nuevo en cada ciclo mientras el motor está colgado. **Banco `--f5-proto` aprobado:** Steam Audio 7.1 cuesta 0,31 % y queda aprobado para la HRTF. DFN3 (libDF) mide 30 ms de latencia, hace unas 722 asignaciones por bloque y cuesta 4,7–7,2 % de CPU, así que solo puede ir en un hilo de trabajo y no cumple el 5 %. **R35 aprobado (30/11/2026):** el aviso sale en 6,2–6,5 s, sin motores extra. Queda **R36 (menor):** el sondeo de salud todavía llama al pipe desde el hilo de UI (un bloqueo de 0,9 s en 1 de 3 corridas). Además, el umbral `mic_p95` ≤ 30 de `--ipc-test` es inestable y pasa a 35. ONNX Runtime se descarta para DFN3 (8,1–8,3 % de CPU, más lento que libDF). DFN3 mejora el SNR segmental en +8 dB, verificado, con `atten_lim` = 30 dB. **El usuario aprobó (30/11/2026)** el modo Max opcional con ≤ 8 % de un núcleo en el i9 de referencia, con un aviso en CPUs de 4 núcleos o menos. **R36 aprobado (30/11/2026): F4 cerrada en lo automatizable.** La comparación justa da +8,4 dB para DFN3 solo frente a +0,6 dB para RNNoise solo. El −2,66 dB de "cadena + DFN3" era un error de alineación: el valor real es 5,13 dB, frente a 3,60 dB de la cadena con RNNoise. `--f5-thread`, sin carga y con carga, da 0 huecos y 0 % de respaldo; a 4 núcleos, 3 % de respaldo. Quedan **R37**: el respaldo de RNNoise no está alineado en el tiempo (saltaría unos 27 ms), así que hace falta una línea de retardo, un fundido y una sola cadena posterior. Y **R38**: la latencia está calculada, no medida, y hay que probar un colchón de 1 bloque para quedar en ≤ 60 ms en vivo. **R37 y R38 aprobados (30/11/2026):** el respaldo está alineado, con 0 clics. La latencia medida en modo Max es de 42,9 ms con un colchón de 1 bloque, sin carga y con carga a 0 % de respaldo. Queda **R39 (media)**: en modo Max el gate no cierra, porque depende del VAD de RNNoise. Después viene F5.1, la integración de DFN3. **Propuesta de interfaz v2 en la sección 8.1** de la especificación: una pantalla con tres franjas, barra de estado, asistente, bandeja y fases U1–U5. Falta que el usuario decida el nombre visible y el destino de Equalizer APO. **R39 aprobado y F5.1 integrado, pero no aprobado (01/12/2026):** la primera activación del modo Max en vivo dio 1 underrun y un p95 de 108 ms, y la latencia del micrófono quedó alta varios minutos (R40: el procesador se construye en el hilo de audio). Quedan R41 (falla silenciosa si no carga, estado viejo al reactivar y conmutación brusca), R42 (latencia y CPU por modo) y R43 (SIGSEGV intermitente ya existente en `audiohd_mic_engine`, de 1 en 6 a 1 en 15 corridas). ← **siguiente paso: pruebas 6 y 7 del usuario** para cerrar F4, escuchar `tests/fixtures/f5_listen_*.wav` y Codex con R36. R34 (baja): reserva adaptativa del micrófono para un p95 ≤ 28 ms.

## Flujo de Trabajo y Tokens (3 Pasos)
1. **PASO 1 (GLM, Gratis):** Preparar contexto (`glm_prepare_context` o `glm_analyze`). Identificar qué archivos exactos se tocan antes de consultar al modelo premium.
2. **PASO 2 (Modelo Premium):** Decidir arquitectura, resolver lógica compleja o redactar diffs de alta precisión.
3. **PASO 3 (GLM / Herramientas locales, Gratis):** Aplicar cambios en disco (`glm_edit_file` / `glm_apply_snippet`) y ejecutar verificación/tests.

## Convenciones
- **Idioma:** Explicaciones y comentarios en **español**. Código, nombres de funciones y commits en **inglés**.
- **Cambios quirúrgicos:** No regenerar archivos enteros; aplicar diffs directos y limpios.
