# Thermalright USB LCD — protocol notes

Reverse-engineered from TRCC 2.1.8.2 (`C:\Program Files\TRCCCAP\TRCC.exe`, `USBLCDNEW.dll`) on 2026-12-06.

**Verified on this PC (2026-12-06):** the HID handshake works and the screen replied with type `0x80`, sub-mode `0x01`, which is **1280×480**. Picture packets over HID are accepted at about 54 fps with small JPEGs. Implementation: `ThermalLcd/Device/LcdDevice.cs`.

## Device

| Field | Value |
|---|---|
| USB ID | `0416:5302` (Winbond/Nuvoton), product string `USBDISPLAY` |
| Interface 0 (MI_00) | HID, vendor usage page `0xFF06`, usage `0x01`. Input report 37 B, **output report 513 B** (report ID 0 + 512 data), feature 9 B |
| Interface 1 (MI_01) | Vendor class, bound to WinUSB. Bulk OUT `0x02`, bulk IN `0x81`. **No DeviceInterfaceGUID registered**, so on this PC it can't be opened through WinUSB/LibUsbDotNet. |

TRCC drives this screen through the **HID interface** (`UCDevice` device 2 path). The WinUSB path in `USBLCDNEW` (`ThreadSendDeviceDataH`) uses the same packets without the HID report-ID byte.

Windows lets several processes open the same HID device, but two programs streaming frames at once will fight, so close TRCC before testing.

## Handshake

Send one 512-byte packet (as a HID output report: `[0x00] + 512 bytes`):

```
offset 0  : DA DB DC DD        magic
offset 4  : 00 00 00 00 00 00 00 00
offset 12 : 01 00 00 00        command 1 = DEV_INFO
offset 16 : 00 00 00 00
offset 20 : zeros up to 512
```

Reply (HID input report, 37 bytes; byte 0 is the report ID, so the WinUSB offsets are shifted +1):

| HID offset | Meaning |
|---|---|
| 1..4 | `DA DB DC DD` |
| 5 | sub-mode byte (TRCC `mySubMode`; 1 = fan LCD) |
| 6 | **screen type byte**, which selects the resolution (table below) |
| 13 | `01` = reply to DEV_INFO |
| 17 | `0x10` |
| 21..36 | 16-byte serial (TRCC shows it as hex) |

Screen type byte → resolution (`FormCZTV.FormCZTVInit`, mode 3 / PingMu 100):

| Type byte | Resolution |
|---|---|
| 36, 37 (0x24, 0x25) | 240×240 |
| 54 (0x36) | 360×360 |
| 64 (0x40) | 640×480 |
| 72 (0x48), 129 (0x81) | 480×480 |
| 100–102 (0x64–0x66) | 320×320 |
| 128 (0x80) | 1280×480 |
| 59 (0x3B) | 640×172 |
| 60 (0x3C) | 176×320 |
| 58 (0x3A) | special mode ("PingMu 101"), not decoded |

## Frame

Encode the image as **JPEG** (TRCC starts at quality 95 and drops by 5 while the JPEG is ≥ 450,000 bytes). Rotate it first if the device orientation needs it. Prefix a 20-byte header:

```
offset 0  : DA DB DC DD        magic
offset 4  : 02 00 00 00        command 2 = PICTURE
offset 8  : width  (u16 LE)
offset 10 : height (u16 LE)
offset 12 : 02 00 00 00        format 2 = JPEG
offset 16 : JPEG length (u32 LE)
offset 20 : JPEG bytes
```

Templates found in TRCC: 480×480 → `E0 01 E0 01`, 360×360 → `68 01 68 01`, 1280×480 → `00 05 E0 01`, 240×320 → `F0 00 40 01`.

Send the whole packet in 512-byte chunks, each as a 513-byte HID output report (`0x00` report ID + 512 bytes), and zero-pad the last chunk. On the WinUSB path, `USBLCDNEW` rounds the bulk transfer up to a multiple of 512 the same way.

## Other commands (`SSCRM_CMD_TYPE_*`, from USBLCDNEW)

`1` DEV_INFO, `2` PICTURE, `3` LOGO, `4` OTA, `5` UPG_STATE, `6` ROTATE, `7` SCR_SET, `8` BKL_SET (backlight), `9` LOGO_STATE. I haven't decoded their payloads. Avoid `3`/`4`/`5`: they write the boot logo or firmware.

## Other screens on this PC

- `1A86:5722` "UsbMonitor" (COM3): a generic 3.5" serial screen, currently driven by GPULCD. Supported by the open-source turing-smart-screen-python project.
- `1E71:3012` NZXT Kraken Elite V2 pump LCD (NZXT CAM).
