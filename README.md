# Ampli

Amplificador y mezclador de volumen para Windows. Sube el volumen por encima del 100 %, hasta el 500 %, y controla por separado cada salida de audio y cada programa.

## Qué hace

- **Volumen principal de 0 a 500 %**, con un dial y botones rápidos.
- **Un control por programa**, también de 0 a 500 %, con silencio y medidor de nivel.
- **Un control por salida** (auriculares, altavoces, monitor…) y botón para elegir cuál se usa.
- **Limitador**: frena los picos para que lo amplificado no se rompa.
- **Modo Potente** (apagado de serie): comprime el sonido para que suene más fuerte. A cambio queda más plano y con algo de distorsión.
- Se queda junto al reloj al cerrar la ventana, y devuelve a cada programa su volumen original al salir.

## Cuánto sube de verdad

El audio digital tiene un tope. La música comercial ya viene cerca de él, así que a partir del 200-300 % apenas gana volumen. En vídeos, llamadas o juegos que se oyen flojos sí se aprovecha hasta el 500 %.

Cuidado con los oídos y los altavoces: sube poco a poco.

## Requisitos

Windows 10 versión 2004 o posterior, o Windows 11, de 64 bits. No hay que instalar nada más.

El programa no está firmado, así que Windows puede avisar al abrirlo. Si tienes activado el Control inteligente de aplicaciones (Smart App Control), lo bloqueará.

## Compilar

Usa el compilador de C# que ya trae Windows:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\compilar.ps1
```

Genera `Ampli.exe` en esta misma carpeta. Si Ampli está abierto desde ahí, ciérralo antes con `.\Ampli.exe --salir`.

## Cómo funciona

Ampli captura el sonido de cada programa amplificado con la captura por proceso de Windows (WASAPI *process loopback*), baja el original hasta hacerlo casi inaudible y reproduce la copia amplificada por la misma salida, pasando por el limitador. Un segundo proceso vigila por si Ampli se cerrara de golpe, para devolver los volúmenes a su sitio.

Los ajustes se guardan en `%APPDATA%\Ampli\ajustes.txt`.
