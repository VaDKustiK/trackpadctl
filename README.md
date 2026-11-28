# trackpadctl

`trackpadctl` is an x64 Windows development build for an independent Magic Trackpad driver and CLI. It replays raw reports offline, reads Windows Plug and Play metadata, and passively observes input delivered by the existing driver. It runs without elevation and stores selected trackpad profiles under `%LOCALAPPDATA%\trackpadctl\profiles`. No driver package is included. The build has no input injection or Windows mouse-settings write path.

## Build and verify

Run from this directory in a Visual Studio x64 developer PowerShell with the MSVC C/C++ toolchain, a Windows SDK, CMake 3.21 or newer, Ninja on `PATH`, and the .NET 9 SDK including its targeting pack. The output is framework-dependent and can use an installed x64 .NET 9 runtime or roll forward to a newer major runtime.

```powershell
.\build.ps1
.\test.ps1
.\out\cli\trackpadctl.exe replay run --file .\fixtures\usb-baseline.ndjson
.\out\cli\trackpadctl.exe devices list --json
```

`trackpadcore.dll` belongs next to `trackpadctl.exe`. The tests replay checked-in synthetic fixtures twice and compare exact bytes. They also cover malformed input, file output, PnP inventory on the current PC, diagnostic report generation, and capture extraction from synthetic input. The native tests cover signed coordinate boundaries, report splitting, disconnect cleanup, and drag-lock relocation. A trackpad is optional for this workflow.

## Capture a baseline on the test machine

Copy the whole `out\cli` folder to the x64 Windows test machine. With the Magic Trackpad connected, open PowerShell in the copy and run the following commands. When two or more supported devices are present, pass the desired device instance ID from `devices list` with `--device`.

```powershell
.\trackpadctl.exe capture probe
.\trackpadctl.exe capture record --seconds 30 --output bluetooth-gestures.ndjson
```

During the capture, use one-finger pointer motion, primary and secondary clicks or taps, two-finger vertical and horizontal scrolling, and click-and-drag. Pause briefly between gestures. Capture uses a single monotonic clock and ends at the requested time, when you press Ctrl+C, or when Windows reports removal of an observed collection. You can do a separate capture for removal mid-drag and start a new capture after reconnecting. Leave the existing driver in place.

