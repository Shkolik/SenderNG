# SenderNG ↔ ioSender — Gap Map & Checkable Plan

> This is the high-level, checkable plan for closing the gap to the original
> ioSender (`terjeio/ioSender` `master` @ `3a817cf`, plus the `foamcut` branch
> `8ea54fb`). Priorities come from `docs/ROADMAP.md`; this document is
> the umbrella view.
>
> **How to use:** tick a box when the item is *done and verified*. "Partial"
> items list exactly what exists today; finish them or explicitly mark them
> won't-fix with a note.

## Priority 0 — Real-controller plumbing (gates everything)

Nothing on a real machine works reliably until `RealGrblService` can talk to a
controller. Demo mode masks these gaps in day-to-day use.

- [x] **Status-report read loop** — `RealGrblService` now runs a background reader
      (injectable `IGrblTransport`) that feeds status reports into
      `StatusReportParser` continuously, plus a suspendable `?` poller
      (ioSender `PollGrbl` semantics). Verified on a real grbl 1.2i board @ COM6
      (live status, `$$`, `$I`). The poller runs at `PollIntervalMs` (200 ms
      default) while active and backs off to `IdlePollIntervalMs` while the
      controller is settled in Idle with fresh reports and no recent send.
      Both are exposed as **Report poll interval** / **Idle report interval**
      in App Settings → Modules → Console (defaults 200 ms / 1000 ms, saved in
      global.json beside the console display options); `MainViewModel` applies
      them to the active `RealGrblService` on connect and live when the
      settings save. grblHAL does not push input-pin changes — limit/probe
      `Pn:` bits only appear in status reports — so the idle interval bounds the
      signal-lamp lag while idle: lower it (or match the report interval) for
      faster feedback, raise it for a quieter raw console. A service-level
      `IdlePollIntervalMs` of `0` disables the back-off (uses the fast rate).

SenderNG's jog is **click-to-jog** (each button press sends one `$J=G91 …`
command); **continuous jog** (hold-to-jog with velocity-based `$J=` and
stop-on-release via 0x85 JogCancel) is now implemented (2026-09-17).
The hold is scoped to the owning pointer, so
drag-off / capture-lost ends the jog, and a disconnect or the jog panel
closing cancels an active hold.


- [x] **Full grbl handshake** (`$I` + `[OPT:...]`, grblHAL build/version
      detection) and an exposed `ControllerCapabilities` on `IGrblService`; on
      connect the axis count is pushed into the injectable `GrblInfoState` (read
      via the `GrblInfo.Current` facade) and the
      live `MachineState` so the DRO shows the board's real axes
      (ROADMAP top item). `ControllerInfoParser` reads `[VER:]` / `[AXS:]` /
      `[OPT:]` (real 1.2i output verified: axes from `[AXS:]`, tools from `[OPT:]`).
- [x] **Accessory-state parsing** — `StatusReportParser` reads the grblHAL `A:`
      accessory field into `MachineState.Flood`/`Mist`/spindle (cp. ioSender
      `GrblViewModel.cs`); classic grbl leaves them untouched.
- [x] **Connect dialog / port discovery polish** — a PortDialog-style `ConnectView`
      with three tabs (Serial: port list + refresh + baud + On-connect reset action,
      grayed when no ports; Network: raw TCP/WebSocket endpoint, enabled only when settings allow
      network connectivity; Demo: simulated controller with disclaimer, always
      available) replaces the old auto/first-port string path. The app starts
      disconnected (never in demo mode), opens the connect dialog right after
      startup, and shows an obvious "NOT CONNECTED" state until the user picks a
      mode.
