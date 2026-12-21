# Fixtures de audio para F5

## `f5_clean_voice.wav`
- **Origen:** Generado localmente con síntesis de voz del sistema operativo Windows (`System.Speech.Synthesis.SpeechSynthesizer` / SAPI5) a 48 kHz mono PCM16, utilizando exactamente el mismo texto de referencia de `Audio_HD_Engine/tests/mic_fixture.py`.
- **Licencia y redistribución:** Contenido sintético generado localmente para pruebas de regresión y calidad offline del repositorio; libre de restricciones de corpus externos o de terceros (uso interno/pruebas sin redistribución comercial).

## `f5_listen_*.wav`
- Generados automáticamente por `audiohd_bench --f5-proto` a partir de `f5_clean_voice.wav` mezclado con ruido no estacionario (ventilador + teclado mecánico + calle modulada) a `SNR = 5.0 dB` para evaluación auditiva comparativa.
