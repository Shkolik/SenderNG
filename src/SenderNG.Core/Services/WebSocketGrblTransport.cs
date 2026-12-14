
/*
 * WebSocketGrblTransport.cs - grbl line protocol over a WebSocket, with a raw byte mode
 */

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

using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using CNC.Core.Abstractions;

namespace CNC.Core.Services;

/// <summary>
/// <see cref="IGrblTransport"/> over a WebSocket, for grblHAL boards flashed with
/// the WebSocket plugin and no TCP listener. The target is
/// <c>ws://host[:port]</c> or <c>wss://host[:port]</c> (defaults 80/443); the
/// transport is selected by the scheme in <see cref="NetworkEndpoint"/>.
/// <para>
/// Frames mirror ioSender's WebSocketStream: every command line and every realtime
/// byte is sent as a binary frame, and incoming messages are accumulated as text
/// and split on <c>'\n'</c> (a controller may pack several lines into one message
/// or split one line across fragments).
/// </para>
/// <para>
/// Incoming data is drained by a single receive pump into a byte stream. Both the
/// line reader and a raw byte channel (grblHAL's YModem upload — its WebSocket
/// stream exposes <c>write_char</c>, so the firmware advertises YM) consume from
/// it, which is why switching to a binary session never has to cancel a pending
/// receive (cancelling one aborts the socket).
/// </para>
/// </summary>
public sealed class WebSocketGrblTransport : IGrblByteTransport, IPortPresenceCheck
{
    private ClientWebSocket? _socket;
    private readonly SerialLineBuffer _line = new();
    // Incremental so a multi-byte UTF-8 character split across two socket frames
    // decodes correctly instead of turning into replacement characters.
    private readonly System.Text.Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private Channel<byte>? _incoming;
    private CancellationTokenSource? _pumpCts;

    public bool IsOpen => _socket is { State: WebSocketState.Open };

    /// <summary>A WebSocket open never resets the controller (no DTR line).</summary>
    public bool ResetsOnOpen => false;