- [x] **On-connect reset action (ioSender Port-dialog dropdown)** — Serial tab has
      "No action / Toggle DTR / Toggle RTS" (persisted globally). `SerialGrblTransport`
      applies the pulse right after the port opens exactly like ioSender
      `SerialStream.cs` connect code: Toggle DTR drops DTR low ~5ms then asserts it
      (resets an 8-bit Arduino bootloader on connect — needed for clean grbl start),
      Toggle RTS asserts for ESP32-style boards. Default is No action; the reset mode
      is forwarded through `RealGrblService` into the transport's `Open` so it also
      re-runs on a reconnect. Verified on hardware: the pulse path runs without error
      and stays non-destructive (this grblHAL board doesn't need it and is slow to
      re-identify after a pulse, which matches ioSender's Arduino-targeted behavior).
- [x] **Network (raw TCP / WebSocket) transport** — `TcpGrblTransport` implements
      `IGrblTransport` over a plain TCP socket for grblHAL Ethernet boards
      (`host[:port]`, default port 23); `WebSocketGrblTransport` covers boards
      flashed with the WebSocket plugin (`ws://`/`wss://`, default 80/443). Both plug into the existing
      `RealGrblService`. `NetworkAvailable` / `LastNetworkEndpoint` settings gate
      and prefill the dialog's Network tab.

## Priority 1 — Base widgets and processes (mill + foam)

The core UI widgets and the processes behind them.
Many already exist; the gaps are listed per widget.

### Done / largely done (maintained, verify occasionally)

- [x] DRO (`Modules/Fixed/DroView`) — positions + zero buttons (zero writes the
      active work offset via `G10 L20 P0`, persisted on the controller — iSender
      parity; a G92 shift would read 0 on screen but never reach Work Parameters).
- [x] Work Parameters — selecting a coordinate system in the editor activates it
      on the controller (the combo sends `G54`..`G59.x`, iSender parity), so the
      DRO zero and subsequent writes land in the row the user is looking at;
      programmatic selection (editor construction, row-rebuild fallback) never
      sends an activation. The ACTIVE system is never assumed: connect reads the
      `$G` modal dump (`[GC:...]`, fallback G54) and grblHAL's live `WCS:` report
      field, and the editor follows report-driven changes without echoing.
      After a DRO zero the app re-reads `$#` so the offsets table reflects the
      controller immediately; positions come from the controller's single reported
      position field (WPos or MPos, per `$10` bit 0) plus WCO, and the other one is
      derived controller-style (never local G-code math).
- [x] Jog widget (`Modules/Plugins/Jog`) — cross + linear axes, distances/speeds,
      foam Z/A cross, padlock. Layout is schema-driven (2026-09-07):
      crosses from the machine-type preset's
      planes, letters from the controller's `[AXS:]` report (XYUV-style boards
      display correctly), and an under-axed multi-plane machine hides its
      second plane with a status hint instead of showing a dead cross.
      Closed while a program session streams or is paused (`CanJog`, ioSender's
      `IsEnabled = !IsJobRunning` on `JogBaseControl`), including the direction
      hotkeys; a continuous jog already unwinding keeps the panel live so the
      release/cancel path is never gated away.