The probe shows which top-level input collections Windows associates with the selected device. The recorder matches Windows Raw Input handles through the device tree and writes selected-trackpad mouse data plus any digitizer-touchpad and vendor-defined HID reports delivered to user space. Each collection entry records whether its usage registered for observation and reports a Windows error code if registration failed. Mouse data includes movement, button transition flags, and signed wheel deltas in Windows units. The timestamps are when the recorder receives the events, and multiple reports in one Windows message share a timestamp. The output omits Windows device instance IDs and interface paths. Review raw vendor report contents before sharing them. [Windows Raw Input](https://learn.microsoft.com/en-us/windows/win32/inputdev/raw-input) · [Windows mouse data](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-rawmouse)

`appleReportCandidates` counts vendor HID reports that structurally match the replay decoder, including the expected report ID, length, and contact IDs. This check cannot establish their origin or rule out a transformed report. A filter such as `appletpp` may consume the original reports before Windows exposes them to applications. A capture with mouse events and zero Apple candidates still records the output side of the existing setup. It will require a separate capture at the Bluetooth transport to obtain the input side. Record which driver produced the reference output when comparing gesture behavior.

```powershell
.\trackpadctl.exe capture extract --file bluetooth-gestures.ndjson --output bluetooth-replay.ndjson
.\trackpadctl.exe replay run --file bluetooth-replay.ndjson --output replayed-events.ndjson
```

Extraction accepts only replay-compatible Lightning and USB-C reports from a single vendor collection and preserves the recorded timer and removal events. When multiple collections match, use the numbered `--source` from the capture. Extraction reports an error and keeps the original recording if there are no compatible reports. Capture and replay write new files, so use a fresh output name for each attempt.

## Replay

The native C core owns decoding, gesture state, and HID report packing. Each trackpad or replay stream has its own state. The caller provides timestamps and the report buffer, so a future driver can compile the same C source without depending on .NET. The replay CLI reads one JSON object per line.

```jsonl
{"schemaVersion":1,"transport":"usb"}
{"ms":0,"report":"020000000000000000000000"}
{"ms":20,"event":"tick"}
{"ms":30,"event":"disconnect"}
```

Use `usb` for rechargeable USB reports beginning with `02` and `bluetooth` for rechargeable Bluetooth reports beginning with `31`. Each event carries a nondecreasing host timestamp in milliseconds. Hex represents whole reports, including the input ID. `tick` advances timers. `disconnect` releases held buttons and resets the recognizer. End of file performs the same cleanup at the last timestamp. Replay emits one JSON line per mouse report with the timestamp, button mask, signed motion and wheel values, and exact output bytes. The mouse report has ID `02`, a five-bit button mask, signed byte X and Y, and two little-endian signed 16-bit wheel fields. A fine axis uses 120 raw counts per detent, while a detent axis uses one raw count per detent. The replay profile selects the assumed resolution independently for each axis. [Report analysis](../Magic%20Trackpad%20Technical%20Analysis.md) · [Apple input report reference](https://github.com/torvalds/linux/blob/master/drivers/hid/hid-magicmouse.c)

## Commands and profiles

`devices list --json` lists present Lightning, USB-C, and 2011 AA trackpad interfaces. Use a reported device instance ID with `device status`, `config`, or `profile`. Windows can also resolve a previously enrolled device instance by ID. `bluetooth diagnose` reports the Bluetooth node’s PnP status, service, and filters. `driver status` and `diagnostics collect --output <file>` report offline mode and any potential competing service or filter on a matching node. Diagnostic files omit instance IDs. Battery status is reported as unavailable.

```powershell
.\out\cli\trackpadctl.exe profile defaults --output defaults.json
.\out\cli\trackpadctl.exe replay run --file .\fixtures\usb-drag.ndjson --profile .\fixtures\usb-drag.profile.json
.\out\cli\trackpadctl.exe diagnostics collect --output report.json
```

Profiles use schema version 1. Settings are string values. Omitted keys use this build’s defaults, including during `profile apply`, which replaces the stored profile. `config set --device <id> <key> <value>` changes one key. Profiles currently affect offline replay when passed with `--profile`. Use `profile export --device <id> --output <file>` to get a stored device profile into replay.

| Key | Allowed values | Default |
| --- | --- | --- |
| `pointer.gain`, `scroll.gain` | 25–400 percent | `100` |
| `click.middle`, `tap.enabled` | `on`, `off` | `on` |
| `click.swap`, `drag.double-tap` | `on`, `off` | `off` |
| `tap.duration-ms`, `drag.double-tap-ms` | 1–1000 milliseconds | `180`, `300` |
| `tap.travel`, `scroll.travel` | 0–1000 sensor units | `16`, `24` |
| `scroll.vertical`, `scroll.horizontal` | `on`, `off` | `on`, `off` |
| `scroll.invert-vertical`, `scroll.invert-horizontal` | `on`, `off` | `off` |
| `scroll.vertical-resolution`, `scroll.horizontal-resolution` | `fine`, `detent` | `fine` |
| `drag.three-finger` | `off`, `primary`, `secondary`, `middle`, `both` | `off` |
| `drag.lock-ms` | 0–5000 milliseconds, with `0` releasing at lift | `0` |

Three-finger drag takes precedence over three-finger tapping when enabled. Physical clicks choose a button at the press edge and preserve it through the hold. Timed drag lock lets contacts relocate without releasing the button or jumping the pointer. The synthetic thresholds and gain curves are development defaults. Measured parity with Magic Utilities still requires paired input and output captures.

## Hardware validation still pending

Live driver attachment, report activation and wheel negotiation, reconnect behavior, the 2011 Bluetooth report layout, battery and haptics, swipe and shell actions, and the other drag-lock modes remain open. Windows 10 device testing, Windows 11 device testing, signing, and install and rollback checks also remain open. `driver install` and `driver uninstall` return unavailable in this build. See the [technical analysis](../Magic%20Trackpad%20Technical%20Analysis.md) for the hardware matrix and verification plan.
