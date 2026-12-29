## Roboto Font
- **Source:** https://fonts.google.com/specimen/Roboto (downloaded from https://www.dafont.com/roboto.font)
- **Copyright:** Copyright 2011 Google Inc. All Rights Reserved.
- **License:** Apache License 2.0 (see `licenses/LICENSE-APACHE-2.0.txt`)
- **Usage & Modifications:**
  - Embedded in `ui-design/OpenFrontbase/OpenFrontbase.eez-project` (`embeddedFontFile`).
  - Converted from `Roboto-Medium.ttf` to an LVGL C bitmap array (ASCII range 32–127, 96px, 4 bpp) in `firmware/openfrontbase_firmware/src/ui/ui_font_roboto_bold_96px.c`.

## ESP32 Display Panel Configuration (Espressif Systems)
- **File:** `firmware/openfrontbase_firmware/esp_panel_board_custom_conf.h`
- **Copyright:** Copyright 2023-2025 Espressif Systems (Shanghai) CO LTD
- **License:** Apache License 2.0 (see `licenses/LICENSE-APACHE-2.0.txt`)
- **Modifications:** Adapted for Waveshare ESP32-S3-Touch-LCD-4.3 board configuration.
