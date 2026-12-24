/*
 * ByteChannelTests.cs - raw byte handover for binary sessions (YModem upload)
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

using System.Threading.Channels;
using CNC.Core.Abstractions;
using CNC.Core.Services;

namespace SenderNG.Core.Tests;

/// <summary>
/// A binary protocol (grblHAL's YModem upload) needs the transport's read side
/// exclusively. The service hands it over, refuses ordinary commands meanwhile,
/// and restores line reading + status polling when the channel closes.
/// </summary>
public class ByteChannelTests
{
    // xUnit 2 has no per-test token; the waits are bounded by WaitUntil's deadline.
    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>A transport without byte mode: line protocol only.</summary>
    private sealed class LineOnlyTransport(FakeGrblTransport inner) : IGrblTransport, IPortPresenceCheck
    {
        public bool IsOpen => inner.IsOpen;
        public bool ResetsOnOpen => inner.ResetsOnOpen;
        public void Open(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None) =>
            inner.Open(target, baudRate, resetMode);
        public Task OpenAsync(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
        {
            inner.Open(target, baudRate, resetMode);
            return Task.CompletedTask;
        }
        public void Close() => inner.Close();
        public Task WriteLineAsync(string line) => inner.WriteLineAsync(line);
        public void WriteByte(byte b) => inner.WriteByte(b);
        public Task<string?> ReadLineAsync(CancellationToken ct) => inner.ReadLineAsync(ct);
        public bool IsPortPresent() => true;
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task A_transport_without_byte_mode_reports_no_channel()
    {
        var inner = new FakeGrblTransport();
        using var svc = new RealGrblService(new LineOnlyTransport(inner)) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        Assert.Null(await svc.OpenByteChannelAsync(Ct));
    }

    [Fact]
    public async Task A_channel_carries_raw_bytes_and_restores_the_line_reader()
    {
        var transport = new FakeGrblTransport();
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        MachineState? latest = null;
        using var sub = svc.State.Subscribe(state => latest = state);
        await svc.ConnectAsync("fake");

        var channel = await svc.OpenByteChannelAsync(Ct);
        Assert.NotNull(channel);

        await channel!.WriteAsync(new byte[] { 1, 2, 3 }, Ct);
        Assert.Equal([1, 2, 3], transport.WrittenBytes);

        transport.EnqueueByte(0x06);
        Assert.Equal(0x06, await channel.ReadByteAsync(TimeSpan.FromSeconds(1), Ct));

        // Closing the channel restarts the reader and asks for a fresh status.
        transport.ClearWrittenRawBytes();
        await channel.DisposeAsync();

        Assert.Contains("?", transport.WrittenRawBytes);
        transport.Enqueue("<Run|MPos:1,2,3>");
        await WaitUntil(() => latest?.Status == "Run");
    }

    [Fact]
    public async Task Ordinary_commands_are_refused_while_a_channel_is_open()
    {
        var transport = new FakeGrblTransport();
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        var channel = await svc.OpenByteChannelAsync(Ct);
        Assert.NotNull(channel);

        var send = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.SendAsync("G0 X1"));
        Assert.Contains("byte session", send.Message);

        await channel!.DisposeAsync();
        await svc.SendAsync("G0 X1"); // restored
    }

    [Fact]
    public async Task A_channel_cannot_open_while_a_command_awaits_its_reply()
    {
        var transport = new FakeGrblTransport { AutoReply = false };
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        var exchange = svc.ExchangeAsync("$FI", line => line is "ok" or "error", TimeSpan.FromSeconds(5));
        await WaitUntil(() => transport.Sent.Contains("$FI"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.OpenByteChannelAsync(Ct));

        transport.Enqueue("ok");
        await exchange;
    }

    /// <summary>
    /// Fake transport whose raw byte reads wait for a byte (or the timeout) like
    /// the real transports, instead of returning -1 at once. That is what makes
    /// the handover's quiet-window drain observable in a test.
    /// </summary>
    private sealed class WaitingByteTransport(FakeGrblTransport inner) : IGrblByteTransport, IPortPresenceCheck
    {
        private readonly Channel<byte> _bytes = Channel.CreateUnbounded<byte>();

        public Action? OnDiscard { get; set; }

        public void EnqueueByte(byte value) => _bytes.Writer.TryWrite(value);

        public bool IsOpen => inner.IsOpen;
        public bool ResetsOnOpen => inner.ResetsOnOpen;
        public void Open(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None) =>
            inner.Open(target, baudRate, resetMode);
        public Task OpenAsync(string target, int baudRate, ConnectResetMode resetMode = ConnectResetMode.None)
        {
            inner.Open(target, baudRate, resetMode);
            return Task.CompletedTask;
        }
        public void Close() => inner.Close();
        public Task WriteLineAsync(string line) => inner.WriteLineAsync(line);
        public void WriteByte(byte b) => inner.WriteByte(b);
        public Task<string?> ReadLineAsync(CancellationToken ct) => inner.ReadLineAsync(ct);
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(data, cancellationToken);

        public async Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                return await _bytes.Reader.ReadAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                return -1;
            }
        }

        public void DiscardInput()
        {
            while (_bytes.Reader.TryRead(out _))
            {
                // discard
            }
            inner.DiscardInput();
            var onDiscard = OnDiscard;
            if (onDiscard is not null)
            {
                OnDiscard = null;
                onDiscard();
            }
        }

        public bool IsPortPresent() => true;
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task A_status_report_that_arrives_after_the_handover_does_not_leak_into_the_byte_session()
    {
        // The poll timer can write '?' right before OpenByteChannelAsync and its
        // status report lands a few ms later — after the handover's discard. The
        // upload then reads '<' instead of the YModem header ACK, retries the
        // header ten times and leaves the receiver wedged. Drain until quiet
        // before handing the stream over.
        var inner = new FakeGrblTransport();
        var transport = new WaitingByteTransport(inner);
        using var svc = new RealGrblService(transport) { PollIntervalMs = 50 };
        await svc.ConnectAsync("fake");

        transport.OnDiscard = () => _ = Task.Run(async () =>
        {
            await Task.Delay(20);
            transport.EnqueueByte((byte)'<');
        });

        var channel = await svc.OpenByteChannelAsync(Ct);
        Assert.NotNull(channel);

        // The late status-report byte was drained by the handover, so the first
        // byte the binary protocol reads is the one that arrives afterwards.
        Assert.Equal(-1, await channel!.ReadByteAsync(TimeSpan.FromMilliseconds(700), Ct));
        await channel.DisposeAsync();
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met within the test window");
            await Task.Delay(10, Ct);
        }
    }
}
