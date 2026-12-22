# OpenFrontBase

![Espressif](https://img.shields.io/badge/espressif-%23E7352C.svg?style=for-the-badge&logo=espressif&logoColor=white)
![C++](https://img.shields.io/badge/c%2B%2B-%2300599C.svg?style=for-the-badge&logo=cplusplus&logoColor=white)
![C](https://img.shields.io/badge/c-%2300599C.svg?style=for-the-badge&logo=c&logoColor=white)
![C#](https://custom-icon-badges.demolab.com/badge/C%23-%23239120.svg?style=for-the-badge&logo=cshrp&logoColor=white)
![Arduino IDE](https://img.shields.io/badge/Arduino%20IDE-%2300979D.svg?style=for-the-badge&logo=Arduino&logoColor=white)
![FreeCAD](https://img.shields.io/badge/freecad-%23418FDE.svg?style=for-the-badge&logo=freecad&logoColor=white)
![EEZ Studio](https://img.shields.io/badge/EEZ%20Studio-%230072C6.svg?style=for-the-badge&logo=windows-terminal&logoColor=white)
![LVGL](https://img.shields.io/badge/LVGL-%23E60012.svg?style=for-the-badge&logo=lvgl&logoColor=white)

**CZ:** Open-source moderní DIY náhrada za panel Asus ROG Front Base. Dotykový telemetrický panel do dvojité 5.25" pozice PC skříně postavený na desce Waveshare ESP32-S3-Touch-LCD-4.3 (LVGL 8.4) a multiplatformním C# (.NET 10) agentovi pro Windows 11 a Linux.

**EN:** Open-source modern DIY replacement for the Asus ROG Front Base panel. A dual 5.25" bay touchscreen telemetry panel powered by Waveshare ESP32-S3-Touch-LCD-4.3 (LVGL 8.4) and a cross-platform C# (.NET 10) background agent for Windows 11 and Linux.

**Compatible with:**

![Windows](https://custom-icon-badges.demolab.com/badge/Windows-0078D6?style=for-the-badge&logo=windows11&logoColor=white)
![Linux](https://img.shields.io/badge/Linux-FCC624?style=for-the-badge&logo=linux&logoColor=black)

*Otestováno na x86_64 platformě. / Tested on x86_64 systems.*

### Specificky na / Specifically on:
- AMD Ryzen 7 5800X (Windows 11 / CachyOS)
- AMD Ryzen 5 5600H (Windows 11 / Fedora)
- AMD Phenom II X4 955 (Linux Mint 27)
- Intel Core I7 4790K (Windows 11)

## Struktura projektu / Project Structure
- `firmware/` – ESP32-S3 Arduino C++ firmware & LVGL 8.4.0 UI
- `pc-client/` – Multiplatformní C# (.NET 10) služba na pozadí / Cross-platform background agent
- `ui-design/` – Projekt pro EEZ Studio / EEZ Studio project
- `3D model/` – 3D model šasi (2x 5.25" bay) / 3D enclosure model (2x 5.25" bay)
- `docs/` – Dokumentace a specifikace protokolu / Documentation and protocol spec
- `hermes_plugin/` – Plugin pro Hermes Agent / Hermes Agent plugin

## Dokumentace a návody / Documentation & Guides
- **[Softwarový návod / Software Setup](docs/software/README.md)** – Nahrání firmwaru ESP32-S3, instalace C# (.NET 10) agenta pro Linux & Windows 11 a autostart / Flashing ESP32-S3 firmware, C# (.NET 10) agent setup for Linux & Windows 11, and autostart
- **[Elektronika a IO expander / Electronics & IO Expander](docs/electronics/README.md)** – Schéma zapojení, BOM a piny (AW9523B, tlačítka, enkodér KY-040) / Wiring diagram, BOM, and pinout (AW9523B, buttons, KY-040 encoder)
- **[Ovládání panelu / Panel Controls](docs/controls/README.md)** – Navigace dotykem, fyzickými tlačítky a rotačním enkodérem / Touch, physical button, and rotary encoder navigation
- **[CPU ventilátor na Linuxu / Linux CPU Fan Setup](docs/fan_setup/README.md)** – Zprovoznění senzorů Super I/O (`it87` / `nct6775`) / Enabling Super I/O fan monitoring (`it87` / `nct6775`)
- **[Hermes Agent Plugin](hermes_plugin/README.md)** – Integrace živého stavu AI agenta a lokálního LLM / Live AI agent & local LLM status integration

## Licence / License
- **OpenFrontBase:** [MIT License](LICENSE)
- **Third-Party Assets (Roboto Font):** [Apache License 2.0](THIRD-PARTY-LICENSES.md)
