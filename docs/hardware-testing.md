# Hardware testing

SenderNG is verified against four physical grbl controllers on the bench. This document
describes the boards, how the test harness finds their serial ports, and how to run both the
automated and the interactive (human-in-the-loop) hardware tests.

## The test boards

All boards are on the bench with **nothing wired to them yet** (no steppers, no endstops,
no probe, no spindle). That means **they are safe to drive with real motion commands only in a
controlled way**, and it is fine — expected, even — to **change settings, coordinate systems,
tool-table entries, or any parameters** as part of a test, because there is no tooling connected
to damage. Every hardware test restores the values it changes (offsets, tools) and the settings
it touches before finishing.

| Board | Firmware | How it identifies | Behaviors it exercises | Notes |
|-------|----------|-------------------|------------------------|-------|
| **RP2040** | **grblHAL** (grbl 1.1 HAL) | `$I` → `IsGrblHAL=true`, banner `Grbl 1.1h`/`grblHAL` | full tool table (`G10 L1` **works**, shows tools), `G54..G59.3` (`G59.x` supported), E-step limits, reference TLO (`$TLR`) | The only board where `G10 L1`/`G43 Hn` round-trips are real. 4 axes, 32 tool slots. |
| **Mega 2560 (mega5x fork)** | **grbl 1.2i** | `$I` → `IsGrblHAL=false`, banner `Grbl 1.2i`, `[AXS:5:XYZAB]` | **5-axes** (XYZAB), reports tool slots in `[OPT:]` but **has NO working `G10 L1`** (`error:20`) — tool table stays hidden | Classic fork that reports `tools=` yet is **not** grblHAL; must be gated as non-HAL (no tool table, no G59.x). |
| **Arduino Nano / legacy classic board** | **classic grbl 1.1** (1.1h) | `$I` → `IsGrblHAL=false`, banner `Grbl 1.1h` | classic behavior: **no G10 L1** (`error:20`), **no G59.x** (`error:29`), boot-to-Alarm with homing, DTR-at-open reset | The "legacy 1.1" board. Most limited; verifies the guards that hide features classic grbl can't do. |
| **T41U5XBB (Teensy 4.1)** | **grblHAL** (iMXRT1062) | `$I` → `IsGrblHAL=true`; with SD firmware `[NEWOPT:…,SD]` (+ `,YM` when upload is enabled) | SD-card file module: `$FI`, `$F`/`$F+`, `$F<=`, `$FD=`, YModem upload, controller-driven job observation | Needs a Web Builder build with the SDCard option (`SDCARD_ENABLE=2` for upload). The card is fixed internal storage: no card-detect pin, `$FU` is unimplemented on this driver. |

> The megama/legacy/RP2040 split maps to real firmware differences, not just labels. The two
> non-HAL boards are the critical regression targets for **over-offering** features (G59.x rows,
> tool table, jog format) that they would reject with `error:29` / `error:20` / `error:16` / `error:21`.

### What each firmware class must and must not offer

- **grblHAL (RP2040):** G59.x writable, tool table visible & saveable, `G43 Hn` + `G10 L1` for
  the probing tool-length path.
- **classic grbl 1.1 / 1.2i forks:** **no** G59.x, **no** `G10 L1` tool table (hidden), probing
  falls back to `G43.1`. Over-offering G59.x produces `error:29`; offering a tool table produces
  `error:20`.

### SD card bench (T41U5XBB + `SenderNG.Modules.SdCard`) - done 2026-12-13

Board: T41U5XBB, grblHAL 1.1f (20261127), `[PLUGIN:SDCARD v1.30]`, `[PLUGIN:FS stream v1.17]`,
`SDCARD_ENABLE=2`, over the **Telnet** port, 1 GB FAT32 card. Results:

- `$I` advertises `SD` and `YM`; `$FM` mounts; `$FI` reports `[FS:FatFs@/ size ..., free ...]`;
  `$F`/`$F+` list, `$F<=` dumps, `$FD=` deletes.
- **YModem over Telnet is byte-clean** on this build: a 4 KB payload full of `0xFF`/`0x00` uploads
  and passes the firmware block CRC, and a 300-byte text file round-trips through `$F<=` exactly
  (the dump adds one trailing EOL, which the client drops). No IAC escaping is needed.
- **Stop is 0x19, not reset.** A controlled stop aborts the stream, closes the file and lands in
  Idle (`[MSG:Reset during streaming of file at line: N]`); position, settings and the connection
  survive, and a later cycle start does not resurrect the job. The earlier assumption that 0x19
  keeps feeding the file did not hold on this firmware.
