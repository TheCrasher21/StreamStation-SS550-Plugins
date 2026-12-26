# Juego Activo (PC / PS5)

![Vista previa](./images/preview.png)

Botón dividido (PC arriba / PS5 abajo) o botones separados. PC extrae el icono del .exe y PS5 detecta encendido/reposo/apagado en LAN (DHCP) + último juego y carátula vía PSN GraphQL.

## Requisitos
* Steam/PC + Token NPSSO opcional para PSN (instrucciones en el panel del botón).

## Instalación
1. Descarga [$(System.Collections.Hashtable.pkg)](../dist/com.streamcraft.gaming.zip) desde la carpeta dist/ (o compila todo con ..\build-all.ps1).
2. Descomprime la carpeta .sdPlugin en:
   `	ext
   %APPDATA%\HotSpot\StreamDock\plugins\
   `
3. Reinicia **Stream Station** desde la bandeja del sistema.
4. Arrastra la acción a un botón de tu **SS-550**.