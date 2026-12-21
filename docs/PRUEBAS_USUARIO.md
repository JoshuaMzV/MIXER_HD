# Pruebas que hace el usuario (cierre de F2 y F3)

> Estas pruebas no se pueden automatizar: necesitan tu oído, tu juego y tus amigos.
> Todos los comandos se ejecutan en PowerShell desde `E:\Proyectos\Audio_HD`.

## Tus cables (VB-CABLE + VB-CABLE A+B)
| Uso | Se reproduce en | Se captura de |
|---|---|---|
| **Voz** (micrófono → Discord) | CABLE Input | CABLE Output |
| **Juego** (juego → audífonos) | CABLE-A Input | CABLE-A Output |
| Libre (para el futuro: chat o música) | CABLE-B Input | CABLE-B Output |

Con dos cables separados, **el micrófono y el juego funcionan a la vez**.

## Antes de empezar (ya hecho el 27/11/2026; repítelo si reinstalas los cables)
Los cables A y B se instalaron a **44.100 Hz** en el lado de captura. Con eso el motor tiene cientos de cortes por minuto (medido: 71–176 cortes en 8 s, contra 0 del cable a 48.000 Hz). Ya a 48.000 Hz: 0 cortes y latencia propia p95 de 4,2–5,2 ms. Si alguna vez vuelven a 44.100 Hz, ponlos a 48.000 Hz:
1. Pulsa Win + R, escribe `mmsys.cpl` y Enter.
2. Pestaña **Grabación** → **CABLE-A Output** → Propiedades → Opciones avanzadas → **2 canales, 24 bits, 48000 Hz** → Aceptar.
3. Repite con **CABLE-B Output**.
4. En la pestaña **Reproducción**, comprueba que **CABLE-A Input** y **CABLE-B Input** también estén a 48000 Hz.

Cierra también los programas pesados que no uses.

---

## Prueba 1 — Escuchar el micrófono procesado (5 min)
Abre y compara con audífonos:
- `Audio_HD_Engine\build-f2\mic-fixture\entrada.wav`
- `Audio_HD_Engine\build-f2\mic-fixture\salida.wav`

Fíjate en: ¿se cortan las "s", "t" o los finales de palabra? ¿Suena metálico o robótico?
**Anota:** bien / se corta / suena raro (en qué segundo).

## Prueba 2 — Llamada de 2 horas en Discord (micrófono)
1. Arranca `Audio_HD_Engine\release\f2.3\Arrancar-F2.3.bat`.
2. En Discord → Voz y video:
   - Dispositivo de entrada: **CABLE Output (VB-Audio Virtual Cable)**.
   - **Desactiva** la supresión de ruido (Krisp), la cancelación de eco y el control automático de ganancia.
3. Habla normal durante unas 2 horas (juega, platica).
4. Al terminar, pulsa Ctrl+C en la ventana del motor y **copia la línea que empieza con `RESULT`**.
5. Pregunta a tus amigos: ¿escucharon cortes, clics o la voz entrecortada?

**Anota:** la línea `RESULT` y lo que dijeron tus amigos.

---

## Prueba 3 — Grabar un clip del juego (F3)
1. El motor del micrófono puede seguir abierto (usa otro cable).
2. Windows → Sonido → Salida: elige **CABLE-A Input**, o selecciónalo como salida dentro del juego. El juego ahora suena por el cable A.
3. Arranca la ruta de juego, que graba lo que entra:
   ```powershell
   Audio_HD_Engine\build-f3\AudioHD.Engine.exe --game --input "CABLE-A Output" --output "HyperX" --mic-output "CABLE Input" --preset competitive-fps --record-input clip.wav
   ```
4. Juega 2–3 minutos. Con un cronómetro (o mirando la grabación después), anota el momento de **al menos 3 pasos** y **al menos 3 disparos**, en milisegundos, como `inicio:fin` (cada uno de 400 ms o más). Ejemplo: un paso entre 12,3 s y 12,9 s = `12300:12900`.
   - Truco: pulsa **B** para comparar con y sin efecto, y escucha si los pasos se notan más.