- **The job reports `Idle` while streaming** (`SD:` present, `Ln:` advancing). Gates must key off
  the `SD:` field, not the status word: cycle-bar Stop and Feed hold apply for the whole job, and
  resume is offered only in `Hold`.
- Hold (0x21) -> `Hold:0` with the file retained; cycle start (0x7E) resumes the stream (progress
  advanced 3.3 % -> 6.7 % -> ...).
- `$F=` typed into MDI runs the same way, so a screen-started job behaves identically.

Bench trap: a bare board's floating E-stop input (`CONTROL_ENABLE=70` includes `CONTROL_ESTOP`,
`Pn:` shows `E`) raises `Alarm_EStop`, which is *critical*: `$X` and every SD command answer
`error:79`. On a bare board fix it with `$14=64` (invert the control input) + reset - **bench only**;
on a wired machine keep `$14=0`.

Round 2 (same board/card, `SENDERNG_HW_TCP` pointing at the bench endpoint):

- **Folders (`$650` bit 2)** - done with real rows: `$FMD=/dir` created the folder, `$CWD` navigated,
  `$F` listed `[FILE:..|SIZE:-1]` plus the file, the root listed the folder as `[FILE:/dir|SIZE:-1]`,
  and `$FRD` removed it. Directories are `[FILE:` rows with `SIZE:-1`, so `IsDirectory` is right.
  With bit 2 off (the firmware default) the listing is flat and emits no folder rows at all — the
  module reads `$650` and gates the **New folder** button on bit 2 (no in-app toggle; it never
  writes the setting). The bench test enables the bit itself, reads the original `$650` first and
  restores that exact value (never assuming 0).
- **Multi-MB transfer** - 3 MB uploaded in ~10.3 s and dumped in ~14.1 s, content exact. Cancel
  returns in ~2 s; the controller keeps streaming the rest, so the client holds the waiter as
  *abandoned* (tail discarded, console quiet, next command waits for the drain ~12 s) instead of
  letting its lines poison the next reply.
- **Upload abort** - `CAN CAN` is required: the receiver detaches the stream and waits, so an abort
  that does not deliver the sequence wedges the board (observed: network dead until power cycle).
  The sequence is only safe while the receiver is inside a YModem transfer: `CAN` is `0x18`, which
  the normal parser treats as a reset. The receiver enters YModem mode on the first SOH of the
  header (its initial-SOH trap), so the host treats the transfer as engaged from the moment the
  header starts going out — a cancel while waiting for the header ACK still sends CAN (a bench run
  hit exactly that window and wedged the board). It never sends CAN after the receiver's own CAN
  or once EOT has gone out. Frames are written whole (the cancel is checked between frames; a
  half-written frame would swallow the CAN pair as payload), and the host waits 200 ms after the
  pair before the post-transfer `?` poll. A cancelled upload leaves a 0-byte file; the module
  deletes that stub (only when it was not a pre-existing empty file) and refreshes.
- **WebSocket** - the full 7-test bench suite (YModem upload, 3 MB transfer, cancel, abort, folders,
  job hold/resume/stop) passes against the firmware's own WS listener on `ws://192.168.5.1`
  (port 80, `$307=80`, `$70` = Telnet|Websocket). One earlier boot had no listener at all (ports
  80/81 closed while Telnet worked); after the next reboot it was up. If it disappears, check that
  `$70` still includes Websocket (writing the stale `15` is rejected with `error:52` because the
  HTTP/FTP bits are not compiled in) and power-cycle.

Re-verified after the review hardening (2026-12-14): all seven tests passed over both Telnet and
WebSocket again, including the cancelled-dump drain, the abort with the receiver-state-aware
CAN rule, the folder test restoring the original `$650`, and the job stop.

Still unverified on hardware: card-full upload, connect while a job is already running, and a job
started from the machine's own screen (the bench used `$F=` from the host).

## Port discovery

A controller's **COM number is not stable** across boots, firmware flashes, or USB re-enumeration
(an unplug/replug can reassign the port). The harness therefore never hard-codes a port, and the
gate never scans ports to choose one: `SENDERNG_HW_PORT` names the single port a test starts
against, with no fallback if it is absent or unusable. The one exception is the bounded reconnect
re-discovery in `Detects_unplug_and_recovers_when_replugged_on_hardware`:
USB re-enumeration can bring the board back on a different port, so after the re-plug that test
re-finds it across physical ports until one answers `$I`.

Every hardware test has three states and no fourth:

- **Not requested** — `SENDERNG_HW_PORT` is unset or whitespace. `[HardwareFact]` skips the test at
  discovery time, so it reports `Skipped` and never opens a port.
- **Requested, unavailable** — the variable is set, but the port is not enumerated, is not a
  physical device (ghost / Bluetooth SPP), never answers the `$I` handshake, or a premise the test
  itself asserts fails. The test reports `Failed` with that specific reason: asking for hardware and
  not getting it is red, not green.
