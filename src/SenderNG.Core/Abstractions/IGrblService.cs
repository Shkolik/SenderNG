
/*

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

using CNC.Core.Services;

namespace CNC.Core.Abstractions;

public interface IGrblService
{
    bool IsConnected { get; }

    /// <summary>
    /// True while the controller streams a file from its own storage (observer
    /// mode). Commands are refused then; UI that gates on "idle" should also
    /// check this, because the job reports Idle between blocks. Lightweight test
    /// doubles need not override it.
    /// </summary>
    bool IsControllerJobActive => false;

    /// <summary>
    /// Raised whenever the connection state changes (connect / disconnect / inner
    /// swap through the proxy). Default no-op keeps lightweight test doubles
    /// compiling while services that track connection state opt in.
    /// </summary>
    event EventHandler? ConnectionChanged { add { } remove { } }

    /// <summary>
    /// Raised when the controller's <c>$I</c> identity/capabilities become known,
    /// and when they are cleared on disconnect. Unlike <see cref="ConnectionChanged"/>
    /// — which announces that the port/socket opened, before the handshake — this
    /// fires with <see cref="Capabilities"/> authoritative, so capability-gated UI
    /// never has to poll or wait for a later status report. Default no-op keeps
    /// lightweight test doubles compiling.
    /// </summary>
    event EventHandler? CapabilitiesChanged { add { } remove { } }

    Task ConnectAsync(string port);
    void Disconnect();
    Task SendAsync(string line);

    /// <summary>
    /// Sends one program line and awaits its reply ("ok" or "error:NN") while
    /// keeping status polling ACTIVE — the program streamer's send path, where
    /// the DRO/state must stay live during a run (unlike <see cref="SendAsync"/>,
    /// which suspends the poll for the exchange). Status reports can never steal
    /// a reply: they are parsed before the reply queue is served. Defaults to
    /// <see cref="SendAsync"/> + "ok" so lightweight test doubles compile and
    /// behave for happy-path tests.
    /// </summary>
    Task<string> SendProgramLineAsync(string line, CancellationToken cancellationToken = default) =>
        ReplyAfterSend(SendAsync(line));

    static async Task<string> ReplyAfterSend(Task send)
    {
        await send.ConfigureAwait(false);
        return "ok";
    }

    /// <summary>
    /// Human-readable identity of the current connection (demo, serial port or
    /// network endpoint) — shown in status text, not used for metadata scoping.
    /// Defaults to "unknown" so lightweight test doubles compile unchanged.
    /// </summary>
    string ConnectionId => "unknown";

    /// <summary>
    /// Stable identity for scoping editor-local metadata (e.g. tool names): the
    /// <c>$I</c> firmware fingerprint (firmware name, version + build, raw
    /// <c>[OPT:]</c>/<c>[AXS:]</c>) — deliberately without the endpoint, so moving a
    /// machine to another port keeps its names and byte-identical boards
    /// (clones) share one set. Defaults to <see cref="ConnectionId"/> —
    /// sufficient for test doubles, and what the real service returns until its
    /// <c>$I</c> handshake completes.
    /// </summary>
    string ControllerKey => ConnectionId;

    /// <summary>Sends a raw realtime byte (e.g. grblHAL override toggles 0xA2/0xA3).</summary>
    void SendRealtime(byte code);

    IObservable<MachineState> State { get; }

    /// <summary>
    /// Raw lines received from the controller, before status parsing — the console
    /// renders these with ioSender's filter settings. Defaults to an empty stream
    /// so lightweight test doubles (and the demo service, which has no real port)
    /// compile and simply show nothing.
    /// </summary>
    IObservable<string> ReceivedLines => System.Reactive.Linq.Observable.Empty<string>();

    /// <summary>
    /// Controller capability snapshot from the connect-time handshake. Defaults to
    /// <see cref="ControllerCapabilities.Unknown"/> so lightweight test doubles and
    /// services that haven't handshaken still compile; <see cref="DemoGrblService"/>
    /// and <see cref="RealGrblService"/>/<see cref="GrblServiceProxy"/> override it.
    /// </summary>
    ControllerCapabilities Capabilities => ControllerCapabilities.Unknown;

    /// <summary>
    /// Latest controller work-coordinate and tool-table snapshot. Treat as
    /// read-only: services publish fresh clones through
    /// <see cref="WorkParametersChanges"/> rather than mutating this one.
    /// Defaults to a stub so lightweight test doubles compile.
    /// </summary>
    WorkParameters WorkParameters => WorkParameters.CreateDefault(Capabilities.NumAxes, Capabilities.NumTools);

    /// <summary>
    /// Emits a fresh work-parameters snapshot whenever the controller reports
    /// new values (connect <c>$#</c> dump, live <c>[G54:..]</c>/<c>[TLO:..]</c>
    /// reports, tool selection). Defaults to an empty stream like
    /// <see cref="ReceivedLines"/> so test doubles stay cheap.
    /// </summary>
    IObservable<WorkParameters> WorkParametersChanges => System.Reactive.Linq.Observable.Empty<WorkParameters>();

    /// <summary>
    /// One-shot re-read of the controller's work parameters (<c>$#</c>) so the
    /// offsets editor / work-parameters widget reflect the board after a write or
    /// error. ioSender re-requests work parameters on view activation and when the
    /// controller signals an error. Default no-op keeps test doubles cheap; the
    /// demo is already live and the proxy forwards to the inner service.
    /// </summary>
    Task RefreshWorkParametersAsync() => Task.CompletedTask;

    /// <summary>
    /// One-shot read of the controller's live modal state (<c>$G</c>): units
    /// (G20/G21) and distance mode (G90/G91). Default <c>null</c> so lightweight
    /// test doubles keep compiling, exactly like <see cref="SendProgramLineAsync"/>.
    /// </summary>
    Task<SenderNG.Core.Models.ModalState?> ReadModalStateAsync() =>
        Task.FromResult<SenderNG.Core.Models.ModalState?>(null);

    /// <summary>
    /// Sends one command and collects its reply lines until <paramref name="isLast"/>
    /// reports the terminal line, which is returned in
    /// <see cref="GrblExchangeResult.Terminal"/> instead of being collected.
    /// Unlike the internal metadata dumps (<c>$$</c>/<c>$I</c>/<c>$#</c>), this
    /// keeps the status poll RUNNING: status reports are parsed before the reply
    /// FIFO, so they can never be captured as reply lines, and the DRO stays live
    /// through a long directory listing or file dump. The silence-based timeout
    /// slides on every inbound line, so a large <c>$F&lt;=</c> dump never trips it;
    /// pass a shorter window only for commands the firmware may ignore entirely.
    /// <paramref name="quiet"/> keeps the exchange's raw lines out of
    /// <see cref="ReceivedLines"/> (the console), so a directory listing or a file
    /// dump cannot flood the log; the collected lines are unaffected.
    /// The default implementation sends the line and reports a bare <c>ok</c> so
    /// lightweight test doubles keep compiling.
    /// </summary>
    async Task<GrblExchangeResult> ExchangeAsync(
        string command,
        Func<string, bool> isLast,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        bool quiet = false)
    {
        await SendAsync(command).ConfigureAwait(false);
        return new GrblExchangeResult([], "ok");
    }

    /// <summary>
    /// Opens a raw byte channel (<see cref="IGrblByteChannel"/>) for a binary
    /// protocol such as grblHAL's YModem upload, or null when the transport has no
    /// byte mode. While the channel is open the service's line reader and status
    /// poll are stopped; disposing it restores both. Refused while a command is
    /// pending or another channel is open. Default null keeps test doubles cheap.
    /// </summary>
    Task<IGrblByteChannel?> OpenByteChannelAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IGrblByteChannel?>(null);
}

/// <summary>grblHAL realtime command bytes. Coolant toggle bytes are identical
/// in classic grbl 1.1 (0xA0/0xA1) and grblHAL; mist requires firmware M7 support.
/// Override bytes are also identical in both firmwares.</summary>
public static class GrblRealtime
{
    public const byte CoolantFloodToggle = 0xA0;
    public const byte CoolantMistToggle = 0xA1;
    public const byte CycleStart = 0x7E; // '~'
    public const byte FeedHold = 0x21;   // '!'
    public const byte Reset = 0x18;

    // grblHAL-only controlled stop (Ctrl-Y): decelerates, halts the current
    // operation, discards queued motion and lands in Hold — no reset, no alarm,
    // no lost context. Classic grbl 1.1 has no 0x19 handler (a parser error), so
    // never send it to classic boards. ioSender's JobControl / calibration wizard
    // branch identically (GrblConstants.CMD_STOP vs CMD_RESET).
    public const byte Stop = 0x19;

    /// <summary>Cycle-control stop byte: grblHAL controlled stop, classic reset.</summary>
    public static byte StopByte(bool isGrblHAL) => isGrblHAL ? Stop : Reset;

    /// <summary>Program-run abort byte: grblHAL controlled stop (0x19), classic feed
    /// hold (0x21) — the user's cycle-bar Stop then resets, ioSender's two-step.</summary>
    public static byte ProgramStopByte(bool isGrblHAL) => isGrblHAL ? Stop : FeedHold;

    // Jog cancel is defined identically in classic grbl 1.1 (config.h CMD_JOG_CANCEL,
    // includes the mega5x 1.2i fork) and grblHAL (grbl.h CMD_JOG_CANCEL): it stops the
    // jog with deceleration, flushes remaining jog blocks and returns to IDLE — unlike
    // a feed hold ('!'), which leaves the machine in HOLD. Use this for the jog Stop.
    public const byte JogCancel = 0x85;

    // Feed override
    public const byte FeedOvrReset = 0x90;      // 100%
    public const byte FeedOvrCoarsePlus = 0x91; // +10%
    public const byte FeedOvrCoarseMinus = 0x92; // -10%
    public const byte FeedOvrFinePlus = 0x93;   // +1%
    public const byte FeedOvrFineMinus = 0x94;  // -1%

    // Rapid override
    public const byte RapidOvrReset = 0x95;     // 100%
    public const byte RapidOvrMedium = 0x96;    // 50%
    public const byte RapidOvrLow = 0x97;       // 25%

    // Spindle/speed override
    public const byte SpindleOvrReset = 0x99;       // 100%
    public const byte SpindleOvrCoarsePlus = 0x9A;  // +10%
    public const byte SpindleOvrCoarseMinus = 0x9B; // -10%
    public const byte SpindleOvrFinePlus = 0x9C;    // +1%
    public const byte SpindleOvrFineMinus = 0x9D;   // -1%
    public const byte SpindleStopToggle = 0x9E;
}
