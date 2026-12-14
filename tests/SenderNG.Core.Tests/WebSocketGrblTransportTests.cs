/*
 * WebSocketGrblTransportTests.cs - grblHAL WebSocket transport tests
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

using System.Text;
using CNC.Core.Services;

namespace SenderNG.Core.Tests;

public class WebSocketGrblTransportTests
{
    [Fact]
    public async Task Raw_bytes_roundtrip_over_the_websocket()
    {
        await using var server = FakeGrblWebSocketServer.Start();
        using var transport = new WebSocketGrblTransport();
        await transport.OpenAsync($"ws://127.0.0.1:{server.Port}", 0);

        var payload = new byte[] { 0x01, 0x00, 0xFF, 0x04 };
        await transport.WriteAsync(payload, CancellationToken.None);
        Assert.Equal(payload, await server.ReadMessageAsync());

        await server.SendRawAsync(new byte[] { 0x06, 0x18 }, binary: true);
        Assert.Equal(0x06, await transport.ReadByteAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0x18, await transport.ReadByteAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(-1, await transport.ReadByteAsync(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task A_utf8_character_split_across_frames_decodes_correctly()
    {
        await using var server = FakeGrblWebSocketServer.Start();
        using var transport = new WebSocketGrblTransport();
        await transport.OpenAsync($"ws://127.0.0.1:{server.Port}", 0);

        var bytes = Encoding.UTF8.GetBytes("ok \u00E9\u20AC\n");
        // Binary frames (text frames must be valid UTF-8 each) cut inside the
        // two-byte 'é' so one frame ends mid-character.
        await server.SendRawAsync(bytes[..4], binary: true);
        await server.SendRawAsync(bytes[4..], binary: true);

        Assert.Equal("ok \u00E9\u20AC", await transport.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Lines_and_realtime_bytes_roundtrip_over_a_websocket()
    {
        await using var server = FakeGrblWebSocketServer.Start();
        using var transport = new WebSocketGrblTransport();

        await transport.OpenAsync($"ws://127.0.0.1:{server.Port}", 0);

        Assert.True(transport.IsOpen);
        Assert.False(transport.ResetsOnOpen);

        await transport.WriteLineAsync("$I");
        Assert.Equal("$I\n", Encoding.UTF8.GetString(await server.ReadMessageAsync()));

        transport.WriteByte((byte)'?');
        Assert.Equal(new[] { (byte)'?' }, await server.ReadMessageAsync());

        // Two lines in one message.
        await server.SendTextAsync("<Idle|WPos:0,0,0>\nok\n");
        Assert.Equal("<Idle|WPos:0,0,0>", await transport.ReadLineAsync(CancellationToken.None));
        Assert.Equal("ok", await transport.ReadLineAsync(CancellationToken.None));

        // One line split across two messages must not surface early.
        await server.SendTextAsync("[VER:1.1f]");
        var pending = transport.ReadLineAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);
        await server.SendTextAsync("\n");
        Assert.Equal("[VER:1.1f]", await pending);
    }

    [Fact]
    public async Task RawTcp_endpoint_is_rejected()
    {
        using var transport = new WebSocketGrblTransport();

        await Assert.ThrowsAsync<ArgumentException>(
            () => transport.OpenAsync("192.168.5.1:23", 0));
    }

    [Fact]
    public async Task Remote_close_ends_the_reader()
    {
        await using var server = FakeGrblWebSocketServer.Start();
        using var transport = new WebSocketGrblTransport();
        await transport.OpenAsync($"ws://127.0.0.1:{server.Port}", 0);

        var read = transport.ReadLineAsync(CancellationToken.None);
        await server.CloseAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => read);
    }
}
