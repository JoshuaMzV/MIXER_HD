# Cable virtual SONDA

Prototipo x64 para Windows 11 basado en [SysVAD de Microsoft](https://github.com/microsoft/Windows-driver-samples/tree/d49bb7d72f3651952b2b6e4ad28d14fe2247eb69/audio/sysvad). El generador conserva la licencia del ejemplo junto a los archivos que prepara.

SONDA aplica el EQ y la reducción entre frases en el proceso de la aplicación. Envía esa señal por WASAPI a **SONDA Cable In**. El controlador entrega PCM a 48 kHz a **SONDA Microphone**, con un búfer por adaptador de 2048 muestras mono. Entrega silencio cuando no hay señal disponible.

## Compilación

Ejecuta `Build-Driver.ps1` con Visual Studio 2026 y Python disponibles. El script prepara el ejemplo y los paquetes oficiales de SDK y WDK en una carpeta de compilación local. Genera el binario y el manifiesto sin instalar el dispositivo. La aplicación WPF se compila por separado.

## Validación pendiente

El paquete de desarrollo requiere una firma aceptada por el equipo de prueba. Una vez cargado en un entorno de pruebas, hay que verificar la enumeración, la captura en Discord, el silencio al detener SONDA y la latencia y CPU con la ventana minimizada.