    /// <summary>Parse a WebSocket target; raw TCP endpoints (no scheme) are rejected here.</summary>
    public static bool TryParseEndpoint(string? target, out Uri uri)
    {
        uri = null!;
        if (!NetworkEndpoint.TryParse(target, out var transport, out var host, out var port, out var secure)
            || transport != NetworkTransport.WebSocket)
            return false;

        try
        {
            uri = new UriBuilder(secure ? "wss" : "ws", host, port).Uri;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    public void Open(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
        => OpenAsync(target, baudRate, resetMode).GetAwaiter().GetResult();

    public async Task OpenAsync(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
    {
        // Network transports have neither a baud rate nor a reset line.
        _ = baudRate;
        _ = resetMode;

        Close();

        if (!TryParseEndpoint(target, out var uri))
            throw new ArgumentException(
                $"Invalid WebSocket endpoint: '{target}'. Expected ws://host[:port] or wss://host[:port].",
                nameof(target));

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await socket.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException($"Connection to {target} timed out.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        _socket = socket;

        // One pump owns the socket's read side and feeds the shared byte stream.
        // Bounded so a stalled reader applies backpressure to the socket instead of
        // growing memory without limit (the pump awaits a free slot).
        var incoming = Channel.CreateBounded<byte>(new BoundedChannelOptions(64 * 1024)
        {
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _incoming = incoming;
        var pumpCts = new CancellationTokenSource();
        _pumpCts = pumpCts;
        _ = Task.Run(() => PumpAsync(socket, incoming.Writer, pumpCts.Token));
    }

    public async Task WriteLineAsync(string line)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
            throw new InvalidOperationException("Not connected.");

        // grbl treats '\n' (or '\r') as the line terminator; the TCP transport and
        // grblHAL's WebSocket stream use the same convention.
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await SendAsync(socket, bytes).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void WriteByte(byte b)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
            throw new InvalidOperationException("Not connected.");

        // Realtime bytes are one-byte binary frames (ioSender's WebSocketStream).
        // ClientWebSocket allows one send at a time, and the poller can race a
        // command exchange — serialize them. Bound the wait: a stalled WebSocket
        // must not freeze its caller.
        if (!_sendLock.Wait(TimeSpan.FromSeconds(2)))
            throw new TimeoutException("Timed out waiting to send a realtime byte over WebSocket.");
        try
        {
            var send = socket.SendAsync(
                new ArraySegment<byte>(new[] { b }), WebSocketMessageType.Binary, true, CancellationToken.None);
            if (!send.Wait(TimeSpan.FromSeconds(2)))
            {
                Close(); // a stalled socket must not be reused
                throw new TimeoutException("Timed out sending a realtime byte over WebSocket.");
            }
            send.GetAwaiter().GetResult();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // ---- raw byte mode (YModem upload) ----------------------------------

    /// <summary>Writes raw bytes as one binary frame (no terminator, no text framing).</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
            throw new InvalidOperationException("Not connected.");

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await socket.SendAsync(data.ToArray(), WebSocketMessageType.Binary, true, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Close(); // a stalled socket must not be reused
                throw new TimeoutException("Timed out sending to the WebSocket controller.");
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>One byte from the shared stream, or -1 on the reply-window timeout.</summary>
    public async Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var incoming = _incoming;
        if (incoming is null)
            return -1;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await incoming.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (ChannelClosedException)
        {
            return -1;
        }
    }

    /// <summary>Drops line-buffered and stream-buffered input before a binary session.</summary>
    public void DiscardInput()
    {
        _line.Clear();
        _decoder.Reset();
        if (_incoming is { } incoming)
        {
            while (incoming.Reader.TryRead(out _))
            {
                // discard
            }
        }
    }

    private async Task SendAsync(ClientWebSocket socket, byte[] bytes)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await socket.SendAsync(
                new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true,
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Close(); // a stalled socket must not be reused
            throw new TimeoutException("Timed out sending to the WebSocket controller.");
        }
    }

    /// <summary>
    /// Single receive loop: every fragment lands in the shared byte stream, which
    /// the line reader drains into <see cref="SerialLineBuffer"/> and a byte channel
    /// reads one byte at a time. Ends when the socket closes or the transport does.
    /// </summary>
    private static async Task PumpAsync(ClientWebSocket socket, ChannelWriter<byte> writer, CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                for (var i = 0; i < result.Count; i++)
                    await writer.WriteAsync(buffer[i], ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Socket reset / remote close / aborted by Close(): the reader sees the
            // completed channel and reports the disconnect.
        }
        finally
        {
            writer.TryComplete();
        }
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        var incoming = _incoming;
        if (incoming is null || _socket is not { State: WebSocketState.Open })
            throw new OperationCanceledException(ct);

        try
        {
            while (true)
            {
                if (_line.TryTakeLine(out var line))
                    return line;

                if (!await incoming.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    throw new OperationCanceledException(ct);

                var bytes = new List<byte>();
                while (incoming.Reader.TryRead(out var b))
                    bytes.Add(b);

                if (bytes.Count > 0)
                {
                    var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Count)];
                    var decoded = _decoder.GetChars(bytes.ToArray(), 0, bytes.Count, chars, 0);
                    if (decoded > 0)
                        _line.Append(new string(chars, 0, decoded));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ChannelClosedException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (WebSocketException)
        {
            // Socket reset / remote close / aborted connection.
            throw new OperationCanceledException(ct);
        }
        catch (IOException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException(ct);
        }
    }

    public void Close()
    {
        var socket = Interlocked.Exchange(ref _socket, null);

        var pumpCts = _pumpCts;
        _pumpCts = null;
        try { pumpCts?.Cancel(); } catch { /* best effort */ }
        pumpCts?.Dispose();

        _incoming?.Writer.TryComplete();
        _incoming = null;

        if (socket is null)
            return;
        try { socket.Abort(); } catch { /* best effort */ }
        try { socket.Dispose(); } catch { /* best effort */ }
        _line.Clear();
    }

    /// <summary>
    /// Socket-level liveness for the service's health watchdog: a send timeout or
    /// remote close tears the socket down, and the next check reports the session
    /// gone instead of leaving a dead-but-connected UI.
    /// </summary>
    public bool IsPortPresent() =>
        _socket is { State: WebSocketState.Open or WebSocketState.CloseReceived };

    public void Dispose() => Close();
}
