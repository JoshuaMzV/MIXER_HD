# AudioHD Engine · F1–F2

Motor DSP en C++20 con herramientas offline y host de micrófono para Windows. La librería estática, la DLL de ABI C, la CLI y las pruebas usan la misma cadena. La ABI está documentada en [audiohd_dsp.h](capi/audiohd_dsp.h).

## Compilar y verificar

Desde una consola **x64 Native Tools** de Visual Studio, con CMake, Ninja y Python 3 disponibles:

~~~bat
chcp 65001
cmake -S Audio_HD_Engine -B Audio_HD_Engine/build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build Audio_HD_Engine/build
ctest --test-dir Audio_HD_Engine/build --output-on-failure -V
Audio_HD_Engine\build\audiohd_bench.exe --sse2
~~~

La compilación usa MSVC x64 con optimización /O2. El detector de pico AVX2 se compila en su propia unidad con /arch:AVX2 y se activa solo si CPU y sistema operativo lo admiten. El comando chcp sincroniza la codificación de MSVC y Ninja en instalaciones localizadas. Si CMake no detecta Python, añade **-DPython3_EXECUTABLE=RUTA_A_PYTHON.EXE** para registrar la prueba WAV. Para una compilación exclusivamente SSE2, añade **-DAUDIOHD_ENABLE_AVX2=OFF** en otro directorio de compilación. El benchmark fija el hilo a la última CPU lógica permitida, calienta un segundo y publica la mejor de siete rondas y su mediana. GameChain exige 100× con bloques de 256 muestras. Con el host F2 habilitado, **audiohd_bench --mic** mide la cadena completa de micrófono en bloques de 480 muestras a 48 kHz y exige 40×.

## Procesar un WAV

~~~bat
Audio_HD_Engine\build\audiohd_cli.exe entrada.wav procesado.wav --preset competitive-fps
Audio_HD_Engine\build\audiohd_cli.exe entrada.wav referencia.wav --bypass
~~~

La CLI acepta WAV mono o estéreo de 8 a 192 kHz y escribe WAV IEEE float de 32 bits al mismo muestreo y duración. Compensa el retardo offline del gate y del limitador. Para archivos cortos rellena el final con el silencio necesario para recuperar todas las muestras de entrada. La CLI compensa la latencia también con el bypass. En la ABI, el bypass estable conserva las muestras float con el mismo retardo que el camino procesado y usa un fundido de 15 ms al conmutar.

Los presets de referencia están en [reference.json](presets/reference.json), con su [esquema de versión 1](presets/schema-v1.json). La CLI acepta tanto el identificador como el nombre visible.

## Decisiones de implementación

- Los crossovers LR4 se alinean con un filtro pasa-todo en la rama grave. Así, la suma plana de cada divisor se conserva al encadenar tres bandas.
- El limitador mide una cota para cada fase del FIR de BS.1770 y usa lookahead para respetarla incluso cuando la ganancia cambia entre muestras. La rampa de ataque reserva 11 muestras del lookahead para cubrir el soporte del FIR. Esa cota puede aplicar algo más de reducción que el pico interpolado medido.
- El medidor implementa ponderación K, niveles de corto plazo de tres segundos y compuertas integrada absoluta y relativa. El umbral relativo usa una resolución de 0,1 LU para mantener memoria fija.
- El benchmark usa Competitive FPS con 10 bandas, EQ dinámica, compresión multibanda, transitorios, limitador y ajuste de loudness.
- El host de micrófono WASAPI se compila por separado. La integración con la UI por IPC pertenece a F4.

## Dependencias incluidas