5. Ctrl+C para terminar. **Vuelve a poner tus audífonos como salida de Windows.**
6. Verifica:
   ```powershell
   python Audio_HD_Engine\tests\verify_game_clip.py Audio_HD_Engine\build-f3\audiohd_cli.exe clip.wav --pasos 12300:12900 --pasos ... --pasos ... --disparos ... --disparos ... --disparos ...
   ```
   Debe decir `realce_relativo` ≥ +6 dB y `delta_ab` dentro de ±0,5 LU.

## Prueba 4 — Impacto en FPS (F3)
Necesitas **PresentMon** (Intel, gratis) y abrir PowerShell **como administrador**.
Haz el **mismo recorrido** del juego 6 veces (por ejemplo, el mismo campo de tiro durante 60 s), alternando:

| Ronda | Salida de Windows | Motor | Comando |
|---|---|---|---|
| 1 | Audífonos | Apagado | `.\Audio_HD_Engine\engine\Measure-GameFps.ps1 -ProcessName TUJUEGO.exe -Condition directo -Round 1 -Seconds 60` |
| 2 | CABLE-A Input | Ruta de juego encendida | `... -Condition motor -Round 1 ...` |
| 3 | Audífonos | Apagado | `... -Condition directo -Round 2 ...` |
| 4 | CABLE-A Input | Encendida | `... -Condition motor -Round 2 ...` |
| 5 | Audífonos | Apagado | `... -Condition directo -Round 3 ...` |
| 6 | CABLE-A Input | Encendida | `... -Condition motor -Round 3 ...` |

Para encender la ruta, usa el comando de la prueba 3 sin `--record-input clip.wav`.
Al final:
```powershell
python Audio_HD_Engine\tests\verify_game_fps.py --directo captures\*directo*.csv --motor captures\*motor*.csv
```
Debe dar una caída de FPS menor a 1 %.

## Prueba 5 — Huecos del cable rellenados (2 min)
Abre con audífonos `Audio_HD_Engine\tests\fixtures\r32_listen.wav` (30 s):
- **0–10 s:** original.
- **10–20 s:** huecos de 26 ms en los segundos **12 y 17**, rellenados con silencio (así sonaba antes un corte).
- **20–30 s:** los mismos huecos en los segundos **22 y 27**, rellenados por el motor.

**Anota:** ¿oyes algo en el 22 y el 27? ¿Se nota menos que en el 12 y el 17?

> **Resultado (29/11/2026): aprobada.** El usuario oyó "un chispazo" en el 12 y el 17, y nada en el 22 y el 27 ("como si tuviera un puente").

## Prueba 6 — Panel "Rutas" de la app (10 min)
> No abras a la vez `Arrancar-F2.3.bat`: la app ya maneja el micrófono.
1. Abre **`dist_standalone\Audio_HD.exe`** (la única que debes usar desde ahora) y ve a la pestaña **06_RUTAS**.
2. **Juego:** entrada **CABLE-A Output**, salida **HyperX** → Iniciar. En Windows (o dentro del juego), elige **CABLE-A Input** como salida.
3. **Micrófono:** entrada **JBL**, salida **CABLE Input** → Iniciar.
4. Juega un rato y prueba:
   - El **Bypass**: ¿cambia el sonido?
   - Cambia el **preset**: ¿se oye algún clic al cambiarlo?
   - Mueve **Pasos**: ¿cambia el sonido?
   - ¿Se mueven los **medidores**? ¿El **indicador de salud** está en verde?
5. Cierra la ventana (se va junto al reloj): **el audio debe seguir**. Ábrela de nuevo desde ahí: deben aparecer las dos rutas activas.
6. ¿El panel te resulta claro o cansado?

**Anota:** lo que no funcionó, si hubo clics y tu opinión del panel.

## Prueba 7 — Desconectar los audífonos (2 min)
1. Con la ruta de juego activa y algo sonando, **quita el receptor de los HyperX** durante 5 segundos y vuelve a ponerlo.
2. El audio debe volver solo en unos 2 segundos, sin tocar nada. El indicador puede ponerse en rojo o ámbar y luego volver a verde.

**Anota:** ¿volvió solo? ¿Cuánto tardó, más o menos?

**Al terminar**, para devolver el audio normal: en la bandeja, **"Detener motor y salir"**, y vuelve a poner tus HyperX como salida de Windows.

---

**Cuando termines**, pásale a Claude (analista) los resultados de las 7 pruebas.
