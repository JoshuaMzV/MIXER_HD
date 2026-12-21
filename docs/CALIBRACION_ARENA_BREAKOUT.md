# 🎯 Guía de Calibración de Audio para Arena Breakout: Infinite

Esta guía explica en detalle cómo configurar tanto el juego como **Audio_HD** para obtener el máximo rendimiento auditivo y ventaja posicional.

---

## 1. Configuración Dentro de Arena Breakout: Infinite

Para que el algoritmo de Audio_HD funcione con máxima precisión, el juego debe entregar el audio más limpio y dinámico posible:

1. Ve a **Ajustes > Sonido**:
   - **Volumen Principal (Master Volume):** 100%
   - **Efectos de Sonido (SFX Volume):** 100%
   - **Volumen de Música:** 0% (Desactivar completamente para no contaminar)
   - **Volumen de Interfaz (UI):** 30% - 40%
   - **Modo de Auriculares / Espacial:** Activado (Stereo o Binaural)
   - **Ajustes de Rango Dinámico (si aplica):** Alto / Completo (Audio_HD se encargará de comprimir los picos).

---

## 2. Los 4 Pilares del Perfil Arena Breakout en Audio_HD

### 👟 1. Footsteps Boost (Realce de Pasos)
- **Frecuencia Clave:** 2800 Hz (+5.0 dB, Q=2.0)
- **Efecto:** Hace que las pisadas sobre madera, hierba y concreto destaquen inmediatamente sobre el ruido de fondo.

### 💥 2. Gunshot Limiter (Atenuador de Disparos)
- **Ajuste del Compresor:**
  - **Threshold:** -18.0 dB
  - **Ratio:** 4.5:1
  - **Attack:** 2.0 ms
  - **Release:** 90 ms
  - **Makeup Gain:** +3.5 dB
- **Efecto:** Cuando alguien dispara a tu lado, el compresor actúa en 2 milisegundos bajando el volumen de las balas a un nivel tolerable. En cuanto cesa el disparo, el volumen vuelve al nivel alto en 90 milisegundos para que escuches si el enemigo corre o recarga.

### 🧹 3. Bass De-Mud (Limpieza de Graves)
- **Filtro:** High-Pass a 40 Hz + Dip en 400 Hz (-3.0 dB)
- **Efecto:** Elimina el sonido "hueco" o retumbante de los interiores de edificios y mapas cerrados (como Granja, Valle o Armería).

### 🎯 4. Clarity 3D (Claridad Espacial)
- **Frecuencia:** 1000 Hz (+1.5 dB) y 4000 Hz (+3.5 dB)
- **Efecto:** Acentúa sonidos de equipamiento: sacar seguro de granada, cambio de modo de disparo, curación y pasos agudos.
