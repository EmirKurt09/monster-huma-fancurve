# Reverse-engineering notes: Monster Huma H5 V4.2 fan control

Machine: Monster Huma H5 V4.2, Intel Core i7-1255U, AMI BIOS V1.14.X (2023-08-23), EC firmware 1.10,
Windows 11. Everything below was observed on that one unit.

## What does not work

- **Vendor software / BIOS setup.** There is none for the fan.
- **ACPI.** The tables are Intel's Alder Lake reference code with the fan parts stubbed out. The thermal
  zone `\_TZ.TZ00` reads its temperature from a plain `Name` object, so Windows sees a constant 0 °C,
  and the `PENV`/`PINV`/`PSTP` "fan PWM" objects the fan devices write to are `Name` objects too, not
  embedded-controller fields. Windows therefore has no influence on the fan at all.
- **Writing the duty byte in the ACPI EC space** (offset `0x4B`). The firmware overwrites it.
- **Writing the firmware's target variable** (controller RAM `0x0FC3`). It is recomputed every 3 seconds
  and the fan never follows the written value.

## What works

The embedded controller is an ITE IT5570 (configuration registers at ports `0x4E`/`0x4F`, chip id
`0x5570`). Its internal memory is reachable through the chip's I2EC index registers:

| Config index | Meaning |
| --- | --- |
| `0x2E` ← `0x11`, then `0x2F` | address high byte |
| `0x2E` ← `0x10`, then `0x2F` | address low byte |
| `0x2E` ← `0x12`, then `0x2F` | data byte at that address |

The fan is driven by PWM channel 7. Its duty register `DCR7` at `0x1809` (range 0-255, `CTR` = `0xFF`)
is also the firmware's only copy of the current duty: every 3 seconds the firmware reads it, moves it by
at most 8 towards its own target and writes it back. A value written from the host therefore takes effect
immediately and only drifts by 8 per 3 seconds, which a polling loop corrects.

## Addresses

| Address | Content |
| --- | --- |
| `0x1809` | PWM channel 7 duty register (fan), 0-255 |
| `0x0400`-`0x04FF` | the 256-byte ACPI EC space (ports `0x62`/`0x66`) |
| `0x044B` | fan duty mirror, updated by the firmware (ACPI EC offset `0x4B`) |
| `0x0470`, `0x0471` | CPU temperature, °C (ACPI EC offsets `0x70`, `0x71`) |
| `0x0472`, `0x0473` | board temperature sensors, °C |
| `0x0476`-`0x0477` | fan speed in RPM, big-endian (ACPI EC offsets `0x76`, `0x77`) |
| `0x0497`-`0x0498` | CPU temperature × 10, little-endian |
| `0x0F41` | CPU temperature as used by the fan logic, °C |
| `0x0FC3` | fan target duty computed by the firmware |

## Stock firmware behaviour (observed)

The firmware picks a target duty from the CPU temperature and steps the duty by 8 every 3 seconds.

| Target duty | Fan speed | Seen when |
| --- | --- | --- |
| 45 | ~1780 RPM | up to about 44 °C |
| 77 | ~2900 RPM | from about 45 °C |
| 102 | ~3640 RPM | from about 53 °C; still held at 49 °C while cooling |
| 140 | ~4560 RPM | from about 60 °C; released at about 54 °C |

Higher levels exist but were not reached in the tests (the machine was on battery, where the platform
caps the CPU).

## Duty to fan speed

| Duty | RPM | Duty | RPM |
| --- | --- | --- | --- |
| 14 | 0 (stalled) | 55 | 2230 |
| 20 | 0 (stalled) | 70 | 2780 |
| 26 | 516 | 90 | 3410 |
| 32 | 990 | 120 | 4240 |
| 38 | 1420 | 160 | 5130 |
| 45 | 1780 | 200 | 5950 |
| | | 255 | 6800 |

## A warning about the ACPI EC ports

Polling the controller through ports `0x62`/`0x66` from user mode races with Windows' own ACPI EC
driver. While a full 256-byte dump was being read every 2 seconds, the display blanked once and several
reads returned garbage. The I2EC path above does not share that channel and showed no such effect, which
is why the service uses it exclusively.

## Tools used

- [PawnIO](https://pawnio.eu) with the `LpcIO` module (configuration ports) and the `IntelMSR` module
  (CPU package temperature, read-only).
- `iasl` from ACPICA to disassemble the ACPI tables read from the registry.
