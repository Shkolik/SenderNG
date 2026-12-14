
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

using System.IO.Ports;
using System.Threading;
using CNC.Core.Abstractions;

namespace CNC.Core.Services;

/// <summary>
/// Production <see cref="IGrblTransport"/> over <c>System.IO.Ports</c>. The read
/// side polls <c>BytesToRead</c>/<c>ReadExisting</c> instead of the blocking
/// <c>ReadLine</c>, so a quiet serial line never raises a
/// <c>TimeoutException</c> from System.IO.Ports (the old 1s <c>ReadTimeout</c>
/// threw one on every poll gap — a first-chance exception the debugger reports
/// as a flood even though it was caught). Lines are accumulated by
/// <see cref="SerialLineBuffer"/> across polls until a <c>'\n'</c> terminator;
/// each poll cycle sleeps 10 ms. The buffer also resyncs framing: a run past
/// <see cref="SerialLineBuffer.MaxLineLength"/> with no terminator is dropped
/// up to the next <c>'\n'</c> rather than stalling the read path.
/// </summary>
public sealed class SerialGrblTransport : IGrblByteTransport, IPortPresenceCheck
{
    private const int PollDelayMs = 10;
    private const int DefaultBaudRate = 115200;

    private SerialPort? _port;
    private readonly SerialLineBuffer _line = new();

    public bool IsOpen => _port is { IsOpen: true };

    /// <summary>
    /// Opening a USB-serial port with DTR asserted resets Arduino-style boards
    /// (CH340/FTDI adapters with the auto-reset circuit), which reboot through
    /// their AVR bootloader. The service must wait for the boot banner before
    /// writing — see <see cref="RealGrblService"/>.
    /// </summary>
    public bool ResetsOnOpen => true;

    private static SerialPort CreatePort(string target, int baudRate) =>
        new(target, baudRate > 0 ? baudRate : DefaultBaudRate, Parity.None, 8, StopBits.One)
        {
            // ReadExisting never throws a timeout exception (it returns whatever
            // is buffered), so no ReadTimeout is needed on the read path. Writes
            // keep a bounded timeout; grbl drains its RX buffer continuously.
            WriteTimeout = 2000,
            // Assert DTR at open like ioSender does (SerialStream.cs). Two reasons:
            //  1. Arduino-style auto-reset circuits (mega5x / Nano) reset the board
            //     on the DTR edge at open — a clean boot; the $I retry absorbs it.
            //  2. CDC boards whose output is gated on line state (RP2040 native USB)
            //     deliver NOTHING for the '?' poll while DTR is de-asserted — verified
            //     on hardware: status reports start flowing only once DTR is high.
            DtrEnable = true,
        };

