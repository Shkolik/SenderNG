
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

using System.Net.Sockets;
using System.Text;
using CNC.Core.Abstractions;

namespace CNC.Core.Services;

/// <summary>
/// <see cref="IGrblTransport"/> over a plain TCP socket, for grblHAL boards with
/// an Ethernet/WiFi interface (the controller listens on a TCP port and answers
/// the same grbl line protocol with '\n' line endings). The target is a
/// "host:port" string ("host" alone defaults to port 23). Read is
/// line-buffered so status reports and command replies flow through
/// <see cref="RealGrblService"/> unchanged.
/// </summary>
public sealed class TcpGrblTransport : IGrblByteTransport, IPortPresenceCheck
{
    private const int DefaultPort = 23;

    private TcpClient? _client;
    private NetworkStream? _stream;
    private StreamReader? _reader;

    public bool IsOpen => _client is { Connected: true };

    /// <summary>Opening a TCP connection never resets the controller (no DTR line).</summary>
    public bool ResetsOnOpen => false;

    /// <summary>Parse a "host:port" endpoint ("host" defaults to port 23). IPv6 hosts must be bracketed ([::1]:23).</summary>
    public static bool TryParseEndpoint(string? target, out string host, out int port)
    {
        var t = target?.Trim() ?? string.Empty;
        // A WebSocket target carries its own scheme and needs WebSocketGrblTransport.
        if (t.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            host = string.Empty;
            port = 0;
            return false;
        }
        return NetworkEndpoint.TryParseHostPort(t, DefaultPort, out host, out port);
    }

    public void Open(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
        => OpenAsync(target, baudRate, resetMode).GetAwaiter().GetResult();

    /// <summary>
    /// Connect without blocking the caller: the OS connect can take seconds on a
    /// dead address, and the previous <c>Wait(5s)</c> froze the UI thread for the
    /// whole window. Bounded at five seconds; cancellation/timeout surfaces as a
    /// descriptive <see cref="TimeoutException"/>.
    /// </summary>
    public async Task OpenAsync(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
    {
        // Reset mode is serial-only; a network console has no DTR/RTS line.
        _ = resetMode;
        Close();

        if (!TryParseEndpoint(target, out var host, out var port))
            throw new ArgumentException($"Invalid network endpoint: '{target}'. Expected host or host:port.", nameof(target));

        var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            // Bound the connect so a dead address can't hold the caller (the UI
            // thread) for the OS's default ~21s timeout.
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException($"Connection to {target} timed out.");
        }
        catch
        {
            client.Dispose();
            throw;
        }

        _client = client;
        _stream = client.GetStream();
        // leaveOpen: the reader is recreated when a byte session discards buffered
        // input; disposing it must not close the socket.
        _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
    }

    public void Close()
    {
        _reader?.Dispose();
        _reader = null;
        _stream?.Dispose();
        _stream = null;
        _client?.Dispose();
        _client = null;
    }

    public Task WriteLineAsync(string line)
    {
        var stream = _stream;
        if (stream is null || _client is not { Connected: true })
            throw new InvalidOperationException("Not connected.");

        // grbl over TCP uses '\n' line endings (grblHAL Ethernet).
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(bytes, 0, bytes.Length);
        return Task.CompletedTask;
    }

    public void WriteByte(byte b)
    {
        var stream = _stream;
        if (stream is null || _client is not { Connected: true })
            throw new InvalidOperationException("Not connected.");
        stream.WriteByte(b);
    }

    // ---- raw byte mode (YModem upload) ----------------------------------

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var stream = _stream;
        if (stream is null || _client is not { Connected: true })
            throw new InvalidOperationException("Not connected.");
        return stream.WriteAsync(data, cancellationToken).AsTask();
    }

    public async Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var stream = _stream;
        if (stream is null || _client is not { Connected: true })
            return -1;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var buffer = new byte[1];
            var read = await stream.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
            return read == 0 ? -1 : buffer[0];
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (ObjectDisposedException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Drops buffered input: the <see cref="StreamReader"/> may hold bytes it read
    /// ahead, so it is replaced, and the socket's own buffer is drained.
    /// </summary>
    public void DiscardInput()
    {
        try
        {
            _reader?.Dispose();
            _reader = _stream is null ? null : new StreamReader(
                _stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);

            if (_client is { Connected: true } && _stream is not null)
            {
                var drain = new byte[256];
                while (_client.Client.Available > 0 && _stream.Read(drain, 0, Math.Min(drain.Length, _client.Client.Available)) > 0)
                {
                    // discard
                }
            }
        }
        catch
        {
            // Best effort: a failed drain just leaves stale bytes for the protocol's
            // own retry path.
        }
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        var reader = _reader;
        if (reader is null || _client is not { Connected: true })
            throw new OperationCanceledException(ct);

        try
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                // Remote closed the connection: signal the reader loop to end.
                throw new OperationCanceledException(ct);
            }
            return line;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            // Socket reset / remote close.
            throw new OperationCanceledException(ct);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// Socket-level liveness. A peer that closed (or a dropped link) surfaces as
    /// readable-with-no-data or a poll error, neither of which
    /// <see cref="TcpClient.Connected"/> alone reports.
    /// </summary>
    public bool IsPortPresent()
    {
        try
        {
            if (_client is not { Connected: true } || _stream is null)
                return false;
            var socket = _client.Client;
            if (socket is null || !socket.Connected)
                return false;
            // SelectRead with a zero timeout: true when data is buffered OR the
            // socket is closed/failed. A closed peer reads as available == 0.
            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch
        {
            return false; // disposed/failed socket → gone
        }
    }

    public void Dispose() => Close();
}
