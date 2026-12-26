# Stream Station — Plugins para Redragon StreamCraft SS-550

Colección de plugins nativos en C# (`.NET Framework 4.x`, sin dependencias externas) diseñados para **Redragon StreamCraft SS-550** y **MiraBox Stream Station** en Windows 10/11.

---

## Paquetes incluidos (4 carpetas organizadas)

Los 19 plugins están agrupados en **4 paquetes** para mantener limpia la barra lateral de Stream Station (listos en [`dist/`](./dist/)):

### 1. PC y Rendimiento (`com.streamcraft.pc.sdPlugin`)
| Plugin | Descripción | Requisitos | Guía |
|---|---|---|---|
| **FPS Counter** | FPS en tiempo real, frametime (`ms`), min/max de sesión y filtro de apps ignoradas | RivaTuner (RTSS) | [Ver README](./fps-counter-plugin/README.md) |
| **Monitor PC (CPU / GPU / RAM)** | 3 botones: `CPU (% + °C)`, `GPU (% + °C)` y `RAM (% + GB)` con barra de uso | MSI Afterburner (para °C/GPU) | [Ver README](./hw-monitor-plugin/README.md) |
| **Discos (C: D: E:)** | Porcentaje libre/usado y barra de tus 3 particiones en 1 solo botón | Windows | [Ver README](./disk-monitor-plugin/README.md) |

### 2. Gaming y Multimedia (`com.streamcraft.gaming.sdPlugin`)
| Plugin | Descripción | Requisitos | Guía |
|---|---|---|---|
| **Juego Activo (PC / PS5)** | Botón dividido o separado para Steam/PC (con icono del `.exe`) y PS5 (vía red local DHCP + PSN GraphQL con carátula) | Steam / RTSS / Token NPSSO (opcional) | [Ver README](./game-status-plugin/README.md) |
| **Descargas de Steam** | Progreso en vivo (`%`, `GB / GB`, velocidad en `Mbps` y barra) | Steam | [Ver README](./steam-dl-plugin/README.md) |
| **Now Playing** | Muestra canción/video actual (Spotify, YouTube, etc.) con carátula y Play/Pausa | Windows 10/11 | [Ver README](./now-playing-plugin/README.md) |
| **Cambio de Audio** | Alterna con 1 toque entre dos salidas de audio (ej. `Voicemeeter` ↔ `Parlantes`) | Windows 10/11 | [Ver README](./audio-switch-plugin/README.md) |

### 3. Batería y Teléfono (`com.streamcraft.battery.sdPlugin`)
| Plugin | Descripción | Requisitos | Guía |
|---|---|---|---|
| **INZONE Buds Batería** | Botón dividido en 3 (`L`, `R` arriba y `CAJA` abajo) leyendo directo el dongle USB | Sony INZONE Buds (`054C:0EC2`) | [Ver README](./inzone-battery-plugin/README.md) |
| **Batería Bluetooth y Teléfono** | Batería de mandos Sony (`DualSense PS5` / `DualShock 4` BT/USB), Bluetooth Windows y batería del teléfono | Enlace Móvil (para teléfono) | [Ver README](./bt-battery-plugin/README.md) |
| **Notificaciones Teléfono** | Vista 2×2 (`WSP`, `IG`, `TT`, `OTROS`) + icono oficial al frente cuando llega un mensaje | Enlace Móvil (Phone Link) | [Ver README](./phone-notifs-plugin/README.md) |

### 4. Utilidades y Casa (`com.streamcraft.utils.sdPlugin`)
| Plugin | Descripción | Requisitos | Guía |
|---|---|---|---|
| **Luces (Alexa / Webhook)** | Enciende/apaga luces vía Webhook (`Virtual Smart Home` / `Voice Monkey` / etc.) | URL Webhook | [Ver README](./lights-plugin/README.md) |
| **Clima en Vivo** | Temperatura actual, icono y mínima/máxima del día (Open-Meteo, sin API key) | Internet | [Ver README](./weather-plugin/README.md) |
| **Uptime y Reloj del PC** | Fecha, hora actual (con toggle de segundos) y tiempo encendido del PC | Windows | [Ver README](./uptime-plugin/README.md) |
| **Temporizador Rápido** | Cuenta regresiva configurable en minutos con alerta sonora al terminar | Windows | [Ver README](./timer-plugin/README.md) |
| **Fijar Ventana (Always on Top)** | Fija o suelta la ventana activa siempre encima de las demás (`PIN ON / OFF`) | Windows | [Ver README](./always-on-top-plugin/README.md) |
| **Apagar Monitores** | Apaga las pantallas al instante sin suspender el PC | Windows | [Ver README](./screen-off-plugin/README.md) |
| **Recorte de Pantalla** | Abre el recorte de Windows (`Win + Shift + S`) con 1 toque | Windows 10/11 | [Ver README](./snip-plugin/README.md) |
| **Papelera de Reciclaje** | Muestra espacio ocupado y permite vaciar con doble toque | Windows | [Ver README](./recycle-bin-plugin/README.md) |
| **Kill App (Emergencia)** | Cierra a la fuerza la app/juego congelado en primer plano con doble toque | Windows | [Ver README](./kill-app-plugin/README.md) |
| **Reiniciar Stream Station** | Cierra y vuelve a abrir Stream Station con 1 toque | Stream Station | [Ver README](./restart-ss-plugin/README.md) |

---

## Instalación rápida (Método 1 — Plug & Play)

1. Descarga el `.zip` del paquete que quieras desde la carpeta [`dist/`](./dist/) (o desde **Releases**).
2. Descomprime la carpeta `.sdPlugin` dentro de:
   ```text
   %APPDATA%\HotSpot\StreamDock\plugins\
   ```
   *(Ejemplo: `%APPDATA%\HotSpot\StreamDock\plugins\com.streamcraft.pc.sdPlugin`)*
3. Cierra por completo **Stream Station** desde la bandeja del sistema y ábrelo de nuevo.
4. Arrastra las acciones desde la barra lateral derecha a los botones de tu **SS-550**.

---

## Compilar desde el código fuente (Método 2)

No necesitas instalar Visual Studio ni SDKs pesados: Windows 10/11 ya incluye el compilador de C# (`csc.exe`).
Ejecuta en PowerShell desde la raíz del repositorio:

```powershell
powershell -ExecutionPolicy Bypass -File .\build-all.ps1
```

Esto compilará todos los ejecutables, generará los 4 paquetes `.sdPlugin` en `dist/` y los comprimirá en `.zip` listos para instalar.

---

## Créditos / Contributors

* **[@TheCrasher21](https://github.com/TheCrasher21)** — Idea, pruebas en hardware real (Redragon StreamCraft SS-550) y dirección del proyecto.
* **Antigravity (Google DeepMind)** — Desarrollo asistido por IA (código C#, integración HID/API, empaquetado y documentación).