    public void Open(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
    {
        if (_port is not null)
            _port.Dispose();

        var port = CreatePort(target, baudRate);
        port.Open();
        _port = port;

        // The "On connect" reset action is an explicit pulse after open
        // (SerialStream.cs connect code): Toggle DTR low ~5 ms then high again;
        // Toggle RTS asserts and stays asserted (ioSender semantics).
        ApplyResetMode(resetMode);

        _line.Clear();
    }

    /// <summary>
    /// Open without blocking the caller: <see cref="SerialPort.Open"/> is
    /// synchronous and Bluetooth SPP can stall it for a long time even though the
    /// port enumerates. Bounded at five seconds; a port that cannot open in that
    /// window is reported as a failed connect. If the driver eventually completes
    /// the open after the timeout, the abandoned port is disposed.
    /// </summary>
    public async Task OpenAsync(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
    {
        if (_port is not null)
        {
            try { _port.Dispose(); } catch { /* best effort */ }
            _port = null;
        }
        _line.Clear();

        var port = CreatePort(target, baudRate);
        var open = Task.Run(port.Open);
        try
        {
            await open.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = open.ContinueWith(
                _ => { try { port.Dispose(); } catch { /* best effort */ } },
                TaskScheduler.Default);
            throw new TimeoutException(
                $"Opening {target} timed out. Check that the device is connected and the port is not in use.");
        }
        catch
        {
            try { port.Dispose(); } catch { /* best effort */ }
            throw;
        }

        _port = port;
        ApplyResetMode(resetMode);
        _line.Clear();
    }

    /// <summary>ioSender's On-connect DTR/RTS pulse, applied once the port is open.</summary>
    private void ApplyResetMode(ConnectResetMode resetMode)
    {
        var port = _port;
        if (port is null || !port.IsOpen || resetMode == ConnectResetMode.None)
            return;
        try
        {
            switch (resetMode)
            {
                case ConnectResetMode.ToggleDtr:
                    port.DtrEnable = true; // ensure on before the low pulse
                    port.DtrEnable = false;
                    Thread.Sleep(5);
                    port.DtrEnable = true; // back high -> boot never held in reset
                    break;
                case ConnectResetMode.ToggleRts:
                    // ESP32-style reset; ioSender asserts and leaves it asserted.
                    port.RtsEnable = true;
                    Thread.Sleep(5);
                    break;
            }
        }
        catch
        {
            // Reset is best-effort; a controller that ignores it still connects.
        }
    }

    public void Close()
    {
        if (_port is { IsOpen: true })
            _port.Close();
        _port = null;
        _line.Clear();
    }

    /// <summary>
    /// Write one line. Off-loaded and bounded because a driver write can block far
    /// longer than <see cref="SerialPort.WriteTimeout"/> (observed on Bluetooth SPP:
    /// the write never returned, freezing the UI thread and the connect attempt).
    /// A write that cannot complete in two seconds is a dead link: the port is
    /// abandoned and a timeout is surfaced to the caller.
    /// </summary>
    public async Task WriteLineAsync(string line)
    {
        var port = _port;
        if (port is not { IsOpen: true })
            throw new InvalidOperationException("Not connected.");

        var write = Task.Run(() => port.WriteLine(line));
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Never wait on the driver: detach the port and let the blocked write
            // finish on the pool thread, then close the port there.
            if (ReferenceEquals(_port, port))
                _port = null;
            _line.Clear();
            _ = write.ContinueWith(
                _ =>
                {
                    try { port.Close(); } catch { /* best effort */ }
                    try { port.Dispose(); } catch { /* best effort */ }
                },
                TaskScheduler.Default);
            throw new TimeoutException(
                $"Timed out writing to {port.PortName}. Check the connection.");
        }
    }

    public void WriteByte(byte b)
    {
        var port = _port;
        if (port is not { IsOpen: true })
            throw new InvalidOperationException("Not connected.");
        port.Write(new[] { b }, 0, 1);
    }

    // ---- raw byte mode (YModem upload) ----------------------------------

    /// <summary>Writes raw bytes with no terminator (a YModem frame).</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var port = _port;
        if (port is not { IsOpen: true })
            throw new InvalidOperationException("Not connected.");

        await port.BaseStream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await port.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The byte's reply window: -1 when nothing arrived within it.</summary>
    public async Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var port = _port;
        if (port is not { IsOpen: true })
            return -1;

        var deadline = DateTime.UtcNow + timeout;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (port.BytesToRead > 0)
                {
                    var value = port.ReadByte();
                    if (value >= 0)
                        return value;
                }
                if (DateTime.UtcNow >= deadline)
                    return -1;
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
        return -1;
    }

    /// <summary>Drops line-buffered and driver-buffered input before a binary session.</summary>
    public void DiscardInput()
    {
        _line.Clear();
        try { _port?.DiscardInBuffer(); } catch { /* best effort */ }
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        var port = _port;
        if (port is not { IsOpen: true })
            throw new OperationCanceledException(ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Read whenever bytes are available and let the buffer decide
                // what is framing garbage: gating the read on the buffer's own
                // length is what wedged this path permanently.
                if (port.BytesToRead > 0)
                    _line.Append(port.ReadExisting());

                // Drain complete lines from the buffer even when no new bytes
                // arrived: a burst reply (e.g. $I) lands in one ReadExisting
                // chunk with several '\n'-terminated lines.
                if (_line.TryTakeLine(out var line))
                    return line;

                await Task.Delay(PollDelayMs, ct).ConfigureAwait(false);
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            // Port closed / adapter hiccup — signal the reader loop to end.
            throw new OperationCanceledException(ct);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (InvalidOperationException)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// True while the COM port is still enumerated. Unplugging a USB-serial
    /// adapter removes its COM port on Windows, so this is a reliable disconnect
    /// signal even when reads/writes keep returning without throwing.
    /// </summary>
    public bool IsPortPresent()
    {
        var port = _port;
        if (port is null)
            return false;
        try
        {
            return SerialPort.GetPortNames()
                .Contains(port.PortName, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return false; // enumeration hiccup → treat as gone (safe default)
        }
    }

    public void Dispose() => Close();
}