- **Requested, available** — the assertions run against exactly that port.

Selecting a port never involves scanning and has no fallback; the unplug test's bounded reconnect
re-discovery, described above, is the one exception. A test that nobody asked for is `Skipped`;
a test that was asked for and cannot open the port it was given, or that fails a premise it
asserts, is `Failed`. That is why the suite stays green on machines (CI) with no hardware — those
tests are skipped, not passed.

To select only the hardware tests, filter on their category:

```bash
dotnet test tests/SenderNG.Core.Tests --filter "Category=Hardware"   # Skipped unless the env var is set
dotnet test tests/SenderNG.Core.Tests --filter "Category!=Hardware"  # everything except them
```

> Historic COM references in earlier plans (e.g. COM6/COM7) are stale snapshots from old sessions —
> the `COM6` fallback that used to exist in the offsets test is gone.

## The harness

All hardware tests live in `tests/SenderNG.Core.Tests/RealGrblHardwareTests.cs`. They are **not
unit tests**: they open the real serial transport, run the `?` status poll, exchange `$$`/`$I`,
and drive actual machine-control commands against the board. Each test constructs its own
`GrblInfoState` and hands it to `RealGrblService`, so a connect's capability writes land on the
isolated instance and never touch process-global state (2026-09-19: the old save-in-setup /
restore-in-`finally` of the `CNC.Core.GrblInfo` static was removed — the instance replaced it).

They are opt-in via the `SENDERNG_HW_PORT` gate:

```bash
# run all hardware tests against a specific board
SENDERNG_HW_PORT=COM9 dotnet test tests/SenderNG.Core.Tests \
  --filter "Category=Hardware"
```

### Network hardware tests (SD-card module)

The SD-card bench (`tests/SenderNG.Modules.SdCard.Tests/SdCardHardwareTests.cs`, also
`Category=Hardware`) talks to a board on the network instead of a serial port. Its gate is
`SENDERNG_HW_TCP`:

```bash
# Telnet (raw TCP) transport
SENDERNG_HW_TCP=192.168.5.1:23 dotnet test tests/SenderNG.Modules.SdCard.Tests \
  --filter "Category=Hardware"
# the same suite over the firmware's WebSocket (ws://host[:port])
SENDERNG_HW_TCP=ws://192.168.5.1 dotnet test tests/SenderNG.Modules.SdCard.Tests \
  --filter "Category=Hardware"
```

Unset means the tests `Assert.Skip` (reported as Skipped, never Passed). Unlike the serial gate
the check is at run time, because xUnit v3 rejects a custom fact attribute with a nullable
`int` constructor parameter. The suite mounts the card on demand (`$FM`), unlocks a boot alarm
with `$X` when allowed, stops a leftover controller job with `0x19`, creates its own fixtures
(files, a folder via `$FMD=`) and deletes them; it expects an inserted FAT32 card. See the SD
card bench section above for the board setup (`SDCARD_ENABLE=2`) and the firmware quirks found
on the bench (hold/resume/stop, `$650` folder rows, `CAN CAN` abort, WebSocket listener).

## Automated (no human) hardware tests

These run unattended against the board named by `SENDERNG_HW_PORT`:

- **`Connect_polls_live_status_and_exchanges_settings_on_hardware`** — `$I` handshake on the
  pinned port, live `?` reports, raw console lines, `$$` round-trip.
- **`Offsets_module_writes_and_reads_back_G54_through_G59_on_hardware`** — cleans up after itself;
  pinned port only. Better: a board is already wired to nothing: offsets are safe to write + restore.
- **`Toggle_dtr_reset_on_connect_is_non_destructive_on_hardware`** — verifies the DTR-pulse
  connect path doesn't brick the connection (targets 8-bit Arduino bootloaders).
- **`Streams_modal_program_with_ok_replies_on_hardware`** — streams a tiny no-motion modal program
  (`G90\nG21`) through `GCodeProgramStreamer`, expecting per-line ok replies while the `?` poll
  continues during the run.
- **`Settings_backup_and_restore_round_trips_110_on_hardware`** — the settings backup/restore feature's
  own flow against the board: back up `$$` through the dialog, change `$110` (X max rate) **on the
  board**, restore from the written file, and verify the board took the value back. It proves the
  archive round-trips a real controller's `$$` text, and that the post-apply verify tolerates the
  board's own formatting (`$110=600` is reported back as `600.000` — the grblHAL RP2040 does this).
  `$110` is restored in a `finally`, so the board is left exactly as found.
