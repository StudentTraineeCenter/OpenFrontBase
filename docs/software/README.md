# Softwarový návod / Software Setup Tutorial

*(ESP32-S3 Firmware + C# .NET 10 Agent pro Linux & Windows 11 + Hermes Plugin)*

---

## 🇨🇿 Česky

Tento návod krok za krokem popisuje kompletní softwarové zprovoznění projektu **OpenFrontBase** — od nahrání firmwaru do desky **Waveshare ESP32-S3-Touch-LCD-4.3** přes spuštění multiplatformního **C# (.NET 10) agenta** na Linuxu i Windows 11 až po automatické spouštění na pozadí a volitelný plugin pro **Hermes Agent**.

---

### 1. Přehled softwarové architektury

```mermaid
flowchart LR
    PC["PC (Linux / Windows 11)"] -->|"Senzory OS (hwmon / LibreHardwareMonitor)"| AGENT["OpenFrontBase.Agent (.NET 10)"]
    HERMES["Hermes Agent Plugin (volitelné)"] -->|"HTTP POST :28888 / status.json"| AGENT
    OLLAMA["Lokální Ollama (volitelné)"] -->|"GET :11434/api/ps"| AGENT
    AGENT -->|"USB / UART 115200 baud (JSON 1×/s)"| ESP["ESP32-S3 Firmware (LVGL 8.4)"]
    ESP -->|"RGB LCD + GT911 + AW9523B"| UI["4,3″ dotykový panel + tlačítka"]
```

Software se skládá ze 3 částí:
1. **Firmware (`firmware/openfrontbase_firmware/`)** — běží na ESP32-S3, vykresluje UI (LVGL 8.4, navrženo v EEZ Studio), obsluhuje dotyk, fyzická tlačítka/enkodér a přijímá JSON telemetrii přes USB-UART (`115200 baud`).
2. **PC Agent (`pc-client/src/OpenFrontBase.Agent/`)** — služba v C# (.NET 10), která čte senzory počítače (CPU, GPU, RAM, Disk, Síť) a každou sekundu je odesílá na panel.
3. **Hermes Agent Plugin (`hermes_plugin/`, volitelné)** — posílá živý stav AI agenta a lokálního LLM na obrazovku **Agent status**.

---

### 2. Nahrání firmwaru do ESP32-S3 (Arduino IDE)

Pokud už máš firmware v desce nahraný, můžeš tuto část přeskočit rovnou na krok [3 (Linux)](#3-pc-agent-na-linuxu) nebo [4 (Windows 11)](#4-pc-agent-na-windows-11).

#### 2.1 Instalace Arduino IDE a podpory ESP32
1. Nainstaluj **Arduino IDE 2.x** z [arduino.cc](https://www.arduino.cc/en/software).
2. V **File → Preferences** (*Soubor → Předvolby*) přidej do *Additional boards manager URLs*:
   ```text
   https://espressif.github.io/arduino-esp32/package_esp32_index.json
   ```
3. Otevři **Boards Manager** (*Manažer desek*), vyhledej **`esp32`** od *Espressif Systems* a nainstaluj.

#### 2.2 Instalace potřebných knihoven
V **Library Manager** (*Manažer knihoven*) nainstaluj následující knihovny:

| Knihovna | Verze / poznámka | Účel |
| :--- | :--- | :--- |
| **ESP32_Display_Panel** | od Espressif (včetně závislostí `ESP32_IO_Expander` a `esp-lib-utils`) | Ovladač RGB displeje ST7262, dotyku GT911 a expanderu CH422G |
| **lvgl** | **8.4.x** *(pozor: ne verze 9.x!)* | Grafická knihovna pro vykreslování UI |
| **ArduinoJson** | 6.x / 7.x | Parsování JSON telemetrie ze sériové linky |

> [!IMPORTANT]
> **Konfigurace LVGL (`lv_conf.h`):** Pro správný běh LVGL 8.4 je nutné mít v adresáři Arduino knihoven (`~/Arduino/libraries/lv_conf.h` na Linuxu, `Dokumenty\Arduino\libraries\lv_conf.h` na Windows) povolenou konfiguraci podle dokumentace [Waveshare ESP32-S3-Touch-LCD-4.3](https://docs.waveshare.com/ESP32-S3-Touch-LCD-4.3) (`#if 1`, 16bit barvy RGB565 `LV_COLOR_DEPTH 16`, `LV_COLOR_16_SWAP 0`). Konfigurace samotné desky (`esp_panel_board_custom_conf.h`) už je přímo ve složce firmwaru.

#### 2.3 Nastavení desky a nahrání
1. Otevři soubor [`firmware/openfrontbase_firmware/openfrontbase_firmware.ino`](../../firmware/openfrontbase_firmware/openfrontbase_firmware.ino) v Arduino IDE.
2. Připoj desku přes USB-C port (přes čip **WCH CH343**).
3. V menu **Tools** (*Nástroje*) nastav:

| Parametr | Doporučená hodnota | Poznámka |
| :--- | :--- | :--- |
| **Board** | `ESP32S3 Dev Module` | — |
| **PSRAM** | **`OPI PSRAM`** | **Nutné** pro RGB LCD framebuffer (jinak se displej nespustí) |
| **Flash Size** | `8MB (64Mb)` *(nebo `16MB` dle revize desky)* | — |
| **Partition Scheme** | `8M with spiffs (3MB APP/1.5MB SPIFFS)` *(příp. `Huge APP`)* | Dostatek místa pro UI, fonty a tapetu |
| **USB CDC On Boot** | `Disabled` | Deska komunikuje přes UART0 / CH343 *(firmware nicméně podporuje i `Enabled`)* |
| **Port** | `/dev/ttyACM0` *(Linux)* / `COMx` *(Windows)* | Sériový port čipu CH343 |

4. Klikni na **Upload** (*Nahrát*).
5. Po nahrání otevři **Serial Monitor** (`115200 baud`). Měla by se vypsat zpráva:
   ```text
   [OpenFront] Setup dokoncen! System bezi a ceka na data...
   ```

---

### 3. PC Agent na Linuxu

#### 3.1 Instalace .NET 10 SDK
- **Arch Linux / CachyOS / Manjaro:**
  ```bash
  sudo pacman -S dotnet-sdk-10.0
  ```
- **Ubuntu / Debian / Fedora:** Nainstaluj `.NET 10 SDK` z distribučních nebo oficiálních Microsoft repozitářů (viz [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0)).

Ověření instalace:
```bash
dotnet --list-sdks
```

#### 3.2 Oprávnění pro sériový port
Aby mohl agent otevřít `/dev/ttyACM0` bez `sudo`, přidej svého uživatele do příslušné skupiny a **znovu se přihlas** (nebo restartuj PC):
- **Arch Linux / CachyOS:**
  ```bash
  sudo usermod -aG uucp $USER
  ```
- **Ubuntu / Debian / Fedora:**
  ```bash
  sudo usermod -aG dialout $USER
  ```

#### 3.3 Rychlé spuštění (test)
```bash
cd pc-client/src/OpenFrontBase.Agent
dotnet run -c Release
```
Agent automaticky vyhledá desku Waveshare na Linuxu podle USB ID čipu WCH (`VID 1a86`, `PID 55d3` / `55d4` / `7523`), odešle handshake (`hello`) a specifikace PC (`specs`) a začne každou sekundu posílat telemetrii.

> [!TIP]
> Pokud se nezobrazují otáčky ventilátoru CPU (ukazuje `0 RPM`), postupuj podle návodu [`docs/fan_setup/README.md`](../fan_setup/README.md) pro zavedení ovladače Super I/O (`it87` / `nct6775`). Pro čtení NVIDIA GPU je potřeba mít nainstalovaný ovladač s nástrojem `nvidia-smi`.

#### 3.4 Automatické spouštění na pozadí (`systemd`)
1. Zkompiluj finální binárku (např. do `~/.local/share/openfrontbase-agent`):
   ```bash
   dotnet publish pc-client/src/OpenFrontBase.Agent/OpenFrontBase.Agent.csproj -c Release -o ~/.local/share/openfrontbase-agent
   ```
2. Vytvoř uživatelskou službu `~/.config/systemd/user/openfrontbase.service`:
   ```ini
   [Unit]
   Description=OpenFrontBase Telemetry Agent
   After=network-online.target

   [Service]
   Type=simple
   WorkingDirectory=%h/.local/share/openfrontbase-agent
   ExecStart=/usr/bin/dotnet %h/.local/share/openfrontbase-agent/OpenFrontBase.Agent.dll
   Restart=always
   RestartSec=3

   [Install]
   WantedBy=default.target
   ```
3. Aktivuj a spusť službu:
   ```bash
   systemctl --user daemon-reload
   systemctl --user enable --now openfrontbase.service
   ```
4. Kontrola logů:
   ```bash
   journalctl --user -u openfrontbase.service -f
   ```

---

### 4. PC Agent na Windows 11

#### 4.1 Ovladač USB portu (WCH CH343)
1. Připoj panel přes USB k PC.
2. Otevři **Správce zařízení** (*Device Manager*) → **Porty (COM a LPT)** a ověř, že je vidět zařízení `USB-Enhanced-SERIAL CH343 (COMx)`.
3. Pokud není rozpoznáno, nainstaluj ovladač **CH343SER** od WCH (odkaz je i v dokumentaci Waveshare).

#### 4.2 Spuštění agenta (2 varianty)

**Varianta A — Přímo ze zdrojových kódů na Windows 11:**
1. Nainstaluj **.NET 10 SDK** (v PowerShellu):
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```
2. Otevři **PowerShell jako Správce** (*Run as Administrator*) a spusť:
   ```powershell
   cd pc-client\src\OpenFrontBase.Agent
   dotnet run -c Release
   ```

**Varianta B — Samostatné `.exe` bez instalace .NET na cílovém PC:**
Z kořene repozitáře (na Windows i na Linuxu) sestav self-contained balíček pro Windows:
```bash
dotnet publish pc-client/src/OpenFrontBase.Agent/OpenFrontBase.Agent.csproj -c Release -r win-x64 --self-contained true -o ./publish-win
```
Složku `publish-win` zkopíruj na Windows 11 a spusť `OpenFrontBase.Agent.exe` **jako Správce**.

#### 4.3 Důležitá upozornění pro Windows 11

> [!WARNING]
> **Práva Správce jsou nutná:** Windows verze agenta používá knihovnu `LibreHardwareMonitorLib`. Bez spuštění jako **Správce** se sice připojí k panelu, ale senzory jako teplota CPU, spotřeba a otáčky ventilátorů budou hlásit `0`.

> [!NOTE]
> - **Ovladač `PawnIO` (`LibreHardwareMonitorLib 0.9.6`):** Aktuální verze knihovny používá moderní podepsaný ovladač **PawnIO** místo staršího `WinRing0`, takže ji Windows Defender neblokuje. Pokud CPU teplota nebo ventilátory zůstávají na `0` i s právy správce, nainstaluj ovladač **PawnIO** (např. z [pawnio.eu](https://pawnio.eu/)).
> - **Více COM portů v systému:** Režim `"Port": "auto"` v [`appsettings.json`](../../pc-client/src/OpenFrontBase.Agent/appsettings.json) na Windows vybere první dostupný `COM` port. Pokud máš v PC více COM portů (např. `COM1` na desce nebo Bluetooth porty), nastav v `appsettings.json` přesný port ze Správce zařízení, např.:
>   ```json
>   "Serial": {
>     "Port": "COM5",
>     "BaudRate": 115200
>   }
>   ```

#### 4.4 Automatické spouštění po startu Windows (Plánovač úloh)
Aby se agent spouštěl automaticky s právy správce bez UAC okna:
1. Otevři **Plánovač úloh** (*Task Scheduler*) → **Vytvořit úlohu** (*Create Task*).
2. Na kartě **Obecné** zaškrtni **Spustit s nejvyššími oprávněními** (*Run with highest privileges*).
3. Na kartě **Aktivační události** (*Triggers*) přidej spuštění **Při přihlášení** (nebo *Při spuštění*).
4. Na kartě **Akce** (*Actions*) vyber program `OpenFrontBase.Agent.exe` a do pole **Spustit v (volitelné)** (*Start in*) vyplň cestu ke složce, kde leží `.exe` spolu s `appsettings.json`.

---

### 5. Volitelně: Integrace Hermes Agent & lokální LLM

Pokud používáš **Hermes Agent** (nebo lokální **Ollamu** na portu `11434`), agent v OpenFrontBase automaticky naslouchá na `http://127.0.0.1:28888/` a předává data na obrazovku **Agent status**.

Podrobný postup instalace a aktivace pluginu pro Linux i Windows najdeš v [`hermes_plugin/README.md`](../../hermes_plugin/README.md).

---

### 6. Ověření funkčnosti a řešení potíží (Troubleshooting)

| Problém | Příčina a řešení |
| :--- | :--- |
| V logu agenta běží `[DRY-RUN TX]` | Agent nenašel sériový port desky. Zkontroluj datový USB kabel, skupinu `uucp`/`dialout` (Linux) nebo ovladač CH343 / konkrétní `COMx` v `appsettings.json` (Windows). |
| Displej po 15 s sám zhasne | Normální chování úsporného režimu, pokud po sériové lince déle než 15 s nepřijdou žádná `stat` data z PC. Jakmile agent začne posílat data (nebo klikneš na panel), displej se probudí. |
| Po nahrání firmwaru je obrazovka černá nebo se restartuje | Zkontroluj v Arduino IDE volbu **PSRAM: `OPI PSRAM`** a verzi knihovny **LVGL 8.4.x** (nikoliv 9.x). |
| CPU teplota / ventilátor na Windows ukazuje `0` | Agent neběží jako **Správce**, nebo chybí nainstalovaný ovladač **PawnIO** (pro `LibreHardwareMonitorLib 0.9.6`). |
| CPU ventilátor na Linuxu ukazuje `0 RPM` | Chybí zavedený Super I/O modul (`it87` / `nct6775`) — viz [`docs/fan_setup/README.md`](../fan_setup/README.md). |

#### Navazující dokumentace
- Ovládání dotyku, tlačítek a enkodéru: [`docs/controls/README.md`](../controls/README.md)
- Hardwarové zapojení tlačítek a IO expanderu: [`docs/electronics/README.md`](../electronics/README.md)
- Zprovoznění CPU Fan na Linuxu: [`docs/fan_setup/README.md`](../fan_setup/README.md)
- Hermes Agent plugin: [`hermes_plugin/README.md`](../../hermes_plugin/README.md)

---

## 🇬🇧 English

This step-by-step guide covers the complete software setup for **OpenFrontBase** — from flashing the firmware onto the **Waveshare ESP32-S3-Touch-LCD-4.3** board, to running the cross-platform **C# (.NET 10) background agent** on both Linux and Windows 11, setting up autostart, and integrating the optional **Hermes Agent** plugin.

---

### 1. Software Architecture Overview

```mermaid
flowchart LR
    PC["PC (Linux / Windows 11)"] -->|"OS Sensors (hwmon / LibreHardwareMonitor)"| AGENT["OpenFrontBase.Agent (.NET 10)"]
    HERMES["Hermes Agent Plugin (optional)"] -->|"HTTP POST :28888 / status.json"| AGENT
    OLLAMA["Local Ollama (optional)"] -->|"GET :11434/api/ps"| AGENT
    AGENT -->|"USB / UART 115200 baud (JSON 1/s)"| ESP["ESP32-S3 Firmware (LVGL 8.4)"]
    ESP -->|"RGB LCD + GT911 + AW9523B"| UI["4.3″ Touch Panel + Buttons"]
```

The software stack consists of 3 components:
1. **Firmware (`firmware/openfrontbase_firmware/`)** — runs on the ESP32-S3, renders the LVGL 8.4 UI (designed in EEZ Studio), handles touch and physical controls, and receives JSON telemetry over USB-UART (`115200 baud`).
2. **PC Agent (`pc-client/src/OpenFrontBase.Agent/`)** — a cross-platform C# (.NET 10) background service that collects PC sensor data (CPU, GPU, RAM, Disk, Network) and transmits it every second.
3. **Hermes Agent Plugin (`hermes_plugin/`, optional)** — streams live AI agent and local LLM telemetry to the **Agent status** screen.

---

### 2. Flashing the ESP32-S3 Firmware (Arduino IDE)

If the firmware is already flashed onto your board, skip ahead to section [3 (Linux)](#3-pc-agent-on-linux) or [4 (Windows 11)](#4-pc-agent-on-windows-11).

#### 2.1 Install Arduino IDE and ESP32 Core
1. Install **Arduino IDE 2.x** from [arduino.cc](https://www.arduino.cc/en/software).
2. Open **File → Preferences** and add the following URL to *Additional boards manager URLs*:
   ```text
   https://espressif.github.io/arduino-esp32/package_esp32_index.json
   ```
3. Open **Boards Manager**, search for **`esp32`** by *Espressif Systems*, and install it.

#### 2.2 Install Required Libraries
Install the following libraries via **Library Manager**:

| Library | Version / Notes | Purpose |
| :--- | :--- | :--- |
| **ESP32_Display_Panel** | by Espressif (including dependencies `ESP32_IO_Expander` and `esp-lib-utils`) | Drives the ST7262 RGB LCD, GT911 capacitive touch, and CH422G expander |
| **lvgl** | **8.4.x** *(important: do not use 9.x!)* | Graphics library rendering the UI |
| **ArduinoJson** | 6.x / 7.x | Parses incoming JSON telemetry over serial |

> [!IMPORTANT]
> **LVGL configuration (`lv_conf.h`):** Ensure `lv_conf.h` is properly configured in your Arduino libraries folder (`~/Arduino/libraries/lv_conf.h` on Linux, `Documents\Arduino\libraries\lv_conf.h` on Windows) according to the [Waveshare ESP32-S3-Touch-LCD-4.3 documentation](https://docs.waveshare.com/ESP32-S3-Touch-LCD-4.3) (`#if 1`, 16-bit RGB565 `LV_COLOR_DEPTH 16`, `LV_COLOR_16_SWAP 0`). The board configuration (`esp_panel_board_custom_conf.h`) is already included inside the firmware directory.

#### 2.3 Board Settings & Upload
1. Open [`firmware/openfrontbase_firmware/openfrontbase_firmware.ino`](../../firmware/openfrontbase_firmware/openfrontbase_firmware.ino) in Arduino IDE.
2. Connect the board via the USB-C port (routed through the onboard **WCH CH343** bridge).
3. Configure the **Tools** menu as follows:

| Setting | Recommended Value | Notes |
| :--- | :--- | :--- |
| **Board** | `ESP32S3 Dev Module` | — |
| **PSRAM** | **`OPI PSRAM`** | **Required** for the RGB LCD framebuffer (display will not initialize without it) |
| **Flash Size** | `8MB (64Mb)` *(or `16MB` depending on board revision)* | — |
| **Partition Scheme** | `8M with spiffs (3MB APP/1.5MB SPIFFS)` *(or `Huge APP`)* | Enough flash space for UI, fonts, and wallpaper |
| **USB CDC On Boot** | `Disabled` | The board communicates via UART0 / CH343 *(firmware also supports `Enabled`)* |
| **Port** | `/dev/ttyACM0` *(Linux)* / `COMx` *(Windows)* | CH343 serial port |

4. Click **Upload**.
5. Open **Serial Monitor** at `115200 baud` to verify startup:
   ```text
   [OpenFront] Setup dokoncen! System bezi a ceka na data...
   ```

---

### 3. PC Agent on Linux

#### 3.1 Install .NET 10 SDK
- **Arch Linux / CachyOS / Manjaro:**
  ```bash
  sudo pacman -S dotnet-sdk-10.0
  ```
- **Ubuntu / Debian / Fedora:** Install `.NET 10 SDK` from your distribution packages or the official Microsoft repositories (see [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0)).

Verify installation:
```bash
dotnet --list-sdks
```

#### 3.2 Serial Port Permissions
To allow the agent to access `/dev/ttyACM0` without `sudo`, add your user to the serial group and **log out and back in**:
- **Arch Linux / CachyOS:**
  ```bash
  sudo usermod -aG uucp $USER
  ```
- **Ubuntu / Debian / Fedora:**
  ```bash
  sudo usermod -aG dialout $USER
  ```

#### 3.3 Quick Test Run
```bash
cd pc-client/src/OpenFrontBase.Agent
dotnet run -c Release
```
On Linux, the agent automatically discovers the Waveshare board via WCH USB IDs (`VID 1a86`, `PID 55d3` / `55d4` / `7523`), sends the handshake (`hello`) and PC specs (`specs`), and streams telemetry every second.

> [!TIP]
> If CPU fan speed shows `0 RPM`, follow [`docs/fan_setup/README.md`](../fan_setup/README.md) to load the Super I/O kernel module (`it87` / `nct6775`). NVIDIA GPU telemetry requires the NVIDIA driver with `nvidia-smi` available in `PATH`.

#### 3.4 Autostart in the Background (`systemd`)
1. Publish the release build (e.g., to `~/.local/share/openfrontbase-agent`):
   ```bash
   dotnet publish pc-client/src/OpenFrontBase.Agent/OpenFrontBase.Agent.csproj -c Release -o ~/.local/share/openfrontbase-agent
   ```
2. Create a user service at `~/.config/systemd/user/openfrontbase.service`:
   ```ini
   [Unit]
   Description=OpenFrontBase Telemetry Agent
   After=network-online.target

   [Service]
   Type=simple
   WorkingDirectory=%h/.local/share/openfrontbase-agent
   ExecStart=/usr/bin/dotnet %h/.local/share/openfrontbase-agent/OpenFrontBase.Agent.dll
   Restart=always
   RestartSec=3

   [Install]
   WantedBy=default.target
   ```
3. Enable and start the service:
   ```bash
   systemctl --user daemon-reload
   systemctl --user enable --now openfrontbase.service
   ```
4. View live logs:
   ```bash
   journalctl --user -u openfrontbase.service -f
   ```

---

### 4. PC Agent on Windows 11

#### 4.1 USB Serial Driver (WCH CH343)
1. Connect the panel via USB.
2. Open **Device Manager → Ports (COM & LPT)** and check for `USB-Enhanced-SERIAL CH343 (COMx)`.
3. If it is missing or has a warning icon, install the **CH343SER** driver from WCH (also linked from Waveshare's documentation).

#### 4.2 Running the Agent (2 Options)

**Option A — Run from source on Windows 11:**
1. Install **.NET 10 SDK** (in PowerShell):
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```
2. Open **PowerShell as Administrator** and run:
   ```powershell
   cd pc-client\src\OpenFrontBase.Agent
   dotnet run -c Release
   ```

**Option B — Build a standalone `.exe` (no .NET installation needed on target Windows):**
From the repository root (works on both Windows and Linux), publish a self-contained Windows build:
```bash
dotnet publish pc-client/src/OpenFrontBase.Agent/OpenFrontBase.Agent.csproj -c Release -r win-x64 --self-contained true -o ./publish-win
```
Copy `publish-win` to your Windows 11 PC and run `OpenFrontBase.Agent.exe` **as Administrator**.

#### 4.3 Important Windows 11 Notes

> [!WARNING]
> **Administrator privileges are required:** The Windows reader uses `LibreHardwareMonitorLib`. Without elevated privileges, the agent will connect to the panel, but CPU temperature, power draw, and motherboard fan sensors will report `0`.

> [!NOTE]
> - **`PawnIO` driver (`LibreHardwareMonitorLib 0.9.6`):** The current library version uses the modern signed **PawnIO** driver instead of the legacy `WinRing0`, avoiding Windows Defender false positives. If CPU temperature or fan sensors still report `0` even as Administrator, install the **PawnIO** driver (e.g., from [pawnio.eu](https://pawnio.eu/)).
> - **Multiple COM ports:** On Windows, `"Port": "auto"` in [`appsettings.json`](../../pc-client/src/OpenFrontBase.Agent/appsettings.json) selects the first available `COM` port. If your PC has multiple COM ports (such as onboard `COM1` or Bluetooth serial ports), specify the exact port from Device Manager in `appsettings.json`:
>   ```json
>   "Serial": {
>     "Port": "COM5",
>     "BaudRate": 115200
>   }
>   ```

#### 4.4 Autostart on Windows Boot (Task Scheduler)
To run the agent automatically with administrator privileges and without a UAC prompt:
1. Open **Task Scheduler → Create Task**.
2. On the **General** tab, check **Run with highest privileges**.
3. On the **Triggers** tab, add a trigger **At log on** (or *At startup*).
4. On the **Actions** tab, select `OpenFrontBase.Agent.exe` and set **Start in (optional)** to the folder containing both the `.exe` and `appsettings.json`.

---

### 5. Optional: Hermes Agent & Local LLM Integration

If you run **Hermes Agent** (or a local **Ollama** instance on port `11434`), `OpenFrontBase.Agent` automatically listens on `http://127.0.0.1:28888/` and forwards live metrics to the **Agent status** page.

See [`hermes_plugin/README.md`](../../hermes_plugin/README.md) for full installation and activation instructions on Linux and Windows.

---

### 6. Verification & Troubleshooting

| Issue | Cause & Solution |
| :--- | :--- |
| Agent logs `[DRY-RUN TX]` | Serial port was not detected. Verify the USB data cable, `uucp`/`dialout` group membership (Linux), or CH343 driver / explicit `COMx` in `appsettings.json` (Windows). |
| Display turns off after 15 seconds | Expected power-saving behavior when no `stat` messages arrive over serial for 15 s. The screen wakes automatically when telemetry resumes or upon any touch/button press. |
| Black screen or boot loop after flashing | Verify **PSRAM: `OPI PSRAM`** in Arduino IDE and make sure **LVGL 8.4.x** (not 9.x) is installed. |
| CPU temp / fan shows `0` on Windows | Agent is not running **as Administrator**, or the **PawnIO** driver (used by `LibreHardwareMonitorLib 0.9.6`) is not installed. |
| CPU fan shows `0 RPM` on Linux | Super I/O driver (`it87` / `nct6775`) is not loaded — see [`docs/fan_setup/README.md`](../fan_setup/README.md). |

#### Related Documentation
- Touch, buttons, and encoder controls: [`docs/controls/README.md`](../controls/README.md)
- Buttons & IO expander hardware documentation: [`docs/electronics/README.md`](../electronics/README.md)
- Linux CPU fan monitoring setup: [`docs/fan_setup/README.md`](../fan_setup/README.md)
- Hermes Agent plugin: [`hermes_plugin/README.md`](../../hermes_plugin/README.md)
