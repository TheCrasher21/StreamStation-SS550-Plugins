# Luces (Alexa / Webhook)

![Vista previa](./images/preview.png)

Enciende y apaga tus luces desde la SS-550 usando Webhooks HTTP (compatible con Virtual Smart Home / Voice Monkey / IFTTT).

## Requisitos
* URL(s) de Webhook configuradas en las propiedades del botón.

## Instalación
1. Descarga [$(System.Collections.Hashtable.pkg)](../dist/com.streamcraft.utils.zip) desde la carpeta dist/ (o compila todo con ..\build-all.ps1).
2. Descomprime la carpeta .sdPlugin en:
   `	ext
   %APPDATA%\HotSpot\StreamDock\plugins\
   `
3. Reinicia **Stream Station** desde la bandeja del sistema.
4. Arrastra la acción a un botón de tu **SS-550**.