- [x] MPos widget (`Modules/Plugins/Mpos`) — machine-position readouts.
- [x] Outline widget (`Modules/Plugins/Outline`) — feed rate + Go perimeter; plane-aware: sweeps every sweepable carriage plane in sync (X/Y | Z/A for foam), letters from the controller. Go is closed while a program session streams or is paused (ioSender's outline panel is `IsEnabled=!IsJobRunning`).
- [x] Coolant (`Modules/Plugins/Coolant`) — Flood/Mist toggles + overrides.
- [x] Cutting (`Modules/Plugins/Cutting`) — Feed/Rapids/Speed overrides, spindle
      CW/CCW/Off + RPM input, plus the live feed/speed readout (FS: report field).
      The readout mirrors the controller (ioSender parity) — a cycle stop shows
      100% because grbl resets overrides on soft reset, an app restart shows the
      controller's *actual* overrides, and the app never invents values. While the
      machine is in a feed hold it is physically stopped, but grblHAL keeps
      reporting the programmed feed (F word × override) in FS:, so the widget
      reads 0 during Hold/Hold:0/Hold:1 and restores the live value on resume.
      Speed is not zeroed on a hold — a real spindle keeps running through one.
- [x] Program view (`Modules/Fixed/Program`) — line list with status, program
      limits panel, load/send. 2026-08-31: now backed by the engine: Open File
      runs the file through `GCodeProgram` (the same `GCodeParser` pass the
      streamer consumes) and REFUSES any file with errors (`Line n: …` dialog —
      no skip-and-load, a partial program is a different program). Streaming
      sends lines awaiting each ok via `SendProgramLineAsync` (status polls
      stay live during a run), rows show `·/@/✓/✕` with per-line error detail,
      and the run stops on the first controller rejection or Alarm (never
      skips). 2026-08-31 (single-run-surface consolidation): the in-view
      Run/Pause/Resume/Stop transport bar is gone — the cycle bar is the only
      run control, so the run stays drivable while watching the Console tab,
      and block progress reads from the status bar (`StatusBarBlocks`). The
      grid is header-aligned: vertical 1px gridlines on shared
      `44|1|28|1|1*` columns, header text matching the cells' alignment,
      zero-padded rows so the hover highlight covers the row exactly, and the
      last-sent line auto-scrolls to the vertical center so the next commands
      stay in view. 2026-09-02: the limits panel re-computes when controller
      work parameters arrive — a program loaded before connecting was computed
      with an empty emulator table (zero offsets, no G28/G30 rows), so the
      first `$#` snapshot (and every offset change after that) re-runs the
      emulator-seeded computation and re-bases the machine-coordinate moves
      (G53/G28/G30); plain work-coordinate moves are unchanged by design.
      `GCodeValidator` stays as the stateless re-validation
      probe for future edit/save work (no ioSender counterpart exists).
- [x] Console (`Modules/Fixed/Console`) — renders the controller's raw output
      with ioSender console semantics: Verbose / Filter-out-realtime /
      Show-all-realtime options (persisted), Clear button, unbounded virtualized
      history (no line cap), and
      Always-scroll-to-end autoscroll (ioSender's TextBoxUtilities semantics,
      realized on the ScrollViewer's extent change so the pin lands after the
      new text is measured rather than one line behind). Demo
      mode answers every sent command with `ok`/`error:22` on the raw stream
      (2026-08-31 — the program streamer needs responses offline), so the
      console shows command replies but no mocked status reports; connected to
      a real board it shows $I identity/options, $$ dumps,
      `[PRB:...]` and `error:` replies as sent. The proxy relays raw lines as a
      bounded replay so the console still shows the connect burst even when the
      Console tab is realized lazily after connecting. The connect dialog also
      auto-re-enumerates serial ports every second, so plugging in a controller
      revives the otherwise-grayed Serial tab without a manual refresh.
- [x] Offsets (`Modules/Fixed/Offsets` flyout) — controller-backed
      coordinate/tool-table editor: live snapshot updates, G10 write-back (G54–G59
      on classic boards, G54–G59.3 on grblHAL), and `$#` readback after writes.
      Capability-aware: only systems the firmware supports are offered, the editor
      disables itself while the controller is in Alarm, and the tool table shows
      only when the controller is grblHAL with tool slots (classic grbl 1.1 /
      1.2i forks have no `G10 L1`). Verified on all three boards (1.1h, mega5x
      1.2i, grblHAL RP2040) via the opt-in `RealGrblHardwareTests` battery —
      incl. a G10 L1 tool-table save/readback on grblHAL.
- [x] Grbl settings (`Modules/Fixed/GrblSettings`) — `$$` view/edit.
- [x] App settings (`Modules/Fixed/AppSettings`).
- [x] MDI row (editable combo + history + Send). The static signals/limits
      summary right of the Send button was removed as redundant — the signals
      panel already shows live state (the summary text never updated).
      Disabled while a program session streams or is paused (`CanSendMdi`,
      ioSender's `IsEnabled = !IsJobRunning` on `MDIControl`) so a typed motion
      line cannot be queued between program blocks; it stays available in Alarm,
      which is where `$X`/`$H` are typed. MDI is raw parser input and its modal
      words persist for the session — upstream behaves the same and restores
      nothing.
- [x] Signals panel (axis indicators + probe state).
- [x] State indicator (Idle/Run/Alarm/Hold + brush).
- [x] Cycle bar (Cycle Start / Feed Hold / Stop / Rewind) — the **only** run
      control surface (the Program view's transport bar was removed: one
      session, one control set, usable while watching the Console tab).
      Gated on the session state rather than the machine state — buttons stay
      visible and enable/disable: Start = run or resume, Hold = pause, Stop =
      hard reset while Held (the only state a reset makes sense from), Rewind
      = local rewind whenever no session is active. The session is purely
      local orchestration — it only decides *when*; the controller is still
      driven **exclusively** by the same realtime bytes
      (`0x7E`/`0x21`/`0x18`) and the G-code line stream awaiting each `ok`.
      What changed is the timing: each state transition (start/hold/resume/
      reset) issues its byte once at the right moment instead of each button
      blindly sending it — MDI without a loaded program still passes the raw
      bytes straight through. ROADMAP's "placeholder strings" note is stale
      and should be removed.

### Missing widgets (port from ioSender `CNC Controls`)

- [x] **Goto widget** (`GotoControl`/`GotoFlyoutControl`) — implemented as the
      `Plugins/Goto` flyout: G28/G30 "goto position" buttons, G28.1/G30.1
      record-reference-point buttons, numeric per-axis rows + Go
      (`G90 G0`, in the ACTIVE work coordinate system — the values the DRO shows;
      a `G53` machine move here ignored the G54..G59 offset and drove typed values
      into the machine frame, which crashed a reporter's machine into hard limits;
      the operator's G90/G91 mode is snapshotted from `$G` and restored after the
      move, so forcing G90 is not sticky),
      gated on homed state (tracked via completed `$H`; cleared on alarm/soft
      reset) AND on no program session — the whole panel is disabled while a
      program streams or is paused (`ProgramViewModel.IsRunning`), ioSender's
      `IsEnabled = !IsJobRunning` on `GotoBaseControl`, because a reference or
      coordinate move queued between program blocks is a crash the operator cannot
      see coming. The numeric rows always track the connected controller's reported
      axis count (one row per axis, like the DRO / mPos read-outs).
- [x] **Tool table → probing integration** (`ToolView`) — the Offsets flyout
      tool table is a full editor mirroring the offsets table: a **Tool**
      column with **editor-local names** (grblHAL has no name field —
      maintainer-confirmed; names persist in the profile's `Offsets` section, keyed by a
      **controller fingerprint** = the `$I` firmware identity, deliberately
      without the COM port, so byte-identical boards share names and moving a
      machine to another port keeps them), **X/Y/Z/… + tip-radius cells**
      (radius parsed from the real `[T:id|axes|radius]` `$#` field and
      round-tripped via `G10 L1 R`), **Get current position** (touch-off from
      machine position), **Clear all / Set all** (dirty rows only, names
      persisted on save), rows = **T1..N** where N = min(mode's "Visible
      tools" setting, the controller's slot count) — T0 is excluded (a no-op
      tool: `G43 H0` cancels compensation). Shown only when the controller is
      grblHAL with tool slots (classic grbl 1.1 has no `G10 L1`); the editor
      disables itself in Alarm and offers only firmware-supported systems. The
      **tool-length probe** "with tool:" selector and the **Work Parameters**
      tool strip both list **`[None, T1, T2 (name), …]`** (names in
      parentheses when saved), default **None**, slot count following the same
      VisibleTools rule; the probe stores the length via `G10 L1 Pn Z` +
      `G43 Hn`, falling back to `G43.1Z<tlo>` on None/no table. ioSender's
      standalone `ToolView` control (I/J/Q geometry, per-click writes, its
      disabled radius field) is deliberately **not** ported.
- [x] **Work parameters** — implemented as a SenderNG flyout rather than
      ioSender's right-panel group. It displays the active G54–G59/G59.x selector
      (clamped to the systems the firmware supports, so classic boards never offer
      G59.x), parsed controller work-coordinate/tool-table snapshots, tool
      selection, TLO/TLO-reference indicators, refresh, and tool-change state.
      Editable offset/tool-table write-back lives in the `Fixed/Offsets` flyout
      (G10 write + $# readback), not here.
- [x] **File actions (scoped)** (`FileActionControl`) — ioSender's strip is
      Load / Save / Close / Run; the SenderNG scope decision: **Open + Save +
      Close now**, **Run not ported**. File → Save / toolbar Save / Ctrl+S
      always goes through the **save picker, pre-filled with the current file
      name** (Save As is the default action). Rationale: with no editor there
      is no dirty document, so overwriting the source is never implied — a
      converter or transform must not silently rewrite the `.nc`/`.drl` it
      came from — and overwriting in place is one accept-click in the dialog
      when that *is* what the user wants. A picked path becomes the program's
      home (title, next prefill). When an editor (dirty flag) lands, quick
      Save can return. File → Close and the toolbar Close unload the loaded
      program (rows, limits panel, title) via the same path as the
      machine-profile switch; both are gated on a loaded program with no
      active session. Run control stays exclusively on the cycle bar, so a
      toolbar Run would duplicate it. Verified: ioSender's converters
      (Excellon `.drl`, HPGL `.plt`) are **open-file types**, not a separate
      flow — `GCode.File.Load` matches the extension, runs the converter
      (with a `JobParametersDialog` for feeds/speeds) and writes g-code into
      the loaded program; **Save persists that output**. SenderNG plan:
      converters (pure C# parsers, BSD) slot in as extra open types feeding
      the existing `GCodeProgram` pipeline and save through the same picker.
      Transform menu (Rotate/ArcsToLines/Compress/Wrap) is separate —
      operates on loaded g-code, see the transforms entry.
- [x] **Status bar parity** — the status bar shows exactly ioSender's four
      slots: Blocks (executed/total of the loaded program), Message (the live
      status/alarm line, star column), RunTime (elapsed while a cycle runs) and
      JogStep (the active jog distance). The SenderNG-only centered connection
      slot is gone — it duplicated Message's "Connected: <port>" text (ioSender
      has no such slot), so connection info flows through Message like upstream.
      All slots are fixed-width so Block/RunTime/JogStep changes never shift the
      other texts (Message absorbs the slack in the star column).

### Deferred scope noted here for completeness (do not start without asking)

- [x] **Foam functional mode** — profiles replaced the Mill/Foam mode switch;
      the per-profile machine type drives jog, plotter and Outline; continuous
      jog works on the cross incl. Together (2026-09-17).
- [x] **Home / Unlock / Reset / Check** — `$H`/`$X`/realtime Reset and the
      **Check checkbox** (`$C`, dry-run) are all bound in `MainViewModel`.
      Nothing left unbound in this area.

## Priority 2 — 3D view + advanced probing

- [x] **3D program view** — the unified plotter: one layers+tool engine
      (2D affine projection on a plain canvas — isometric + flat views,
      no 3D lib) as the Plot center tab (order 22; Program 20, Console 21,
      Plot 22, Plot 3D 23) or a flyout. Mill = XY flat + XYZ isometric (no
      XZ/YZ selector — side flats are CAM-verification views, deferred) with
      a cylinder+tip tool; laser/drag-knife = flat + tool glyph (dot /
      blade circle with direction tick); foam = two carriage layers
      (isometric loft | XY/ZA flats) with the wire as the tool. The machine
      axis-role schema from ROADMAP's "Machine physical configuration" item
      landed (2026-09-07); the plotter consumes the resolved kinematics
      (`IMachineKinematicsProvider`: planes and controller letters) and owns
      no axis mapping of its own. **A true 3D orbit view LANDED
      (2026-10-08+)** as the `SenderNG.Modules.Plotter.GL` plugin — OpenGL,
      hidden by default — so the 3D-view gap is now "orbit exists, not yet
      the unified productized layer+tool engine".
- [x] **Height-map 3D preview** — **LANDED (2026-10-12).** The probing module
      persists maps as JSON (`.hmap.json`; the legacy XML `.map` is retired) and
      publishes them through Core's `IHeightMapSource` contract
      (`HeightMapLayer` row-major samples, `NaN` = unprobed, `ZOffset`). The
      first-party plugin `SenderNG.Modules.HeightMapViewer` consumes that stream
      (never referencing Probing) and registers `IHeightMap3DRenderer`
      (`Task ShowAsync()`); the Probing widget's **3D View** action opens it,
      gated on the module's per-profile visibility. It renders the surface,
      control-point markers and X/Y/Z arrows through the shared headless engine
      `SenderNG.Modules.Common.Render` (extracted from the 3D plotter). The
      former engine gate — the **Avalonia host problem** of getting GPU output
      into a control — is closed: the plotter renders offscreen on headless
      OpenGL on every OS and blits the frame back with GPU+CPU readback
      (`src/SenderNG.Modules.Plotter.GL/Rendering/GlReadback.cs`,
      `PlotterGlView.axaml.cs`). `docs/ROADMAP.md` records this gate as
      re-opened; a future renderer could use a low-level engine with official
      C# bindings (Diligent, Apache-2.0) rendering offscreen + GPU→CPU
      readback, or native island embedding (HWND/X11) only if the viewport
      becomes a core surface. The height map is small (one grid mesh) — engine
      choice stays interchangeable behind a thin interface; scope the renderer
      when this item is picked up.
- [x] **Probe-verification preflight** (`ProbeVerify` + `ConfigControl`
      checkboxes) — **LANDED (2026-11-29):** per-profile
      `ValidateProbeConnected` (assert the probe to close a modal verification
      dialog; cancel aborts, continue-without-verification is explicit) and
      `CheckProbeStatus` (refuse to start when the controller reports the probe
      disconnected or already asserted). The verification is remembered for the
      session (`ProbeVerified`); Demo skips the asserted check because its
      simulated probe signal stays on after a touch. Checkboxes live in the
      probing panel's "Probing safety" group; demo/headless coverage in
      `ProbePreflightTests` + `ProbeViewFilterTests`.
- [x] **Pre/post macros around probe runs** (`MacroDialog`, ioSender
      `ProbingMacros`) — **LANDED (2026-11-29):** optional Core
      `IMacroCatalog` exposed by the Macro module (only when it is present,
      visible in the active profile and has runnable macros), with per-profile
      Before/After selectors in a "Probe macros" group. Pre lines run before the
      start position is captured; post lines only after the probe program
      succeeds (a failed pre/probe skips cleanup). A hidden/absent Macro module
      hides the selectors and runs nothing.
- [ ] **Multi-probe selector** (`cbxProbe`) — **researched 2026-12-17, deferred
      (low value).** Recent grblHAL (builds ~2025-05 onward) exposes additional
      probes via a `PROBES=<bits>` entry in `[NEWOPT:...]` (`1` = primary,
      `2` = toolsetter, `4` = secondary probe). Selecting one sends the built-in
      `G65 P5 Q<id>`
      macro, switching the firmware's active probe input (or a relay output via
      the `Plugins_misc` probe-relay plugin, settings `$678`/`$679`); it needs
      free auxiliary inputs/relay wiring on the board. This is firmware probe
      routing, not a software preset: SenderNG's probing profiles only hold
      parameter values (diameters, heights, feeds, distances) and cannot change
      which physical input `G38`/probe status reads, so the two do not overlap.
      The selector is hidden/useful only when the controller advertises more
      than one probe. The bench T41U5XBB could be flashed with such firmware,
      but there is little value while all probes are NO and wired in parallel
      on one input; revisit when mixed NO/NC probes or a toolsetter need
      switching. Outline for later: parse `PROBES` into
      `ControllerCapabilities`, list the probes, send `G65P5Q<id>` when idle,
      mirror the selector in Work Parameters, hide it when ≤ 1 probe.
- [ ] **Probe fixture @ G59.3** — **not implemented; control hidden; deferred
      2026-12-17 in favour of grblHAL's native `$341` tool-change probing.**
      G59.3 is grblHAL-only — classic grbl 1.1 has G54–G59 only — so this can
      never work on classic boards. ioSender's checkbox is sender-generated
      G-code, not a firmware command: home Z, rapid to the G59.3 origin
      (X/Y, then Z clamped to home Z), probe Z, then post-process the tool
      length offset from the reported offsets and return. SenderNG currently
      refuses the fixture path in `RunToolLengthAsync` before it reaches the
      builder. The `ProbeFixture` VM state and the
      `BuildToolLength(probeFixture: true)` branch already accept the G59.3
      origin/home-Z inputs and apply the home-Z clamp
      (`ProbeProgramBuilderTests` covers only the builder); what is missing is
      the VM/runner wiring, including the post-probe TLO/return semantics. But
      grblHAL now has its own G59.3 toolsetter workflow — `$341` tool-change
      modes 2/3 (manual change at G59.3 / probe toolsetter at G59.3), probing
      distance/rates `$342`–`$345`, tool-change options `$346`, and recent releases
      record whether the tool reference was probed at G59.3 — so if this is revived, align
      with the native grblHAL tool-change protocol rather than copying
      ioSender's script. Bench validation would need grblHAL with G59.3
      configured and the machine homed.
- [x] **Preview of generated probe program** before running — every probing
      tool panel has a "Show preview" checkbox + read-only textbox (ioSender
      layout); regenerates live on input changes (2026-09-05).
- [x] **Start gate on a running program** — Start is refused while a program
      session streams or is paused, read through the Core `ILoadedProgramSource`
      seam (the plugin never sees the app's view model; ioSender gates its
      wizard Start on `!IsJobRunning`, and a probe block queued between program
      blocks is a crash).
- [x] **Height-map apply completeness** — rebuilt on the token machinery
      (`GCodeTransformers.ApplyHeightMap`, 2026-09-05): feeds split at the
      map grid spacing, arcs split into sub-arcs with helix Z, G91 supported.
- [x] **Rotation apply origin** — token-level `GCodeTransformers.Rotate` with
      the in-panel origin selector (program-limits corners / center / edge
      midpoints / DRO / 0,0), probed slope converted with Atan (2026-09-05).
- [x] **"Determine X0,Y0 for right-angled workpiece"** — third left-edge probe
      computes the corner (`ProbeMath.ComputeCorner`); corner becomes work
      zero (G92/G10) and the rotation applies about it (2026-09-05).

## Priority 3 — Steppers calibration

- [x] **Stepper calibration wizard** (`StepperCalibrationWizard`) — **LANDED
      (2026-09-19):** Settings-menu module with a measured backlash step (no
      hardcoded 0.5 mm overshoot), pre-move space check, `$G` modal
      capture/restore, and a firmware-branched Stop (`0x19` grblHAL / `0x18`
      classic) shared with the cycle bar.

## Priority 4 — Everything else

Explicitly deferred per `docs/ROADMAP.md`. Tick when deliberately started.

- [ ] **Lathe wizards** (`CNC Controls Lathe`).
- [ ] **DragKnife** (`CNC Controls Dragknife`) — **researched 2026-12-17,
      deferred.** It is a File → Transform item in ioSender ("Add drag knife
      moves"), registered as an `IGCodeTransformer` and implemented in
      `DragknifeViewModel`; no firmware or controller feature is involved, and
      the scope is transformer-sized (comparable to HPGL/ArcsToLines). It
      emulates the program, collects contiguous `G1` XY runs into polylines,
      offsets each by `KnifeTipOffset` (default 1.5 mm), inserts a G2/G3 swivel
      arc at each direction change over `SwivelAngle` (20°) when the segment is
      at least `DentLength` (0.02 mm), plunges Z to `CutDepth` (−1 mm) at the
      start and retracts at the end, and passes `G0` and other tokens through;
      initial blade direction is assumed +X. Caveats in the upstream v0.45
      code: `G2/G3` tokens are passed through untouched (not offset or
      swivelled), Z words on `G1` are discarded, the retract fields exposed in
      the dialog are dead, and a trailing `G1` polyline is not flushed at the
      end of the loop. Worth doing later as a tested token-level transform
      plugin, not by blind port.
- [x] **Converters** (`CNC Converters`) — Excellon / HPGL import. **LANDED
  (2026-09-04):** module plugins — one DLL per converter discovered via the
  `Modules/` directory scan, each with its own App Settings leaf, locale
  catalog and parameters dialog ("Do not show again" → silent converts);
  app knows only the `IGCodeFileHandler` contract; `IViewFactory` hosts
  plugin dialogs.
- [x] **SD card view** — **LANDED (2026-12-13)**, greenfield rather than a port
  (`SenderNG.Modules.SdCard`): flyout listing of the controller's storage
  (`$F`/`$F+`, both `$650` listing modes), free space (`$FI`), mount-on-demand,
  download (`$F<=`), delete (`$FD=`/`$FRD=`), create folder (`$FMD=`), "show all
  file types", YModem upload over a raw byte channel, and "download to run" (loads
  into the Program tab; the operator starts it, so the sender keeps owning the
  cycle). Folders are bold and open on double-click; the `..` row navigates up.
  Catalogs in en/ru/de/es/fr. Controller-started jobs are observed, not fought: the
  cycle-bar indicator shows the file/progress and only hold, resume and stop (0x19,
  bench-verified to abort the stream and close the file) reach the machine. The
  firmware listing has no file dates, so there is no date column or date sort.
- [ ] **Camera** (`CNC Controls Camera`, AForge/V4L2) + Camera menu.
- [ ] **THC monitor / PID log** (`THCMonitorControl`, `PIDLogView`).
- [ ] **Trinamic view** (`TrinamicView`).
- [ ] **MPG** (manual pulse generator) support.
- [-] **Errors & alarms dialogs** (`ErrorsAndAlarms`, `GrblAlarmList`,
      `GrblErrorList`) — rejected as a browseable dialog: grbl errors are
      already decorated in place (`GrblErrorCodes.Decorate`, status bar,
      program-row detail) and alarms now decode inline too (2026-11-29:
      `Alarm:NN` preserved, localized `app.msg.alarmN` descriptions in the
      state tooltip, status bar and console). A separate static code list adds
      little; Help menu has About + Libraries tabs + a Modules tab surfaced
      from `IPluginInfo` metadata.
- [~] **G-code transforms menu** (`GCodeRotate`, `ArcsToLines`, `GCodeCompress`,
      `GCodeWrap`) — File → Transform submenu. **Rotate / ArcsToLines /
      Compress LANDED (2026-09-04)** in Core (`GCodeTransformers`) behind the
      File → Transform menu (Rotate… / Arcs to lines… / Compress dialogs;
      compress comment handling is a profile-scoped Program setting — the
      "strip ;-comments" middle mode was dropped because `;` lines never
      tokenize).
      **Wrap LANDED (2026-10-14):** rotary mapping (X/Y → A/B, diameter,
      Z0-at-center) with **G93 inverse-time feed switching** for combined
      moves, plus Unwrap — see ROADMAP. Probing migration
      **LANDED (2026-09-05)**: height-map apply and rotation rebuilt at this
      token level (instead of the line-based rewriting), closing the
      documented G91/arc-Z and rotation-origin limitations, plus the
      "Determine X0,Y0" corner extra.
- [x] **Localization** — ioSender ships 9 locales; SenderNG ships en/ru/fr/es/de
      JSON catalogs with per-plugin overrides and live switching — see
      `docs/localization.md`; more locales are catalog-only work.
- [x] **Raw TCP / WebSocket transports** — `TcpGrblTransport` covers raw TCP
      (grblHAL Ethernet); `WebSocketGrblTransport` covers the WebSocket-only
      firmware (`ws://`/`wss://`).

## Cross-cutting tech debt (architecture §8)

- [x] **`Grbl.cs` stubs** — resolved 2026-12-17: the unreferenced stubs and
      dead `GrblInfo` statics were removed (118 lines remain), leaving only the
      legacy types the ported engine still references (`Position`,
      `CoordinateValues`, `CoordinateSystem`, `Tool`, `Signals`,
      `GrblSetting.MaxTravelBase`, a few `GrblConstants`, and the `GrblInfo`
      facade over `GrblInfoState`). `ParseCaps` was already superseded by
      `ControllerInfoParser`; its dead `GrblCapsTests` went with it.
- [x] **`GrblInfo` static state** — resolved 2026-09-19: became a read-only
      facade over an injectable `GrblInfoState` (`GrblInfo.Current` bound to the
      DI singleton in HostSetup); no ambient write path remains, and test
      `[Collection("LegacyStatics")]` serialization is scoped to the separate
      `Machine.WorkParametersProvider` static only.- [x] **Build warnings** — the nullability cluster (CS8602/CS8600/CS8601/CS8603/
      CS8604/CS8618/CS8620/CS8622/CS8625) was swept to zero, and the follow-up
      "~18 warnings remain (mostly xUnit1031, a few CS86xx)" claim proved stale:
      a full rebuild on 2026-09-07 showed only two CS8602 in `Converters.cs`
      (the `EnumAndBoolConverter` guard didn't flow null-state into the indexer
      accesses — fixed by hoisting `values[0]` into the pattern local). The
      build is warning-free; keep it that way (architecture §9). Verified again
      by full rebuild 2026-09-17 after sweeping the CS8605 cluster in
      `PlotterLiveRunHeadlessTests.cs`, the CS1998 in `ProbeViewModelTests.cs`
      and the xUnit2013 in `ConnectViewModelTests.cs`.

## Reference matrix (ioSender → SenderNG)

| ioSender (CNC Controls) | SenderNG | Status |
| --- | --- | --- |
| DROControl / DROBaseControl | `Fixed/DroView` | done |
| MachinePositionFlyout | `Plugins/Mpos` | done (flyout) |
| OutlineControl / OutlineFlyout | `Plugins/Outline` | done (flyout) |
| JogFlyoutControl | `Plugins/Jog` | done (flyout) |
| CoolantControl | `Plugins/Coolant` | done |
| SpindleControl + FeedControl + OverrideControl | `Plugins/Cutting` | done |
| JobControl / GCodeListControl | `Fixed/Program` | done |
| ConsoleControl | `Fixed/Console` | done |
| OffsetView | `Fixed/Offsets` flyout | done (G10 write + readback) |
| GrblConfigView | `Fixed/GrblSettings` | done |
| AppConfigView | `Fixed/AppSettings` | done |
| MDIControl | MDI row (`MainWindow`) | done |
| SignalsControl / StatusControl | Signals + state indicator | done |
| LimitsControl | Program limits panel | done |
| MacroEditor / MacroExecuteControl | `Plugins/Macro` | done (flyout) |
| ProbingView + 6 tool controls | `SenderNG.Modules.Probing` (first-party plugin, runtime-discovered) | done (flyout) |
| GotoControl / GotoFlyoutControl | `Plugins/Goto` | done (flyout, homed-gated) |
| ToolView | `Fixed/Offsets` tool table + Work Parameters/Probe selectors | done — editor (names, touch-off, radius, VisibleTools) + `[None, Tx (name)]` selectors; ioSender's standalone control deliberately not ported |
| WorkParametersControl | `Fixed/WorkParameters` flyout | done (read/select; editable write-back in `Fixed/Offsets`) |
| FileActionControl | File → Open/Save/Close | P1: Save = picker pre-filled with current name (no implicit overwrite) |
| StepperCalibrationWizard | `Settings-menu` stepper-calibration module | done (2026-09-19) |
| GCodeViewer / RenderControl | `Modules/Plotter` plugin | done (2026-09-08) — flat quadrant views + iso loft, frontier coloring (P2); sibling `Modules/Plotter.GL` adds a 3D OpenGL orbit view (2026-10-08+, hidden by default). The per-plane axis mapping the plotter used to own is gone (2026-10-14): the machine profile declares the planes and the mapping follows from each axis's direction, so this no longer couples the plotter to the machine schema |
| ProbeVerify / ConfigControl / MacroDialog | probing preflight (`ProbeVerifyViewModel`, `IMacroCatalog` selectors) | done (2026-11-29) — verification/status gates + optional pre/post macros from the Macro module |
| SDCardView | `SenderNG.Modules.SdCard` (first-party plugin, runtime-discovered) | done (2026-12-13) — greenfield flyout: mount, list/navigate (flat + hierarchical), upload/download/delete, create/delete empty folder, download-to-run; controller-driven jobs are observed, not fought |
| Camera | — | deferred (P4) |
| Lathe wizards | — | deferred (P4) |
| Dragknife | — | deferred (P4) |
| Converters | `SenderNG.Modules.Excellon` + `.Hpgl` (module plugins; shared converter scaffolding in the internal `SenderNG.Shared` folder, SDK in `SenderNG.Modules.Common`) | done — open-flow dispatch by extension, per-plugin parameters + ShowDialog, Modules/ scan (see `docs/plugin-development.md`) |
| THC monitor / PID log / Trinamic | — | deferred (P4) |

## How this was produced

- ioSender `master` (`3a817cf`) inspected at `MainWindow.xaml`, `JobView.xaml`,
  `UIViewModel.cs` (sidebar/flyout registration), the `CNC Controls` widget
  inventory, and the `CNC Controls Probing` module.
- SenderNG current state read from `HostSetup.cs` (module registration),
  `MainWindow.axaml`, and each module's view/VM.
- ROADMAP/architecture items cross-referenced; stale claims (cycle bar bytes,
  Home/Unlock/Reset unbound) corrected in this plan and in the source docs.