- [doctest 2.4.12](https://github.com/doctest/doctest/tree/v2.4.12), MIT. Pruebas unitarias.
- [dr_wav 0.14.2](https://github.com/mackron/dr_libs/tree/wav-0.14.2), dominio público o MIT-0. E/S de WAV offline.
- [nlohmann/json 3.12.0](https://github.com/nlohmann/json/tree/v3.12.0), MIT. Lectura de presets fuera del hilo DSP.

Referencias de implementación. [RBJ Audio EQ Cookbook](https://www.w3.org/TR/audio-eq-cookbook/) y [recomendación ITU-R BS.1770](https://www.itu.int/rec/R-REC-BS.1770/en).

## Host de micrófono F2

Desde PowerShell 7 para x64 configurado con MSVC:

~~~powershell
pwsh -File Audio_HD_Engine/engine/Prepare-F2.ps1
chcp 65001
cmake -S Audio_HD_Engine -B Audio_HD_Engine/build-f2 -G Ninja -DCMAKE_BUILD_TYPE=Release -DAUDIOHD_BUILD_ENGINE=ON
cmake --build Audio_HD_Engine/build-f2
ctest --test-dir Audio_HD_Engine/build-f2 --output-on-failure
~~~

CMake verifica por SHA-256 y descarga las versiones fijadas con FetchContent. Si prefieres descargar los archivos antes de compilar, ejecuta **Prepare-F2.ps1** para llenar **third_party/cache**. El motor usa el modelo ligero oficial de [RNNoise 0.2](https://github.com/xiph/rnnoise/tree/v0.2) con selección de SSE4.1 y AVX2 de Xiph, y enlaza [WebRTC APM m155.8059.4.0](https://github.com/Sqhh99/webrtc-audio-processing/releases/tag/m155.8059.4.0). AEC3 queda desactivado. Las licencias están en las dependencias extraídas.

La cadena limpia la señal con RNNoise antes de AGC2 y aplica la compuerta antes del ecualizador. La compuerta sostiene la voz 250 ms y atenúa gradualmente hasta −40 dB con una constante de tiempo de 200 ms. **--gate-hold-ms N** ajusta el sostenimiento de 0 a 1000 ms en la ruta y el render WAV. El DSP completo añade 23 ms con RNNoise 0.2 (20 ms de RNNoise, 2 ms de la compuerta y 1 ms del limitador). El host solicita el periodo mínimo de render que anuncia el cable y procesa diez bloques de silencio antes de iniciar WASAPI.

~~~powershell
Audio_HD_Engine/build-f2/AudioHD.Engine.exe --list
Audio_HD_Engine/build-f2/AudioHD.Engine.exe --run --input 'JBL Quantum Stream' --output 'CABLE Input'
~~~

La aplicación acepta una coincidencia única de nombre o el ID listado. En Discord, selecciona **CABLE Output** como entrada. La ruta usa WASAPI compartido por eventos, MMCSS **Pro Audio** y un trabajador DSP. Las colas SPSC transportan los bloques y cambios de trim y puerta. Solo el trabajador llama a APM; el hilo de transporte nunca espera a APM. El ejecutable requiere la DLL de APM junto a él.

### Verificación de ruido, latencia y estabilidad

- **Voz, ventilador y teclado.** Configura CMake con **-DAUDIOHD_VOICE_FIXTURE=RUTA_A_VOZ_LIMPIA.WAV** y con Python 3, NumPy y Pillow disponibles. CTest agrega la prueba **audiohd_mic_noise_fixture**. Genera **entrada.wav**, **salida.wav** y un espectrograma en **mic-fixture** dentro de la compilación. La prueba mide la caída RMS en silencios y la conservación de las ventanas de voz activa. También puedes pasar una voz limpia a **tests/mic_fixture.py --voice**. En la verificación de referencia se usó [clnsp0.wav de Microsoft MS-SNSD](https://github.com/microsoft/MS-SNSD/blob/master/clean_test/clnsp0.wav).
- **Latencia y CPU en vivo.** Ejecuta **engine/Verify-F2.ps1 -Engine RUTA_AL_EXE -InputDevice 'JBL Quantum Stream'**. Corre primero la ruta de referencia, luego la misma ruta con DSP. Reporta latencia añadida como diferencia entre los percentiles 95 y registra por separado la latencia de captura a entrega al render WASAPI. Esa cifra absoluta incluye los periodos de los dispositivos y la reserva antidesbordes. La prueba de impulso mide la contribución del DSP offline.
- **Cinco corridas con el JBL.** Añade **-F23Acceptance** y usa **CABLE Input** como salida. El verificador ejecuta una referencia y cinco corridas de 60 s. Comprueba un delta p95 de hasta 30 ms, un p99 DSP de hasta 2 ms y un máximo de hasta 5 ms. Admite una recuperación con fundido en toda la serie. El motor reporta el tiempo transcurrido y los ciclos del hilo por separado.
- **Dos horas.** Entra a una llamada real de Discord con **CABLE Output** como entrada, desactiva Krisp, la cancelación de eco y el control automático de ganancia, y añade **-SoakWithDiscord**. Para Discord en el navegador, añade también **-DiscordInBrowser** y mantén activa esa sesión. La prueba admite hasta dos underruns recuperados. Los participantes confirman al final si oyeron cortes o clics. El motor emite estadísticas y no archiva las muestras del micrófono.

El limitador de F1.2 retiene la reducción durante **20 ms** después del último pico antes de la release de **65 ms**. Es configurable al crear el limitador y no amplía su línea de retardo.

## Ruta de juego F3

`release/f2.3/Arrancar-F2.3.bat` ejecuta la versión congelada para la llamada de prueba del micrófono. La ruta de juego se compila en otro directorio con **-DAUDIOHD_BUILD_ENGINE=ON**.

Selecciona el cable de juego como salida de la aplicación en Windows. Pasa el extremo de captura del cable a **--input** y la salida de tus audífonos a **--output**. Elige un cable diferente al del micrófono. Para seleccionar con precisión, usa los ID listados por **--list**.

~~~powershell
Audio_HD_Engine/build-f3/AudioHD.Engine.exe --game --input 'Voicemeeter Output' --output 'HyperX' --mic-output 'CABLE Input'
~~~

Competitive FPS inicia con Loudness Match. **B** conmuta el A/B con fundido. También se puede arrancar en bypass con **--bypass**. Si el equipo se usa exclusivamente con la ruta de juego, **--game-only** permite probarla con su único cable. El motor rechaza los cables en uso por otra ruta del motor.

El informe muestra el p95 y el máximo de la latencia del motor. Se calculan con el retardo del DSP y las muestras que quedan en el FIFO después de atender cada periodo de render. **device_floor_ms** suma los periodos de captura y render, y **input_to_render_p95_ms** mide el tiempo entre la marca de captura y la entrega programada a WASAPI.

`tests/verify_game_clip.py` usa `audiohd_cli` para medir los LUFS de pasos y disparos en una grabación real. Indica los segmentos con **--pasos inicio_ms:fin_ms** y **--disparos inicio_ms:fin_ms**. El verificador mide también la diferencia de nivel entre el audio procesado y el bypass. `tests/verify_game_fps.py` compara dos capturas CSV de PresentMon del mismo recorrido con métricas 1.x (**--v1_metrics**), una con salida directa y otra con GameChain activo.
