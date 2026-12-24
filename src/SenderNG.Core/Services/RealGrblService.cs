
/*

Copyright (c) 2018-2022 Io Engineering (Terje Io)

Copyright (c) 2026 Andrew Shkolik

All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using System.Reactive.Subjects;
using System.Linq;
using CNC.Core.Abstractions;
using SenderNG.Core.Settings;

namespace CNC.Core.Services;

/// <summary>
/// Serial grbl / grblHAL service. A dedicated background reader owns the port:
/// status reports (<c>&lt;...&gt;</c>, <c>[PRB:...]</c>) are parsed straight into
/// <see cref="MachineState"/> and emitted continuously, while line-command replies
/// (<c>ok</c>, <c>$N=...</c>) are handed to the awaiting command. A timer polls the
/// controller with the realtime '?' byte so live DRO/MPos update without user action
/// (ioSender <c>PollGrbl</c> semantics). Connect is non-blocking and the class is
/// <see cref="IDisposable"/> so the reader/poller never leak.
///
/// Transport (<see cref="IGrblTransport"/>) is injected for testability; the default
/// is <see cref="SerialGrblTransport"/> over <c>System.IO.Ports</c>.
/// </summary>
public class RealGrblService : IGrblService, IGrblSettingsProvider, IDisposable
{
    private const int DefaultBaudRate = 115200;
    private readonly BehaviorSubject<MachineState> _subject;
    private readonly BehaviorSubject<WorkParameters> _workParameters;
    private readonly Subject<string> _receivedLines = new();
    private readonly IGrblTransport _transport;
    private readonly object _gate = new();
    private readonly Queue<IMessageWaiter> _waiters = new();

    private CancellationTokenSource? _cts;
    // The consumer loop's own token, linked to the session: cancelling it pauses
    // line reading (byte-channel handover) without tearing the session down.
    private CancellationTokenSource? _readLoopCts;
    private string? _connectionTarget;
    private Task? _consumerTask;
    private Timer? _pollTimer;
    private Timer? _healthTimer;
    private volatile bool _pollerSuspended;
    // Exchanges that asked for quiet: their raw lines are not published on
    // ReceivedLines (the console). Counter, not a flag, so overlapping quiet
    // exchanges can never un-quiet each other.
    private int _quietExchanges;
    private int _byteChannelActive;
    // The channel that owns the transport: a stale channel disposed after a
    // reconnect must not tear down the new session's channel.
    private ByteChannel? _byteChannelOwner;
    // Serializes the poller's "may I write '?'" check + write with the byte
    // channel's flag change, so no poll byte can go out after the handover.
    private readonly object _handoverGate = new();
    // A poll reply ('?' -> status line) can be in flight when the byte channel
    // opens. Drain inbound bytes until the line stays quiet for one full window
    // before letting the binary protocol read (capped so a noisy line cannot
    // block the upload forever).
    private static readonly TimeSpan ByteSessionQuietWindow = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ByteSessionQuiesceLimit = TimeSpan.FromSeconds(2);
    private int _disconnecting;
    private int _pollIntervalMs = 200;
    private int _healthCheckIntervalMs = 1000;
    private int _currentPollPeriodMs;
    // Optional idle-rate control (disabled by default): when IdlePollIntervalMs
    // is set and the controller is settled in Idle with nothing sent recently,
    // the '?' poll backs off to that interval to quieten the console. grblHAL
    // does not push input-pin changes — limit/probe Pn: bits only arrive in
    // status reports — so the default keeps the fast rate: a 1.5 s idle poll
    // made the signal lamps lag up to a second and a half behind the switch.
    // Any send reverts to the fast rate immediately, and a stale report window
    // (controller stopped talking) or a non-Idle state (jog, run, hold) keeps
    // the fast rate too. Volatile so PollTick (timer thread) and SendCoreAsync
    // (caller thread) read each other's writes.
    private long _lastStatusReportTicks;
    private long _lastSendTicks;
    private static readonly TimeSpan FastActivityLingerDefault = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StatusFreshWindow = TimeSpan.FromSeconds(3);
    private TimeSpan _commandTimeout = TimeSpan.FromSeconds(60);
    // Liveness timestamp: any line the consumer reads (status report or reply)
    // slides the CommandTimeout window, so a controller that keeps talking is
    // never timed out (homing a big machine, feed hold). Written on the consumer
    // thread, read by AwaitWaiterAsync — Volatile access keeps both cheap.
    private long _lastLineReceivedTicks;
    private static readonly TimeSpan LivenessTick = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HandshakeRetryDelay = TimeSpan.FromMilliseconds(500);

    public bool IsConnected { get; private set; }

    /// <summary>The controller reports an SD file stream (see MachineState.SdStreamFile).</summary>
    public bool IsControllerJobActive => _subject.Value.SdStreamFile is not null;

    /// <summary>Identity of the current connection (serial port or network
    /// endpoint) — readable endpoint for status text. Kept from the last connect
    /// so a reconnect to the same port reports the same endpoint.</summary>
    public string ConnectionId => _connectionTarget ?? "unknown";

    /// <summary>
    /// Metadata scoping key: the <c>$I</c> firmware fingerprint (firmware,
    /// version.build, raw <c>[OPT:]</c>/<c>[AXS:]</c>) with NO endpoint — moving the
    /// machine to another COM port keeps its names, and two byte-identical
    /// boards (clones) intentionally share one set. "unknown" while the
    /// handshake is incomplete or failed (no tool table is shown then anyway).
    /// </summary>
    public string ControllerKey => Capabilities.ControllerKey;

    public event EventHandler? ConnectionChanged;

    /// <summary>Raised after the connect handshake has parsed <c>$I</c> (and the
    /// max-travel settings), and when the capabilities are cleared on disconnect.
    /// <see cref="ConnectionChanged"/> fires before this, while Capabilities is
    /// still Unknown, so capability-gated UI must use this event.</summary>
    public event EventHandler? CapabilitiesChanged;

    /// <summary>Every complete line read from the transport, before status parsing (the console renders these).</summary>
    public IObservable<string> ReceivedLines => _receivedLines;

    public IObservable<MachineState> State => _subject;

    /// <summary>Serial baud rate used on connect. Default 115200, tunable per profile.</summary>
    public int BaudRate { get; set; } = DefaultBaudRate;

    /// <summary>
    /// Serial "On connect" reset action (ioSender Port-dialog dropdown): Toggle DTR
    /// pulses the DTR line low after the port opens to reset an 8-bit Arduino
    /// bootloader; Toggle RTS does the same for ESP32-style boards. Applied by the
    /// serial transport when <see cref="ConnectAsync"/> opens the port.
    /// </summary>
    public ConnectResetMode SerialResetMode { get; set; }

    /// <summary>Capabilities from the connect-time <c>$I</c> handshake; Unknown until populated.</summary>
    public ControllerCapabilities Capabilities { get; private set; } = ControllerCapabilities.Unknown;

    /// <summary>
    /// Read-only snapshot of the controller work parameters; replaced (never
    /// mutated in place) and published on <see cref="WorkParametersChanges"/>.
    /// </summary>
    public WorkParameters WorkParameters => _workParameters.Value;

    /// <summary>Emits a fresh work-parameters snapshot on connect and whenever a
    /// bracket report (<c>[G54:..]</c>, <c>[TLO:..]</c>, tool/probe) arrives.</summary>
    public IObservable<WorkParameters> WorkParametersChanges => _workParameters;

    private readonly GrblInfoState _info;

    public RealGrblService(IGrblTransport? transport = null, GrblInfoState? info = null)
    {
        _info = info ?? new GrblInfoState();
        _transport = transport ?? new SerialGrblTransport();
        _subject = new BehaviorSubject<MachineState>(new MachineState());
        _workParameters = new BehaviorSubject<WorkParameters>(WorkParameters.CreateDefault(3));
    }

    /// <summary>Status-poll interval in ms (≥50). Tuned by tests; shown for visibility.</summary>
    public int PollIntervalMs
    {
        get => _pollIntervalMs;
        set => _pollIntervalMs = Math.Max(50, value);
    }

    /// <summary>
    /// Opt-in back-off '?'-poll interval in ms used while the controller is Idle
    /// and nothing was sent recently. 0 (default) disables the back-off — the
    /// poll stays at <see cref="PollIntervalMs"/> so limit/probe (<c>Pn:</c>)
    /// changes reach the signal LEDs within one poll period, since grblHAL only
    /// reports input state when polled. Set a larger value for a quieter console
    /// (jog, run, hold, a pending send or a controller that stopped reporting
    /// always keep the fast rate). The app supplies this from the Console
    /// module's "Idle report interval" setting (default 1000 ms).
    /// </summary>
    public int IdlePollIntervalMs { get; set; }

    /// <summary>How long after an app send the poller keeps the fast rate even
    /// though the controller already shows Idle (lets the DRO catch the reply's
    /// position change, e.g. MDI G92).</summary>
    public TimeSpan FastActivityLinger { get; set; } = FastActivityLingerDefault;

    /// <summary>Current '?'-timer period in ms — fast or backed-off. Exposed for
    /// tests so the back-off logic is asserted deterministically instead of by
    /// counting bytes.</summary>
    public int CurrentPollPeriodMs => _currentPollPeriodMs;

    /// <summary>
    /// How often the transport-health watchdog runs (≥100 ms). While connected it
    /// asks the transport whether the port/socket is still present and flips to
    /// NOT CONNECTED when it isn't — catching unplugs that don't surface as a
    /// read/write exception (e.g. a removed USB-serial COM port).
    /// </summary>
    public int HealthCheckIntervalMs
    {
        get => _healthCheckIntervalMs;
        set => _healthCheckIntervalMs = Math.Max(100, value);
    }

    /// <summary>
    /// The SILENCE window for a pending command: how long <see cref="SendAsync"/>
    /// waits for a reply when the controller stops talking entirely. It is NOT a
    /// deadline from the write — any inbound line (a status report, a
    /// work-parameter dump line) slides the window to now+<see cref="CommandTimeout"/>,
    /// and while the machine is paused (Hold feed hold / Door safety door) the
    /// deadline is disabled outright. So long-running commands like <c>$H</c>
    /// (homing a large slow machine can take many minutes) or a feed hold of any
    /// length can never hit a spurious timeout; a genuinely silent controller
    /// (hung, lost command) still fails after one window. The await is fully
    /// async (no UI blocking); disconnects cancel it immediately via the token.
    /// Floored at two status-poll intervals so a short configured window can't
    /// race the poller.
    /// </summary>
    public TimeSpan CommandTimeout
    {
        get => _commandTimeout;
        set => _commandTimeout = value > TimeSpan.Zero ? value : TimeSpan.FromSeconds(60);
    }

    public async Task ConnectAsync(string port)
    {
        if (IsConnected)
        {
            // A previous session may have left a stale "connected" flag when a
            // disconnect didn't surface as an exception. If the transport reports
            // the connection is actually gone, reset first so we reconnect fresh
            // instead of silently no-op'ing.
            if (_transport is IPortPresenceCheck present && !present.IsPortPresent())
                HandleDisconnect();
            else
                return;
        }

        await _transport.OpenAsync(port, BaudRate, SerialResetMode);
        _connectionTarget = port;
        IsConnected = true;
        // Fresh session: never carry the previous board's capabilities into a new
        // handshake (a silent target would otherwise look like the old controller).
        Capabilities = ControllerCapabilities.Unknown;
        ClearPositionsKnown();
        ClearMpgMode();
        ConnectionChanged?.Invoke(this, EventArgs.Empty);

        // Capture the session in a local before handing it to the pool: the
        // lambda body would otherwise read the _cts field when it eventually
        // runs, and after a fast reconnect that is the *next* session's token —
        // the old reader would then police the new session.
        var session = new CancellationTokenSource();
        _cts = session;
        StartConsumer(session);

        // The DTR-at-open reset reboots Arduino-style boards through their AVR
        // bootloader; writing ANY bytes during the bootloader window can stall the
        // controller (Optiboot consumes them as programming protocol and never
        // starts grbl — verified on a Mega 2560: early '?'/$I writes left it
        // silent until a fresh reset). So hold ALL writes until the boot banner
        // appears (or a bounded timeout for controllers that don't reset — e.g.
        // an already-running board or TCP, which never prints a banner here).
        if (_transport.ResetsOnOpen)
            await WaitForBootBannerAsync();

        await StartPolling(port);
        StartHealthWatch();

        // Identify the controller so UI can adapt to its capabilities. A controller
        // that answers $I is connected; one that never identifies itself within the
        // window below is treated as a failed connection (a port can open with no
        // controller behind it). Retry: a freshly booted board (right after a re-plug
        // or an On-connect DTR reset) can drop the first $I while its UART/boot banner
        // settles — that left the DRO at the default 3 axes until a later reconnect.
        // Each attempt is a fresh exchange; the loop stops as soon as the board
        // identifies itself. A DTR-reset board gets a bounded boot window (10 s); a
        // transport that does not reset (TCP) has no boot to wait for and gets 4 s.
        // Silence after the window is a failed connect below, not a dead-but-
        // "connected" session.
        var handshakeDeadline = DateTime.UtcNow.AddSeconds(_transport.ResetsOnOpen ? 10 : 4);
        var sawInfoLines = false;
        try
        {
            while (DateTime.UtcNow < handshakeDeadline && !_cts.IsCancellationRequested)
            {
                var infoLines = await GetInfoLinesAsync(port);
                sawInfoLines |= infoLines.Count > 0;
                // Keep the best identification seen across attempts: a board that
                // answers the first $I and then falls silent must not be downgraded
                // to Unknown by the empty retry.
                if (infoLines.Count > 0)
                    Capabilities = ControllerInfoParser.ParseInfo(infoLines);
                // A boot banner alone ("Grbl 1.1h ['$' for help]") is not a complete
                // handshake: the DTR-at-open reset reboots Arduino-style boards, and
                // a $I sent while the UART is still initializing is dropped. The
                // banner makes ParseInfo report Known, so keep retrying until we
                // actually collect $I reply lines ([VER:]/[OPT:]/[AXS:]/firmware).
                // A boot [MSG:...] line doesn't count either — it precedes the reply.
                if (Capabilities.IsKnown &&
                    infoLines.Any(l => l.StartsWith('[') && !l.StartsWith("[MSG:")))
                    break;

                var remaining = handshakeDeadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    break;
                await Task.Delay(
                    remaining < HandshakeRetryDelay ? remaining : HandshakeRetryDelay,
                    _cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Disconnected mid-handshake; reconnect will retry from scratch.
            Capabilities = ControllerCapabilities.Unknown;
        }
        catch
        {
            Capabilities = ControllerCapabilities.Unknown;
        }

        // A connection can open without a controller behind it: a Bluetooth COM port
        // with no device, the wrong baud rate, or a TCP endpoint that accepts the
        // socket but speaks nothing (wrong address/port, controller in DHCP mode).
        // Nothing identified itself, so tear the session down and report a failed
        // connect instead of leaving a dead "connected" UI. The two-second write
        // bound in the serial transport keeps this path short.
        if (!sawInfoLines && !Capabilities.IsKnown)
        {
            Disconnect();
            throw new TimeoutException(_transport.ResetsOnOpen
                ? $"No response from the controller at '{port}'. Check the port, the baud rate and that the board is running grbl."
                : $"No response from the controller at '{port}'. Check the address and port, and whether the controller is configured for Static IP.");
        }

        // ioSender's connect sequence follows $I with a $# (NGC work parameters)
        // exchange — the [G54:..]..[G92:..]/[TLO:..]/[PRB:..] dump that shows in
        // the console. Best-effort and non-fatal, exactly like the $I handshake:
        // the lines are published on the raw stream so the console shows them;
        // the parser ignores them (no MachineState fields map to work offsets yet).
        try
        {
            // Work-parameter lines are parsed below after capabilities are applied.
        }
        catch (OperationCanceledException)
        {
            // Disconnected mid-handshake; reconnect retries from scratch.
        }
        catch
        {
            // Non-fatal: $# is a console nicety, not required to connect.
        }

        try
        {
            var parameters = WorkParameters.Parse(await GetWorkParameterLinesAsync(port),
                Capabilities.NumAxes, Capabilities.NumTools);
            // The $G modal dump ([GC:G0 G54 ...]) is the authoritative source for
            // the ACTIVE coordinate system — never assume G54 (ioSender parses the
            // same dump). The DRO zero (G10 L20 P0) and the offsets editor follow it.
            parameters.ActiveCoordinateSystem = await ReadActiveCoordinateSystemAsync() ?? "G54";
            _workParameters.OnNext(parameters);
        }
        catch
        {
            _workParameters.OnNext(
                WorkParameters.CreateDefault(Capabilities.NumAxes, Capabilities.NumTools));
        }

        // Push the discovered axis count into the injected GrblInfoState (the
        // gcode parser, expressions, jog, Goto and Outline read it via
        // GrblInfo.Current) and into the live machine state so the DRO/signals
        // grow to the board's real axes.
        ApplyCapabilities();

        // Max travel ($130+): the continuous-jog distance source (ioSender's
        // MaxTravel). Best-effort like the rest of the handshake — a board that
        // doesn't answer $$ leaves MaxTravel empty and continuous jog stays gated
        // off until reconnect.
        try
        {
            var travel = new double[Math.Max(1, Capabilities.NumAxes)];
            foreach (var line in await GetSettingLinesAsync(TimeSpan.FromSeconds(1.5)))
            {
                if (GrblSettingsParser.ParseValueLine(line) is not { } parsed)
                    continue;
                var axis = parsed.Id - (int)CNC.Core.GrblSetting.MaxTravelBase;   // 130 → 0
                if (axis >= 0 && axis < travel.Length
                    && double.TryParse(parsed.Value, System.Globalization.CultureInfo.InvariantCulture, out var v)
                    && v > 0)
                    travel[axis] = v;
            }
            if (travel.Any(t => t > 0))
                Capabilities = Capabilities with { MaxTravel = travel };
        }
        catch
        {
            // Non-fatal: continuous jog stays gated off.
        }

        // The identity/capabilities ($I, [AXS:], NumTools, MaxTravel) are now
        // final for this session. This is the event capability-gated UI waits for.
        CapabilitiesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Wait (bounded) for the controller's boot banner on the raw-line stream,
    /// e.g. "Grbl 1.1h ['$' for help]" or "grblHAL 1.1f ['$' or '$HELP' for help]".
    /// The banner proves grbl is up and its UART is accepting commands; writing
    /// before it appears can be dropped (boot race) or worse, consumed by an AVR
    /// bootloader. Boards that don't reset on open (already booted, TCP) print
    /// nothing and just pay the bounded wait.
    /// </summary>
    private async Task WaitForBootBannerAsync()
    {
        try
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = _receivedLines.Subscribe(line =>
            {
                if (line.StartsWith("Grbl", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("grblHAL", StringComparison.OrdinalIgnoreCase))
                    tcs.TrySetResult();
            });
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3), _cts!.Token);
        }
        catch (TimeoutException)
        {
            // No banner — the controller didn't reset (already running) or prints
            // nothing; proceed with the normal handshake.
        }
        catch (OperationCanceledException)
        {
            // Disconnected while waiting.
        }
    }

    private async Task StartPolling(string port)
    {
        // Brief handshake wait: let the controller settle, then begin the ? poll.
        try
        {
            await Task.Delay(100, _cts!.Token);
        }
        catch (OperationCanceledException) { }

        if (_cts is null || _cts.IsCancellationRequested)
            return;

        _currentPollPeriodMs = _pollIntervalMs;
        _pollTimer = new Timer(_ => PollTick(), null, 0, _pollIntervalMs);
    }

    /// <summary>Retarget the '?' timer (due immediately, new period).
    /// <see cref="Timer.Change"/> is thread-safe; PollTick (timer thread) can
    /// race Disconnect (which disposes the timer) — take a null-safe local and
    /// swallow the resulting ObjectDisposedException.</summary>
    private void SetPollRate(int intervalMs)
    {
        _currentPollPeriodMs = intervalMs;
        var timer = _pollTimer;
        if (timer is null)
            return;
        try
        {
            timer.Change(0, intervalMs);
        }
        catch (ObjectDisposedException)
        {
            // Disconnect disposed the timer concurrently; no further ticks anyway.
        }
    }

    /// <summary>
    /// Watchdog that asks the transport whether the connection is still physically
    /// present while we're connected. Catches unplugs that reads/writes never
    /// surface as exceptions (e.g. a removed USB-serial COM port on Windows).
    /// </summary>
    private void StartHealthWatch()
    {
        _healthTimer?.Dispose();
        _healthTimer = new Timer(_ => CheckHealth(), null, _healthCheckIntervalMs, _healthCheckIntervalMs);
    }

    private void CheckHealth()
    {
        var session = _cts;
        if (!IsConnected || session is null)
            return;
        if (_transport is IPortPresenceCheck present && !present.IsPortPresent())
            HandleDisconnect(session);
    }

    private void PollTick()
    {
        var session = _cts;
        if (_pollerSuspended || !IsConnected || session?.IsCancellationRequested == true)
            return;

        // A cancelled bulk reply is drained by its abandoned waiter; if the
        // terminal line never comes (reset/alarm flush) drop it so later commands
        // are not blocked behind it and the console echo is restored.
        DrainOverdueWaiter();

        // Idle back-off: keep the fast rate while anything may be in motion or
        // about to happen — non-Idle states, a send in the last linger window,
        // or a controller that hasn't reported for StatusFreshWindow (assume the
        // worst, poll fast to find out). Only a settled Idle with fresh reports
        // and no recent send gets the slow rate.
        var now = DateTime.UtcNow;
        var reportFresh = now - new DateTime(Volatile.Read(ref _lastStatusReportTicks), DateTimeKind.Utc) < StatusFreshWindow;
        var recentlySent = now - new DateTime(Volatile.Read(ref _lastSendTicks), DateTimeKind.Utc) < FastActivityLinger;
        var idle = _subject.Value.Status.StartsWith("Idle", StringComparison.OrdinalIgnoreCase)
                   && reportFresh
                   && !recentlySent;
        var idlePeriod = IdlePollIntervalMs > 0 ? IdlePollIntervalMs : _pollIntervalMs;
        var targetPeriod = idle ? idlePeriod : _pollIntervalMs;
        if (targetPeriod != _currentPollPeriodMs)
            SetPollRate(targetPeriod);

        // Re-check right before writing: a byte-channel handover may have started
        // after the guard at the top of this tick; a '?' inside a binary frame
        // would corrupt the transfer. The handover sets its flag under this same
        // gate, so there is no gap between the check and the write.
        lock (_handoverGate)
        {
            if (_pollerSuspended || Volatile.Read(ref _byteChannelActive) != 0)
                return;

            try
            {
                _transport.WriteByte(0x3F); // '?' - realtime status request
            }
            catch
            {
                // A failed status write can be a transient adapter hiccup; only treat
                // it as a disconnect when the transport confirms the connection is gone.
                if (_transport is IPortPresenceCheck present && !present.IsPortPresent())
                    HandleDisconnect(session);
            }
        }
    }

    /// <summary>
    /// Spontaneous transport failure (reader hit an error, the poll watchdog found
    /// the port/socket gone, or ConnectAsync detected a stale dead session).
    /// Flips the app to NOT CONNECTED and tears the session down; safe to call from
    /// the reader or timer threads, and idempotent via the <see cref="IsConnected"/> guard.
    /// </summary>
    /// <param name="session">
    /// The session the caller observed while reaching its verdict, or <c>null</c>
    /// for a caller that is acting on current state (the user-facing
    /// <see cref="Disconnect"/> path and ConnectAsync's stale-session reset).
    /// </param>
    /// <remarks>
    /// The session guard closes a TOCTOU that surfaced as a flaky
    /// <c>Reconnect_after_disconnect_restores_connection</c>: a health or poll
    /// tick from the <em>previous</em> connection could pass its
    /// <see cref="IsConnected"/> check and observe the port as absent, then be
    /// descheduled; by the time it resumed, the operator had reconnected, and the
    /// stale verdict tore the brand-new session down — <see cref="SendAsync"/>
    /// then failed with "Not connected." only under load, never in isolation.
    /// A verdict belongs to the session that produced it.
    /// </remarks>
    private void HandleDisconnect(CancellationTokenSource? session = null)
    {
        if (!IsConnected)
            return;
        if (session is not null && !ReferenceEquals(_cts, session))
            return; // stale observer: the session it judged is already gone
        Disconnect();
    }

    /// <summary>
    /// Reflect the connect-time <c>$I</c> capabilities into the injected
    /// <see cref="GrblInfoState"/> (axis count, grblHAL flag) and into the live
    /// <see cref="MachineState"/> so the DRO and signals show the board's real
    /// axes. Runs best-effort after the handshake; classic grbl that omits $I
    /// keeps the defaults.
    /// </summary>
    private void ApplyCapabilities()
    {
        if (!Capabilities.IsKnown || Capabilities.NumAxes <= 0)
            return;

        try
        {
            _info.IsGrblHAL = Capabilities.IsGrblHAL;

            // Axis letters follow the same connect lifecycle as the count: a
            // board reporting [AXS:n:letters] remaps them (foam boards flashed
            // XYUV), one that doesn't resets to the conventional default — per
            // connect, so switching boards never leaks the previous letter set.
            // Set BEFORE NumAxes (the previous static setter rebuilt derived
            // fields from the letters via AxisIndexToLetter). The length check
            // is belt-and-braces (the parser already drops mismatched letter
            // lists).
            _info.AxisLetters =
                Capabilities.AxisLetters.Length == Capabilities.NumAxes
                    ? Capabilities.AxisLetters
                    : GrblInfo.DefaultAxisLetters;
            _info.NumAxes = Capabilities.NumAxes;

            // Grow the live state so users immediately see the extra axes and
            // WPos/MPos arrays are sized to hold all reported positions, and seed
            // the signals the controller reports as available (ioSender's
            // OptionalSignals) so the signals panel gates its optional LEDs.
            lock (_gate)
            {
                if (_subject.Value.NumAxes != Capabilities.NumAxes)
                {
                    _subject.OnNext(new MachineState(Capabilities.NumAxes)
                    {
                        OptionalSignals = Capabilities.OptionalSignals,
                        IsMpgActive = _subject.Value.IsMpgActive,
                    });
                }
                else if (_subject.Value.OptionalSignals != Capabilities.OptionalSignals)
                {
                    _subject.Value.OptionalSignals = Capabilities.OptionalSignals;
                    _subject.OnNext(CloneOf(_subject.Value));
                }
            }
        }
        catch
        {
            // Non-fatal: capabilities remain available on the property either way.
        }
    }

    /// <summary>
    /// Suspend the '?' poller while a multi-line metadata exchange ($$/$I/$#/
    /// $ES/$EG/$SED) is in flight (ioSender PollGrbl.Suspend/Resume semantics).
    /// Single sends ($H, MDI) do NOT suspend: their status reports are the
    /// liveness channel the silence-based CommandTimeout slides on, and the
    /// consumer loop already routes reports away from the reply FIFO. Resumed
    /// even on failure via a finally guard.
    /// </summary>
    private PollScope SuspendPolling()
    {
        _pollerSuspended = true;
        return new PollScope(this);
    }

    private void ResumePolling()
    {
        _pollerSuspended = false;
    }

    /// <summary>
    /// Wait for <paramref name="waiter"/> to complete. The deadline is
    /// silence-based: ANY inbound line (a status report included) slides it to
    /// now+<paramref name="timeout"/>, and while the machine is paused
    /// (Hold/Door) the deadline is disabled entirely — a controller that is
    /// alive and talking (homing a large machine, parked on a feed hold) is
    /// never timed out, while a genuinely silent one (no line of any kind for
    /// the window) still fails fast. On timeout/cancel the waiter is removed
    /// from the FIFO queue so a hung exchange can't poison the reader and
    /// starve every later command (ioSender would reset the port here).
    /// </summary>
    private async Task AwaitWaiterAsync(ReplyWaiter waiter, TimeSpan timeout, CancellationToken ct,
        bool abandonOnCancel = false)
    {
        // Never race the poller: if a configured silence window is shorter than
        // the poll period, reports can't arrive in time to slide it. Floor the
        // window at two poll intervals.
        var window = timeout.TotalMilliseconds >= 2 * _pollIntervalMs
            ? timeout
            : TimeSpan.FromMilliseconds(2 * _pollIntervalMs);
        var deadline = DateTime.UtcNow.Add(window);
        try
        {
            while (true)
            {
                // Task.WhenAny below never observes the delay's cancellation, so the
                // caller's token has to be checked explicitly or a cancel would only
                // surface when the reply (or the timeout) arrives.
                ct.ThrowIfCancellationRequested();

                if (waiter.Task.IsCompleted)
                {
                    await waiter.Task; // propagate faults, if any
                    return;
                }

                if (IsPausedState())
                {
                    // Feed hold / safety door park the controller: grbl replies
                    // only after the operator resumes, and a pause is
                    // operator-paced by definition. Just wait for the reply (or
                    // cancellation); the deadline logic resumes once the state
                    // leaves Hold/Door (this loop re-checks every tick).
                    await Task.WhenAny(waiter.Task, Task.Delay(LivenessTick, ct));
                    continue;
                }

                var lastLineTicks = Volatile.Read(ref _lastLineReceivedTicks);
                if (lastLineTicks > 0)
                {
                    var slid = new DateTime(lastLineTicks, DateTimeKind.Utc).Add(window);
                    if (slid > deadline)
                        deadline = slid;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException(
                        "Timed out waiting for the controller reply (no line received within the CommandTimeout window).");

                var delay = remaining < LivenessTick ? remaining : LivenessTick;
                await Task.WhenAny(waiter.Task, Task.Delay(delay, ct));
            }
        }
        catch (TimeoutException)
        {
            // Drop it wherever it sits so subsequent commands get served and a stale
            // waiter cannot consume their reply.
            RemoveWaiter(waiter);
            waiter.TryComplete();
            throw;
        }
        catch (Exception ex) when (!IsConnected)
        {
            // The controller disconnected (spontaneously or via Disconnect) while the
            // command was in flight. Whether the waiter was faulted first or the token
            // cancellation won the race, surface a clear message instead of a bare
            // TaskCanceledException. IsConnected is set false at the very start of
            // Disconnect, so this branch is deterministic.
            if (ex is InvalidOperationException)
                throw;
            throw new InvalidOperationException("Controller disconnected.", ex);
        }
        catch (OperationCanceledException)
        {
            // The CALLER's token cancelled the exchange (e.g. the program streamer
            // aborted on alarm/stop), while the connection is still up. Drop the
            // waiter like the timeout path does, so a reply that may never arrive
            // (grbl flushes its buffer into Alarm) can't poison the FIFO and starve
            // later commands (e.g. $X after an aborted run).
            //
            // But a cancelled BULK reply (file dump, listing) keeps streaming: keep
            // the waiter at the head, marked abandoned, so the tail and its terminal
            // line are consumed here instead of being misread by the next command.
            // The poller force-drops it if the terminal line never arrives.
            if (abandonOnCancel && IsConnected && !waiter.Task.IsCompleted)
                waiter.Abandon(DateTime.UtcNow.Add(_commandTimeout));
            else
            {
                RemoveWaiter(waiter);
                waiter.TryComplete();
            }
            throw;
        }
    }

    /// <summary>Hold (feed hold) and Door (safety door open) physically park the
    /// controller: grbl stops processing commands and won't reply until the
    /// pause ends. A timeout while paused is nonsense — the operator paces it.</summary>
    private bool IsPausedState()
    {
        var status = _subject.Value.Status;
        return status.StartsWith("Hold", StringComparison.OrdinalIgnoreCase) ||
               status.StartsWith("Door", StringComparison.OrdinalIgnoreCase);
    }

    private readonly struct PollScope : IDisposable
    {
        private readonly RealGrblService _svc;
        public PollScope(RealGrblService svc) => _svc = svc;
        public void Dispose() => _svc.ResumePolling();
    }

    public Task SendAsync(string line)
    {
        if (_cts is null)
            throw new InvalidOperationException("Not connected.");
        ThrowIfControllerJobActive();
        ThrowIfByteChannelActive();
        // The poller stays active: grbl answers '?' as a realtime command even
        // while executing $H or a long MDI move, and those status reports are
        // what keep the silence-based CommandTimeout from firing spuriously.
        return SendCoreAsync(line, _cts.Token, throwOnError: true);
    }

    /// <summary>
    /// Streaming send: like <see cref="SendAsync"/>, keeps the '?' poll running
    /// so the DRO/state stay live during a file run (single sends keep it too).
    /// Safe because the consumer loop parses status reports and continues BEFORE
    /// serving the reply FIFO — poll replies can never be captured as command
    /// replies. Returns the controller's raw reply ("ok" / "error:NN") — the
    /// streamer marks the failing line with the exact text and aborts. Throws on
    /// disconnect. The caller's token (linked with the service's) aborts the
    /// wait immediately on alarm/stop, self-healing the FIFO.
    /// </summary>
    public async Task<string> SendProgramLineAsync(string line, CancellationToken cancellationToken = default)
    {
        if (_cts is null)
            throw new InvalidOperationException("Not connected.");
        ThrowIfControllerJobActive();
        ThrowIfByteChannelActive();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var reply = await SendCoreAsync(line, linked.Token, throwOnError: false);
        // ioSender re-requests the work parameters on error, so the offsets
        // editor reflects the authoritative board state after a rejected line.
        if (IsErrorReply(reply))
            _ = RefreshWorkParametersAfterErrorAsync();
        return reply;
    }

    /// <summary>
    /// Multi-line command exchange for callers that own a command's whole reply
    /// (file listings, dumps, mount info). Reuses the reader's FIFO, so status
    /// reports keep being parsed and can never be mistaken for reply lines, and
    /// keeps the poll running (the private metadata exchanges suspend it — a
    /// listing should not freeze the DRO). The terminal line is returned rather
    /// than thrown: an <c>error:64</c> here means "the card is not mounted", not
    /// "the transport broke".
    /// </summary>
    public async Task<GrblExchangeResult> ExchangeAsync(
        string command,
        Func<string, bool> isLast,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        bool quiet = false)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(isLast);

        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");

        // While a controller job streams, grblHAL drops non-realtime input without a
        // reply: refuse locally instead of hanging on the silence timeout. A raw byte
        // session owns the stream, so an ASCII command would corrupt it.
        ThrowIfControllerJobActive();
        ThrowIfByteChannelActive();

        // Same liveness/back-off nudge as a normal send: the command may start
        // work, so revert the '?' poll to the fast rate.
        Volatile.Write(ref _lastSendTicks, DateTime.UtcNow.Ticks);
        if (_currentPollPeriodMs != _pollIntervalMs)
            SetPollRate(_pollIntervalMs);

        var lines = new List<string>();
        string terminal = string.Empty;
        ReplyWaiter? waiter = null;
        waiter = new ReplyWaiter
        {
            // Collect until the predicate names the terminal line; that line is the
            // controller's verdict and is returned separately.
            OnLine = line =>
            {
                if (isLast(line))
                {
                    terminal = line;
                    return true;
                }
                // An abandoned waiter keeps consuming the reply after a cancel so
                // the next command cannot misread its tail; those lines are dropped.
                if (waiter?.Abandoned != true)
                    lines.Add(line);
                return false;
            },
        };
        // A cancelled bulk transfer keeps the controller busy: wait for its tail to
        // drain before writing, so the command is not fed into a controller that is
        // still pushing a dump out of its buffer.
        await WaitWhileDrainingAsync(cancellationToken);
        if (quiet)
        {
            waiter.HoldQuiet();
            Interlocked.Increment(ref _quietExchanges);
        }
        lock (_gate) _waiters.Enqueue(waiter);
        try
        {
            try
            {
                await _transport.WriteLineAsync(command);
            }
            catch
            {
                // The command never reached the controller, so no reply is coming:
                // drop the waiter instead of poisoning the FIFO for every later send.
                RemoveWaiter(waiter);
                waiter.TryComplete();
                throw;
            }

            var cts = _cts ?? throw new InvalidOperationException("Command exchange requires a started service");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
            // Bulk replies (listings, dumps) keep streaming after the caller gives
            // up: drain them instead of letting the next command misread the tail.
            await AwaitWaiterAsync(waiter, timeout ?? _commandTimeout, linked.Token, abandonOnCancel: true);

            return new GrblExchangeResult(lines, terminal);
        }
        finally
        {
            // An abandoned waiter keeps its quiet hold until the drain completes
            // (reader, or the poller's deadline) — otherwise the rest of a
            // cancelled dump would flood the console.
            if (!waiter.Abandoned && waiter.TryReleaseQuiet())
                Interlocked.Decrement(ref _quietExchanges);
        }
    }

    /// <summary>
    /// grblHAL's SD plugin drops every non-realtime host byte while it streams a
    /// file from its own storage — without an <c>ok</c> or an <c>error</c>, so a
    /// send would otherwise hang until the silence timeout. Refuse locally with a
    /// clear message; the cycle bar's hold/resume/reset are realtime bytes and
    /// still reach the controller.
    /// </summary>
    private void ThrowIfControllerJobActive()
    {
        if (_subject.Value.SdStreamFile is not null)
            throw new InvalidOperationException(
                "The controller is running its own file job; only hold, resume and stop are available.");
    }

    /// <summary>The FIFO head when it is an abandoned reply still being drained.</summary>
    private ReplyWaiter? DrainingHead()
    {
        ReplyWaiter? draining = null;
        lock (_gate)
        {
            if (_waiters.TryPeek(out var head) && head is ReplyWaiter { Abandoned: true } waiter)
                draining = waiter;
        }
        return draining;
    }

    /// <summary>
    /// Blocks a new command while the controller is still finishing a cancelled
    /// bulk reply (a dump can be megabytes), so its bytes are not fed into a busy
    /// controller. Bounded by the abandoned waiter's drain deadline.
    /// </summary>
    private async Task WaitWhileDrainingAsync(CancellationToken ct)
    {
        while (true)
        {
            var draining = DrainingHead();
            if (draining is null)
                return;
            if (DateTime.UtcNow >= draining.DrainDeadline)
            {
                DrainOverdueWaiter();
                continue;
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Force-drops an abandoned head waiter whose drain deadline passed.</summary>
    private void DrainOverdueWaiter()
    {
        var draining = DrainingHead();
        if (draining is null || DateTime.UtcNow < draining.DrainDeadline)
            return;

        RemoveWaiter(draining);
        draining.TryComplete();
        if (draining.TryReleaseQuiet())
            Interlocked.Decrement(ref _quietExchanges);
    }

    /// <summary>
    /// Removes a waiter by reference, wherever it sits in the FIFO. Every removal
    /// path goes through this so a concurrent drain/timeout/disconnect cannot make
    /// the consumer dequeue a different waiter and shift every later reply.
    /// </summary>
    private bool RemoveWaiter(IMessageWaiter waiter)
    {
        lock (_gate)
        {
            if (_waiters.Count == 0)
                return false;

            if (ReferenceEquals(_waiters.Peek(), waiter))
            {
                _waiters.Dequeue();
                return true;
            }

            var kept = _waiters.Where(entry => !ReferenceEquals(entry, waiter)).ToArray();
            if (kept.Length == _waiters.Count)
                return false;

            _waiters.Clear();
            foreach (var entry in kept)
                _waiters.Enqueue(entry);
            return true;
        }
    }

    private void ThrowIfByteChannelActive()
    {
        if (Volatile.Read(ref _byteChannelActive) != 0)
            throw new InvalidOperationException("A raw byte session is in progress.");
    }

    /// <summary>
    /// Hands the read side over to a binary protocol (YModem). The poller is
    /// suspended and the line reader stopped (and awaited) so exactly one owner
    /// reads the transport; disposing the channel restores both and asks for a
    /// fresh status report so the DRO recovers immediately. Refused while a
    /// command is pending — its reply would be eaten by the caller. Before
    /// returning it drains the line until quiet: a '?' written just before the
    /// handover can still produce a status report, and that report must not be
    /// read as the first binary reply.
    /// </summary>
    public async Task<IGrblByteChannel?> OpenByteChannelAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected || _cts is null)
            throw new InvalidOperationException("Not connected.");
        ThrowIfControllerJobActive();
        if (_transport is not IGrblByteTransport byteTransport)
            return null;
        lock (_handoverGate)
        {
            if (Interlocked.CompareExchange(ref _byteChannelActive, 1, 0) != 0)
                throw new InvalidOperationException("A raw byte session is already in progress.");
        }

        lock (_gate)
        {
            if (_waiters.Count > 0)
            {
                Interlocked.Exchange(ref _byteChannelActive, 0);
                throw new InvalidOperationException(
                    "Cannot start a raw byte session while a command is waiting for its reply.");
            }
        }

        lock (_handoverGate)
            _pollerSuspended = true;
        var readLoop = _readLoopCts;
        readLoop?.Cancel();
        var consumer = _consumerTask;
        if (consumer is not null)
        {
            try
            {
                await consumer.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A reader wedged on a dead port. Fail closed: returning a channel now
                // would leave two readers on one transport (binary bytes eaten by the
                // line reader, replies lost). Restore the flags and report the port
                // as unusable instead.
                Interlocked.Exchange(ref _byteChannelActive, 0);
                _pollerSuspended = false;
                readLoop?.Dispose();
                if (ReferenceEquals(_readLoopCts, readLoop))
                    _readLoopCts = null;
                throw new InvalidOperationException(
                    "The controller did not release the connection for a binary transfer.");
            }
            catch (OperationCanceledException)
            {
                // The caller gave up before the handover completed. The reader was
                // already cancelled, so restore it — otherwise the session would be
                // left with nobody draining the port.
                Interlocked.Exchange(ref _byteChannelActive, 0);
                _pollerSuspended = false;
                readLoop?.Dispose();
                if (ReferenceEquals(_readLoopCts, readLoop))
                    _readLoopCts = null;
                if (consumer.IsCompleted && _cts is { } restarted && IsConnected && !restarted.IsCancellationRequested)
                    StartConsumer(restarted);
                throw;
            }
        }

        readLoop?.Dispose();
        if (ReferenceEquals(_readLoopCts, readLoop))
            _readLoopCts = null;

        byteTransport.DiscardInput();
        // A '?' written just before the handover gets its status report a few
        // milliseconds later — after the discard above. That report would then
        // be read as the answer to the first YModem frame (the header) and every
        // retry would poison the receiver further. Wait for a quiet window and
        // drop whatever came in before handing the transport to the protocol.
        try
        {
            await QuiesceByteSessionAsync(byteTransport, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The reader was already stopped for the handover: restore it so the
            // session is not left with nobody draining the port.
            Interlocked.Exchange(ref _byteChannelActive, 0);
            _pollerSuspended = false;
            if (_cts is { } session && IsConnected && !session.IsCancellationRequested)
                StartConsumer(session);
            throw;
        }
        byteTransport.DiscardInput();
        var channel = new ByteChannel(this, byteTransport);
        _byteChannelOwner = channel;
        return channel;
    }

    /// <summary>
    /// Drains inbound bytes until the line has been quiet for
    /// <see cref="ByteSessionQuietWindow"/>, or <see cref="ByteSessionQuiesceLimit"/>
    /// passes. Used at the byte-channel handover to shed a status report that a
    /// '?' written just before the handover was still producing.
    /// </summary>
    private static async Task QuiesceByteSessionAsync(IGrblByteTransport transport, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.Add(ByteSessionQuiesceLimit);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return;
            var window = remaining < ByteSessionQuietWindow ? remaining : ByteSessionQuietWindow;
            var stale = await transport.ReadByteAsync(window, ct).ConfigureAwait(false);
            if (stale < 0)
            {
                ct.ThrowIfCancellationRequested();
                return;
            }
        }
    }

    private void CloseByteChannel(ByteChannel channel)
    {
        // A channel from a previous session must not touch the current one.
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _byteChannelOwner, null, channel), channel))
            return;
        if (Interlocked.Exchange(ref _byteChannelActive, 0) == 0)
            return;

        if (_transport is IGrblByteTransport byteTransport)
        {
            try { byteTransport.DiscardInput(); } catch { /* best effort */ }
        }

        lock (_handoverGate)
            _pollerSuspended = false;
        var session = _cts;
        if (session is null || !IsConnected || session.IsCancellationRequested)
            return;

        StartConsumer(session);
        try
        {
            _transport.WriteByte(0x3F); // '?' — resync the state the handover missed
        }
        catch
        {
            // Best effort: the poller's next tick will ask again.
        }
    }

    private sealed class ByteChannel(RealGrblService owner, IGrblByteTransport transport) : IGrblByteChannel
    {
        private int _disposed;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            transport.WriteAsync(data, cancellationToken);

        public Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            transport.ReadByteAsync(timeout, cancellationToken);

        public void DiscardInput() => transport.DiscardInput();

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.CloseByteChannel(this);
            return ValueTask.CompletedTask;
        }
    }

    private async Task<string> SendCoreAsync(string line, CancellationToken cancellationToken, bool throwOnError)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");

        // A send means the controller may start moving (MDI move, program line,
        // $H, $J jog): revert to the fast '?' rate immediately so the run-state
        // and DRO follow without waiting out an idle back-off window.
        Volatile.Write(ref _lastSendTicks, DateTime.UtcNow.Ticks);
        if (_currentPollPeriodMs != _pollIntervalMs)
            SetPollRate(_pollIntervalMs);

        // Register the waiter *before* writing so we can't lose a fast reply
        // that lands between the write and the enqueue. The consumer loop
        // serves waiters FIFO, matching grbl's strictly serial reply stream.
        string? reply = null;
        var waiter = new ReplyWaiter
        {
            // Every exchange answers exactly one line; capture it so a rejected
            // command ("error:nn") is surfaced instead of silently succeeding.
            OnLine = line => { reply = line; return true; },
        };
        await WaitWhileDrainingAsync(cancellationToken);
        lock (_gate) _waiters.Enqueue(waiter);
        try
        {
            await _transport.WriteLineAsync(line);
        }
        catch
        {
            // The command never reached the controller: drop its waiter instead of
            // letting it consume the next command's reply.
            RemoveWaiter(waiter);
            waiter.TryComplete();
            throw;
        }
        await AwaitWaiterAsync(waiter, _commandTimeout, cancellationToken);

        if (throwOnError && IsErrorReply(reply))
        {
            // ioSender re-requests the work parameters when the controller signals
            // an error (GrblError -> re-fetch work parameters), so the offsets editor
            // reflects the authoritative board state (e.g. a rejected G10) instead
            // of keeping a stale snapshot. Best-effort and fire-and-forget.
            _ = RefreshWorkParametersAfterErrorAsync();
            throw new InvalidOperationException($"Controller rejected '{line}': {reply}");
        }

        if (line.Trim().Equals("$H", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                if (!_subject.Value.IsHomed)
                {
                    _subject.Value.IsHomed = true;
                    _subject.OnNext(CloneOf(_subject.Value));
                }
            }
        }

        // The $# dump carries no modal state, so the active coordinate system is
        // learned from activations we send (ioSender's parser does the same) —
        // otherwise the offsets editor would drift from the controller: pick G59,
        // zero (G10 L20 P0), and the pull-back $# re-read would report G54.
        if (!IsErrorReply(reply) && TryReadCoordinateSystem(line, out var activeSystem))
        {
            lock (_gate)
            {
                if (_workParameters.Value.ActiveCoordinateSystem != activeSystem)
                {
                    var clone = _workParameters.Value.Clone();
                    clone.ActiveCoordinateSystem = activeSystem;
                    _workParameters.OnNext(clone);
                }
            }
        }

        return reply ?? string.Empty;
    }

    /// <summary>Extracts G54..G59.3 from a command line ("G59", "G90 G59.1"),
    /// or false when the line doesn't activate a coordinate system.</summary>
    private static bool TryReadCoordinateSystem(string line, out string code)
    {
        foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsCoordinateSystemCode(word))
            {
                code = word.ToUpperInvariant();
                return true;
            }
        }
        code = string.Empty;
        return false;
    }

    private Task RefreshWorkParametersAfterErrorAsync() =>
        SafeReadWorkParametersAsync();

    private async Task SafeReadWorkParametersAsync()
    {
        try
        {
            await ReadWorkParametersAsync();
        }
        catch
        {
            // Non-fatal: a failed re-read just keeps the last published snapshot.
        }
    }

    /// <summary>True when a command replied with grbl/grblHAL's "error" token.</summary>
    private static bool IsErrorReply(string? line) =>
        line?.Equals("error", StringComparison.OrdinalIgnoreCase) == true ||
        line?.StartsWith("error:", StringComparison.OrdinalIgnoreCase) == true;

    public void SendRealtime(byte code)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");
        _transport.WriteByte(code);
    }

    /// <summary>
    /// $$ report: collect "$N=value" lines until the trailing "ok". Consumption is
    /// driven off the shared reader, so status reports arriving mid-dump don't corrupt it.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetSettingLinesAsync()
        => await GetSettingLinesAsync(TimeSpan.FromSeconds(5));

    /// <summary>Bounded <see cref="GetSettingLinesAsync"/> for the connect-time
    /// <c>$$</c> fetch: a board that doesn't answer leaves <c>MaxTravel</c> empty
    /// instead of stalling the handshake a full CommandTimeout window.</summary>
    private async Task<IReadOnlyList<string>> GetSettingLinesAsync(TimeSpan timeout)
    {
        var lines = new List<string>();
        await ExchangeAsync("$$", lines, l => l is "ok" or "error", timeout);
        return lines;
    }

    /// <summary>
    /// $ES dump: grblHAL setting metadata ([SETTING:...] lines) — ENUMS boards only.
    /// Classic grbl replies "error" to the unknown command (or nothing), so this
    /// returns empty and the caller falls back to the embedded catalog.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetSettingDetailLinesAsync()
    {
        // $ES is grblHAL-only. Classic grbl answers it with error:2, which then
        // sits in the status bar for the whole session; don't ask at all.
        if (!Capabilities.IsGrblHAL)
            return [];

        var lines = new List<string>();
        try
        {
            // On classic grbl an unsupported $ command draws an "error:NN" reply. Treat
            // any error line as the terminal line: ExchangeAsync drops the terminal
            // line, so the metadata list stays empty and the loader falls back to the
            // embedded catalog (classic settings are mapped onto the grblHAL tree).
            await ExchangeAsync("$ES", lines, IsOkOrError, TimeSpan.FromSeconds(1.5));
        }
        catch (TimeoutException)
        {
            // Classic grbl may stay silent to unknown $ commands; keep what we read.
        }
        return lines;
    }

    /// <summary>
    /// $EG dump: grblHAL settings group tree ([SETTINGGROUP:...] lines) — ENUMS boards only.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetSettingGroupLinesAsync()
    {
        // $EG is grblHAL-only (classic grbl answers error:2). See above.
        if (!Capabilities.IsGrblHAL)
            return [];

        var lines = new List<string>();
        try
        {
            // See GetSettingDetailLinesAsync — classic's "error:NN" must terminate and
            // be dropped so the loader uses the catalog grouping rather than a bogus
            // group tree (which previously pushed every setting into "Ungrouped").
            await ExchangeAsync("$EG", lines, IsOkOrError, TimeSpan.FromSeconds(1.5));
        }
        catch (TimeoutException)
        {
            // Classic grbl may stay silent to unknown $ commands; keep what we read.
        }
        return lines;
    }

    /// <summary>
    /// $SED=&lt;id&gt;: long description for one setting (grblHAL SED boards only).
    /// The firmware replies "[SETTINGDESCR:id|text]" then "ok" — or just "ok" when
    /// the setting has no description (returns null then).
    /// </summary>
    public async Task<string?> GetSettingDescriptionAsync(int id)
    {
        // $SED is grblHAL-only; classic grbl answers error:2 for every id.
        if (!Capabilities.IsGrblHAL)
            return null;

        var lines = new List<string>();
        try
        {
            // Treat classic's "error:NN" (unsupported command) as terminal so the
            // 1.5s exchange returns promptly instead of waiting out the timeout.
            await ExchangeAsync($"$SED={id}", lines, IsOkOrError, TimeSpan.FromSeconds(1.5));
        }
        catch (TimeoutException)
        {
            // Classic grbl may stay silent to unknown $ commands; keep what we read.
        }
        return lines.Select(GrblSettingsParser.ParseDescriptionLine).FirstOrDefault(static d => d.HasValue)?.Description;
    }

    /// <summary>
    /// Terminal-line predicate for grblHAL-only metadata commands ($ES/$EG/$SED).
    /// <c>ok</c> ends a successful reply and <c>error</c>/<c>error:NN</c> ends an
    /// unsupported one — classic grbl uses the latter for commands it doesn't know,
    /// and because <see cref="ExchangeAsync"/> drops the terminal line, an error
    /// reply leaves the collected list empty (loader falls back to the catalog).
    /// </summary>
    private static bool IsOkOrError(string line) =>
        line == "ok" || line == "error" || line.StartsWith("error:", StringComparison.OrdinalIgnoreCase);

    /// <summary>One-shot $# re-read so the UI can refresh from the board (ioSender
    /// re-requests on view activation and on controller error).</summary>
    public Task RefreshWorkParametersAsync() => ReadWorkParametersAsync();

    /// <summary>Reads the controller's current work-coordinate table using $# and
    /// republishes the refreshed snapshot.</summary>
    public async Task<WorkParameters> ReadWorkParametersAsync()
    {
        var lines = await GetWorkParameterLinesAsync(string.Empty);
        var parameters = WorkParameters.Parse(lines, Capabilities.NumAxes, Capabilities.NumTools);
        // Parse defaults ActiveCoordinateSystem to G54 (the $# dump carries no
        // modal state) — publishing that would yank the offsets editor back to
        // G54 after every re-read even though the controller never left, say,
        // G59. Carry the last known active system instead; connect's $G read and
        // grblHAL's live WCS: reports are the only writers of it.
        parameters.ActiveCoordinateSystem =
            _workParameters.Value.ActiveCoordinateSystem ?? parameters.ActiveCoordinateSystem;
        _workParameters.OnNext(parameters);
        return parameters;
    }

    /// <summary>
    /// <c>$I</c> handshake: collect identity/options lines until the trailing "ok"
    /// or a short deadline (classic grbl may not send "ok"). Doesn't throw on
    /// timeout — returns whatever arrived so the handshake is never fatal.
    /// </summary>
    private async Task<IReadOnlyList<string>> GetInfoLinesAsync(string port)
    {
        var lines = new List<string>();
        try
        {
            await ExchangeAsync("$I", lines, l => l is "ok" or "error", TimeSpan.FromSeconds(1.5));
        }
        catch (TimeoutException)
        {
            // Classic grbl $I has no "ok"; keep what we read.
        }
        return lines;
    }

    /// <summary>
    /// <c>$#</c> work-parameter exchange: collect the [G54:..]..[PRB:..] dump
    /// until the trailing "ok"/"error" or a short deadline (classic grbl replies
    /// without "ok"). The lines are published to the raw stream by the consumer
    /// loop before this collector sees them, so the console renders the dump
    /// exactly as ioSender does at connect.
    /// </summary>
    private async Task<IReadOnlyList<string>> GetWorkParameterLinesAsync(string port)
    {
        var lines = new List<string>();
        try
        {
            await ExchangeAsync("$#", lines, l => l is "ok" or "error", TimeSpan.FromSeconds(1.5));
        }
        catch (TimeoutException)
        {
            // Classic grbl $# has no "ok"; keep what we read.
        }
        return lines;
    }

    /// <summary>
    /// <c>$G</c> modal-state dump, parsed once for both consumers: the active
    /// coordinate system (<c>[GC:G0 G54 ...]</c>) and the live modal units/distance
    /// mode. Returns <c>null</c> members when the board doesn't answer (non-fatal).
    /// </summary>
    private async Task<(SenderNG.Core.Models.ModalState? Modal, string? ActiveCoordinateSystem)>
        ReadModalDumpAsync()
    {
        var lines = new List<string>();
        try
        {
            await ExchangeAsync("$G", lines, l => l is "ok" or "error", TimeSpan.FromSeconds(1.5));
        }
        catch
        {
            return (null, null);
        }

        string? wcs = null;
        bool? metric = null;
        bool? absolute = null;
        foreach (var line in lines)
        {
            var gc = line.IndexOf("[GC:", StringComparison.Ordinal);
            if (gc < 0)
                continue;
            foreach (var word in line[gc..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (wcs is null && IsCoordinateSystemCode(word))
                    wcs = word.ToUpperInvariant();
                else if (word.Equals("G20", StringComparison.OrdinalIgnoreCase))
                    metric = false;
                else if (word.Equals("G21", StringComparison.OrdinalIgnoreCase))
                    metric = true;
                else if (word.Equals("G90", StringComparison.OrdinalIgnoreCase))
                    absolute = true;
                else if (word.Equals("G91", StringComparison.OrdinalIgnoreCase))
                    absolute = false;
            }
        }

        var modal = metric is null && absolute is null
            ? null
            : new SenderNG.Core.Models.ModalState(metric ?? true, absolute ?? true);
        return (modal, wcs);
    }

    /// <summary>The active coordinate system (G54..G59.3), or null when unanswered.</summary>
    private async Task<string?> ReadActiveCoordinateSystemAsync()
        => (await ReadModalDumpAsync()).ActiveCoordinateSystem;

    /// <summary>Live modal units / distance mode (G20/G21, G90/G91) for the wizard.</summary>
    public async Task<SenderNG.Core.Models.ModalState?> ReadModalStateAsync()
        => (await ReadModalDumpAsync()).Modal;

    private static bool IsCoordinateSystemCode(string word)
    {
        if (word.Length is not (3 or 5) || word[0] != 'G' || word[1] != '5')
            return false;
        if (word[2] is < '4' or > '9')
            return false;
        if (word.Length == 3)
            return true;
        return word[2] switch
        {
            '9' => word[3] == '.' && word[4] is '1' or '2' or '3', // G59.1..G59.3
            _ => false,
        };
    }

    /// <summary>
    /// Write a command and run the reader-handled reply through <paramref name="onLine"/>
    /// until <paramref name="isLast"/> reports a terminal line. Status reports are
    /// parsed into the live state and never reach the caller.
    /// </summary>
    private async Task ExchangeAsync(string command, ICollection<string> onLine, Func<string, bool> isLast)
        => await ExchangeAsync(command, onLine, isLast, TimeSpan.FromSeconds(5));

    private async Task ExchangeAsync(string command, ICollection<string> onLine, Func<string, bool> isLast, TimeSpan timeout)
    {
        ThrowIfByteChannelActive();
        var waiter = new ReplyWaiter
        {
            OnLine = line =>
            {
                // Don't add the terminal line itself (e.g. the trailing 'ok' after
                // a $$ dump) to the collected output.
                var last = isLast(line);
                if (!last)
                    onLine.Add(line);
                return last;
            },
        };
        using var poll = SuspendPolling();
        lock (_gate) _waiters.Enqueue(waiter);
        try
        {
            await _transport.WriteLineAsync(command);
        }
        catch
        {
            RemoveWaiter(waiter);
            waiter.TryComplete();
            throw;
        }
        var cts = _cts ?? throw new InvalidOperationException("Command exchange requires a started service");
        await AwaitWaiterAsync(waiter, timeout, cts.Token);
    }

    /// <summary>
    /// Starts the line reader on its own linked token, so a byte-channel handover
    /// can stop it and restart it without ending the session.
    /// </summary>
    private void StartConsumer(CancellationTokenSource session)
    {
        var readLoop = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        _readLoopCts = readLoop;
        _consumerTask = Task.Run(() => ConsumerLoopAsync(session, readLoop.Token));
    }

    private async Task ConsumerLoopAsync(CancellationTokenSource session, CancellationToken readToken)
    {
        // The consumer owns the port's read side unconditionally so the poller's
        // status reports are drained even when no command is pending. gbl processes
        // commands serially and answers in order, so the head waiter always matches
        // the currently-active command; status reports are parsed regardless.
        while (!readToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await _transport.ReadLineAsync(readToken);
            }
            catch (OperationCanceledException) when (readToken.IsCancellationRequested)
            {
                // Deliberate disconnect (session cancelled) or a byte-channel
                // handover (read token cancelled alone): stop reading, not the session.
                return;
            }
            catch (OperationCanceledException)
            {
                // Transport signalled closure on its own — a dropped TCP socket or
                // a failed serial read after unplug. That's a disconnect: flip the
                // app state and tear down instead of silently ending the reader.
                HandleDisconnect(session);
                return;
            }

            if (line is null)
                continue; // adapter timeout; keep reading

            // Liveness heartbeat for the silence-based CommandTimeout: every
            // inbound line (status report or reply) slides pending waits' deadline.
            Volatile.Write(ref _lastLineReceivedTicks, DateTime.UtcNow.Ticks);

            // Raw line first: the console shows actual controller output (status
            // reports, ok/error replies, $I/$ settings dumps) unfiltered by parsing.
            // A quiet exchange (listing/dump) suppresses this so bulk transfers do
            // not flood the console; the collected reply is unaffected.
            if (Volatile.Read(ref _quietExchanges) == 0)
                _receivedLines.OnNext(line);

            // Parse into a fresh snapshot so observers hold a stable instance that
            // later polls can't mutate out from under them (BehaviorSubject + in-place
            // mutation would let a held reference change after emission).
            var state = CloneOf(_subject.Value);
            var reportedWcs = state.ActiveCoordinateSystem;
            if (StatusReportParser.Parse(line, state))
            {
                // Feed the idle back-off: a fresh report is the evidence that
                // the controller is alive and settled (see PollTick).
                Volatile.Write(ref _lastStatusReportTicks, DateTime.UtcNow.Ticks);
                _subject.OnNext(state);
                // grblHAL adds the WCS: field only to the report that follows a
                // coordinate-system change. The change may come from the keypad or
                // display rather than an app command, so fold it into the work-
                // parameters snapshot the selectors, DRO zero and tool setter read.
                if (!string.Equals(reportedWcs, state.ActiveCoordinateSystem, StringComparison.OrdinalIgnoreCase))
                    ApplyReportedActiveCoordinateSystem(state.ActiveCoordinateSystem);
                continue;
            }

            // The one-off ALARM:NN line carries the code; the following status
            // reports are plain <Alarm|...>. Fold it into the state here, then
            // don't feed it to a command waiter (it is asynchronous, not a reply).
            if (StatusReportParser.TryParseAlarmMessage(line, out var alarmCode))
            {
                var alarmState = CloneOf(_subject.Value);
                alarmState.Status = "Alarm";
                alarmState.AlarmCode = alarmCode > 0 ? alarmCode : null;
                alarmState.IsHomed = false;
                _subject.OnNext(alarmState);
                continue;
            }

            // Fold bracket work-parameter reports ([G54:..], [TLO:..], [TLR:..],
            // tool table) into the live snapshot so the offsets editor and the
            // work-parameters widget update without a manual refresh. The line also
            // falls through to the waiter below so a $# dump still collects it.
            ApplyLiveWorkParameter(line);

            // A command reply: feed it to the head waiter (FIFO). Drop stray
            // replies that arrive with no pending command.
            IMessageWaiter? head;
            lock (_gate) { _waiters.TryPeek(out head); }
            if (head is null)
                continue;

            if (head.HandleLine(line))
            {
                head.TryComplete();
                RemoveWaiter(head);
                // An abandoned quiet waiter only releases the console echo once its
                // terminal line has been consumed (the drain is over).
                if (head is ReplyWaiter { Abandoned: true } drained && drained.TryReleaseQuiet())
                    Interlocked.Decrement(ref _quietExchanges);
            }
            else if (head is ReplyWaiter { Abandoned: true } draining)
                // A cancelled dump can outlive the fixed drain window (serial, multi-MB):
                // keep it alive while it keeps producing lines.
                draining.ExtendDrain(_commandTimeout);
        }
    }

    /// <summary>
    /// Applies a bracketed work-parameter report to a clone of the live snapshot
    /// and republishes it when the line changed something. Runs on the consumer
    /// thread alongside status parsing; the UI is updated by subscribers posting
    /// back to the dispatcher.
    /// </summary>
    private void ApplyLiveWorkParameter(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '[')
            return;
        var clone = _workParameters.Value.Clone();
        if (!clone.ApplyLine(line))
            return;
        lock (_gate)
            _workParameters.OnNext(clone);
    }

    /// <summary>
    /// Folds an active-coordinate-system change announced by a status report into
    /// the work-parameters snapshot. grblHAL adds the <c>WCS:</c> field only to
    /// the report after the change (e.g. the keypad/display switched systems), so
    /// no command from this app has updated the snapshot; publish a clone so every
    /// consumer sees the new active system.
    /// </summary>
    private void ApplyReportedActiveCoordinateSystem(string? activeSystem)
    {
        if (string.IsNullOrEmpty(activeSystem))
            return;
        lock (_gate)
        {
            if (string.Equals(_workParameters.Value.ActiveCoordinateSystem, activeSystem, StringComparison.OrdinalIgnoreCase))
                return;
            var clone = _workParameters.Value.Clone();
            clone.ActiveCoordinateSystem = activeSystem;
            _workParameters.OnNext(clone);
        }
    }

    /// <summary>Deep-copy a <see cref="MachineState"/> so each emitted snapshot is isolated.</summary>
    private static MachineState CloneOf(MachineState src)
    {
        var copy = new MachineState(src.NumAxes)
        {
            Status = src.Status,
            AlarmCode = src.AlarmCode,
            Signals = src.Signals,
            OptionalSignals = src.OptionalSignals,
            Flood = src.Flood,
            Mist = src.Mist,
            IsToolChanging = src.IsToolChanging,
            SpindleState = src.SpindleState,
            Feed = src.Feed,
            Speed = src.Speed,
            FeedOvr = src.FeedOvr,
            RapidOvr = src.RapidOvr,
            SpindleOvr = src.SpindleOvr,
            IsMpgActive = src.IsMpgActive,
            ProbeSuccess = src.ProbeSuccess,
            IsHomed = src.IsHomed,
            PositionsKnown = src.PositionsKnown,
        };
        Array.Copy(src.Positions, copy.Positions, Math.Min(src.Positions.Length, copy.Positions.Length));
        copy.MachinePositions = src.MachinePositions is null
            ? null
            : (double[])src.MachinePositions.Clone();
        copy.WorkOffsets = src.WorkOffsets is null
            ? null
            : (double[])src.WorkOffsets.Clone();
        copy.ProbePosition = src.ProbePosition is null
            ? null
            : (double[])src.ProbePosition.Clone();
        copy.ActiveCoordinateSystem = src.ActiveCoordinateSystem;
        copy.SdStreamFile = src.SdStreamFile;
        copy.SdStreamProgress = src.SdStreamProgress;
        return copy;
    }

    /// <summary>Session boundary: the previous controller's WPos is not evidence of
    /// where this session's tool is. The position values are left for the DRO's
    /// last-readout display; only the "known" flag is cleared.</summary>
    private void ClearPositionsKnown()
    {
        if (!_subject.Value.PositionsKnown)
            return;
        var cleared = CloneOf(_subject.Value);
        cleared.PositionsKnown = false;
        _subject.OnNext(cleared);
    }

    /// <summary>MPG ownership is connection-scoped. No final MPG:0 is guaranteed on a
    /// disconnect, and the next controller starts out released.</summary>
    private void ClearMpgMode()
    {
        lock (_gate)
        {
            if (!_subject.Value.IsMpgActive)
                return;
            var cleared = CloneOf(_subject.Value);
            cleared.IsMpgActive = false;
            _subject.OnNext(cleared);
        }
    }

    public void Disconnect()
    {
        // Idempotent against concurrent calls — HandleDisconnect can race with a
        // user-initiated Disconnect, and a double teardown would dispose _cts twice.
        if (Interlocked.Exchange(ref _disconnecting, 1) == 1)
            return;
        try
        {
            // Flip the flag first so in-flight AwaitWaiterAsync calls (which guard on
            // IsConnected) deterministically report "Controller disconnected."
            IsConnected = false;
            _pollerSuspended = true;
            // A byte-channel handover must not restore a dead session, and its read
            // token must not keep the line reader alive after the transport closes.
            Interlocked.Exchange(ref _byteChannelActive, 0);
            _readLoopCts?.Cancel();
            _pollTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _pollTimer?.Dispose();
            _pollTimer = null;

            _healthTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _healthTimer?.Dispose();
            _healthTimer = null;

            // Fault any in-flight command waiters so SendAsync/ExchangeAsync fail fast
            // with a clear message instead of hanging until the command timeout.
            // Fault BEFORE cancelling the token so the awaiting WaitAsync deterministically
            // throws the waiter's exception rather than racing with a TaskCanceledException.
            lock (_gate)
            {
                while (_waiters.Count > 0)
                {
                    var waiter = _waiters.Dequeue();
                    // Release the console-echo hold per waiter; a blanket reset below
                    // would otherwise let a late finally() drive the counter negative.
                    if (waiter is ReplyWaiter { } reply && reply.TryReleaseQuiet())
                        Interlocked.Decrement(ref _quietExchanges);
                    waiter.TrySetException(new InvalidOperationException("Controller disconnected."));
                }
            }
            // A drained quiet exchange must not leave the console muted forever.
            Interlocked.Exchange(ref _quietExchanges, 0);
            _byteChannelOwner = null;

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;

            // Capabilities are session-scoped: a disconnected board must not keep
            // advertising grblHAL features (that would leave grblHAL-only controls
            // visible on the next, different controller).
            Capabilities = ControllerCapabilities.Unknown;
            ClearPositionsKnown();
            ClearMpgMode();
            CapabilitiesChanged?.Invoke(this, EventArgs.Empty);
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                _transport.Close();
            }
            catch
            {
                // Best effort on close.
            }
        }
        finally
        {
            Interlocked.Exchange(ref _disconnecting, 0);
        }
    }

    public void Dispose()
    {
        Disconnect();
        _transport.Dispose();
    }

    /// <summary>Waiters awaiting a command reply, processed by the consumer loop.</summary>
    private interface IMessageWaiter
    {
        /// <summary>Feed a non-status line; return true when the reply is complete.</summary>
        bool HandleLine(string line);

        /// <summary>Mark the wait complete (success or cancelled).</summary>
        bool TryComplete();

        /// <summary>Fault the wait (used on disconnect so in-flight commands fail fast).</summary>
        bool TrySetException(Exception exception);
    }

    private sealed class ReplyWaiter : IMessageWaiter
    {
        private readonly TaskCompletionSource _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<string, bool>? OnLine { get; init; }

        public Task Task => _tcs.Task;

        /// <summary>
        /// Set when the caller gave up but the controller may still be producing
        /// the reply (a cancelled bulk dump keeps streaming). The waiter stays at
        /// the head of the FIFO, discarding lines, until the terminal line arrives
        /// or <see cref="DrainDeadline"/> passes.
        /// </summary>
        public bool Abandoned => _abandoned;

        /// <summary>When an abandoned waiter is force-dropped if no reply arrives.</summary>
        public DateTime DrainDeadline { get; private set; }

        /// <summary>Held for a quiet exchange until the reply — or drain — completes.</summary>
        private int _quietHeld;
        private volatile bool _abandoned;

        public void HoldQuiet() => Interlocked.Exchange(ref _quietHeld, 1);

        /// <summary>Releases the quiet hold once; true when this call released it.</summary>
        public bool TryReleaseQuiet() => Interlocked.Exchange(ref _quietHeld, 0) == 1;

        public void Abandon(DateTime drainDeadline)
        {
            DrainDeadline = drainDeadline;
            _abandoned = true;
        }

        /// <summary>Keeps a draining waiter alive while its reply keeps arriving.</summary>
        public void ExtendDrain(TimeSpan window) => DrainDeadline = DateTime.UtcNow.Add(window);

        public bool HandleLine(string line) => OnLine?.Invoke(line) ?? true;

        public bool TryComplete()
        {
            try
            {
                return _tcs.TrySetResult();
            }
            catch
            {
                return false;
            }
        }

        public bool TrySetException(Exception exception)
        {
            try
            {
                return _tcs.TrySetException(exception);
            }
            catch
            {
                return false;
            }
        }
    }
}
