/*
 * FakeGrblWebSocketServer.cs - minimal in-process WebSocket server for tests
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

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace SenderNG.Core.Tests;

/// <summary>
/// Minimal in-process WebSocket server: performs the HTTP upgrade and exchanges
/// unmasked server frames with the masked client frames. Enough to exercise the
/// transport and the network selection on every OS without an ASP.NET dependency.
/// An optional <see cref="Respond"/> callback makes it a tiny grbl controller.
/// </summary>
internal sealed class FakeGrblWebSocketServer : IAsyncDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte[]> _received = Channel.CreateUnbounded<byte[]>();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _session;
    private TcpClient? _client;
    private NetworkStream? _stream;

    private FakeGrblWebSocketServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _session = Task.Run(RunAsync);
    }

    /// <summary>When set, each incoming message is passed here and a non-empty reply is sent back.</summary>
    public Func<string, string?>? Respond { get; init; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public static FakeGrblWebSocketServer Start(Func<string, string?>? respond = null) =>
        new() { Respond = respond };

    public async Task<byte[]> ReadMessageAsync()
    {
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return await _received.Reader.ReadAsync(_cts.Token);
    }

    public Task SendTextAsync(string text) =>
        SendFrameAsync(0x1, Encoding.UTF8.GetBytes(text));

    /// <summary>Sends an arbitrary (possibly binary, possibly split-UTF-8) frame.</summary>
    public Task SendRawAsync(byte[] bytes, bool binary = false) =>
        SendFrameAsync(binary ? 0x2 : 0x1, bytes);

    public async Task CloseAsync()
    {
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SendFrameAsync(0x8, []);
        _received.Writer.TryComplete();
    }

    private async Task RunAsync()
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(_cts.Token);
            _stream = _client.GetStream();
            await HandshakeAsync(_stream, _cts.Token);
            _ready.TrySetResult();

            while (!_cts.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(_stream, _cts.Token);
                if (frame is not { } f)
                    return;

                switch (f.Opcode)
                {
                    case 0x1 or 0x2:
                        _received.Writer.TryWrite(f.Payload);
                        var reply = Respond?.Invoke(Encoding.UTF8.GetString(f.Payload));
                        if (!string.IsNullOrEmpty(reply))
                            await SendTextAsync(reply);
                        break;
                    case 0x8:
                        _received.Writer.TryComplete();
                        return;
                    case 0x9: // ping → pong
                        await SendFrameAsync(0xA, f.Payload);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _ready.TrySetException(new IOException("The fake WebSocket server stopped before the handshake."));
            _received.Writer.TryComplete();
        }
    }

    private static async Task HandshakeAsync(NetworkStream stream, CancellationToken ct)
    {
        var request = new StringBuilder();
        var one = new byte[1];
        while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, ct) == 0)
                throw new IOException("Client closed before the WebSocket handshake completed.");
            request.Append((char)one[0]);
            if (request.Length > 8192)
                throw new IOException("WebSocket handshake request too large.");
        }

        var key = request.ToString()
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l["Sec-WebSocket-Key:".Length..].Trim())
            .FirstOrDefault()
            ?? throw new IOException("WebSocket handshake has no Sec-WebSocket-Key.");

        var accept = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
        var response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
    }

    private async Task SendFrameAsync(int opcode, byte[] payload)
    {
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stream = _stream ?? throw new InvalidOperationException("No client.");
        await _writeLock.WaitAsync(_cts.Token);
        try
        {
            var header = new List<byte> { (byte)(0x80 | opcode) };
            if (payload.Length < 126)
            {
                header.Add((byte)payload.Length);
            }
            else if (payload.Length <= ushort.MaxValue)
            {
                header.Add(126);
                header.Add((byte)(payload.Length >> 8));
                header.Add((byte)(payload.Length & 0xFF));
            }
            else
            {
                header.Add(127);
                for (var shift = 56; shift >= 0; shift -= 8)
                    header.Add((byte)((long)payload.Length >> shift));
            }

            var frame = new byte[header.Count + payload.Length];
            header.CopyTo(frame);
            payload.CopyTo(frame, header.Count);
            await stream.WriteAsync(frame, _cts.Token);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<(int Opcode, byte[] Payload)?> ReadFrameAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[2];
        if (!await ReadExactAsync(stream, header, ct))
            return null;

        var opcode = header[0] & 0x0F;
        var masked = (header[1] & 0x80) != 0;
        long length = header[1] & 0x7F;

        if (length == 126)
        {
            var extended = new byte[2];
            if (!await ReadExactAsync(stream, extended, ct))
                return null;
            length = (extended[0] << 8) | extended[1];
        }
        else if (length == 127)
        {
            var extended = new byte[8];
            if (!await ReadExactAsync(stream, extended, ct))
                return null;
            length = 0;
            foreach (var b in extended)
                length = (length << 8) | b;
        }

        var mask = new byte[4];
        if (masked && !await ReadExactAsync(stream, mask, ct))
            return null;

        var payload = new byte[length];
        if (length > 0 && !await ReadExactAsync(stream, payload, ct))
            return null;
        if (masked)
        {
            for (var i = 0; i < payload.Length; i++)
                payload[i] ^= mask[i % 4];
        }

        return (opcode, payload);
    }

    private static async Task<bool> ReadExactAsync(
        NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _session; } catch { /* expected on teardown */ }
        _stream?.Dispose();
        _client?.Dispose();
        _writeLock.Dispose();
        _cts.Dispose();
    }
}