- **`The_reported_letters_reach_the_kinematics_model_on_hardware`** — the machine-kinematics model against
  real hardware: the connect handshake's own `[AXS:]` letters and axis count are fed to
  `MachineKinematicsResolver`, and the test asserts the model's `BoardLetters` and `LetterFor` are the
  **controller's** letters rather than the conventional `XYZABCUVW` fallback, that the foam preset's
  two-tower layout resolves on that board (plane 0 = indices `[0,1]`, plane 1 = `[2,3]`), and that
  invariant 10's superset tolerance holds in both directions — fewer reported axes than the profile
  declares leaves the extras simply *absent* (not an error), while more reported axes surfaces once as
  `controller.undeclaredAxes`. Connects and reads only; it commands no motion, so it is safe on a board
  that is wired to something. It is the one check that cannot be faked by a simulated controller: the
  point is that the letters come from a real `$I`.

## Interactive (human-in-the-loop) hardware tests

These pause and print prompts (`>>>`) telling you what to do on the bench — plug/unplug cable,
confirm alarm states, and swap boards between runs. Run one board at a time, **always with
`SENDERNG_HW_PORT` set**, then swap.

- **`Detects_unplug_and_recovers_when_replugged_on_hardware`** — you unplug the USB cable, verify
  the app flips to NOT CONNECTED, then re-plug (possibly on a *different* COM port) and verify a
  clean reconnect.
- **`Triage_board_identity_unlock_reset_on_hardware`** — identify the board, verify live status +
  console burst, exercise **Unlock (`$X`)** and **Reset (realtime 0x18)**, then jog. Run once per
  board.
- **`Alarm_gating_disables_offsets_saves_on_hardware`** — induces a real `ALARM:3` on the wire
  (jog then soft-reset), verifies the Offsets editor disables and both saves are refused, then
  `$X` restores saving.
- **`Offsets_alarm_tooltable_and_g59x_clamp_verified_on_hardware`** — the per-board verification
  battery: identity + capabilities, the **G59.x clamp** (only what the firmware can write), **alarm
  gating**, **tool-table visibility** (grblHAL only), and **offsets write/readback + restore**.
This is the one to run on **each** of the four boards to confirm the board matrix behaves as the
  table above says.

## Interactive session flow (how we actually run the 4-board sweep)

1. Prompt the user which board to connect and wait — never assume a board is already connected.
2. User plugs the board and tells you its COM port.
3. Run the per-board verification with `SENDERNG_HW_PORT=<port>`.
4. Report results, then prompt to swap to the next board and repeat.

One real-world caveat encoded in the tests: **grblHAL native-USB boards (RP2040)** in a critical
alarm (hard/soft limit, e-stop, motor fault) can refuse `$X` with **error:79** — a physical reset
after clearing the cause is required to unlock them. With no limit switches wired, floating inputs
can read as tripped; clearing that float (e.g. `$5`/`$14` inversion to the normally-open state) is
what unlocks the board again.

## MPG-mode lockout bench setup (not yet hardware-verified)

The MPG lockout can be exercised on the Ethernet-connected **T41U5XBB V2.07** without an
encoder or a commercial pendant. Enable grblHAL's UART-toggled MPG mode in the firmware:

```c
#define MPG_ENABLE 2
#define MPG_STREAM 0
```

`MPG_STREAM 0` selects the board's **Ser1 (JP2)** UART when Ethernet or USB is the primary
link. On V2.07 the header is: pin 1 GND, pin 2 RX1 (Teensy pin 0), pin 3 TX1 (Teensy pin 1).
Wire a **3.3 V** USB–UART adapter with adapter TX to JP2 pin 2, adapter RX to JP2 pin 3 and
GND to pin 1, at 115200 8N1. Flash the board through its free USB port. Keep SenderNG on
the Ethernet connection.

Connect SenderNG to the controller **before** claiming MPG mode; the existing Ethernet
connection then stays up and only its UI is locked. Claiming MPG before SenderNG connects is
not part of this first bench check.

Open the adapter's serial port, send the single raw byte `0x8B` (no CR/LF), and keep the
port open. The controller should report `MPG:1`; SenderNG should show the pendant lockout.
Send `0x8B` again from the same port to release (`MPG:0`). While active, bytes from that
port act as pendant input; `$I`, `G4 P0` or a safe `$J=` jog can be used to confirm this.

V2.07 is not a V3 board: Teensy pin 28 is wired as `LIMB` (the opto-isolated B-axis limit
input), not as a TTL-mode input. A hardware-mode build (`MPG_ENABLE 1`) would require
soldering to the logic side of pin 28 and giving up that B-limit input; the Ser1 UART-toggled
setup above needs no board modification and exercises the same `MPG:1`/`MPG:0` reports.
