/*
 * YModemSenderTests.cs - framing, CRC and retry behaviour of the upload protocol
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
using SenderNG.Modules.SdCard.Core;

namespace SenderNG.Modules.SdCard.Tests;

public class YModemSenderTests
{
    private const byte SOH = 0x01;
    private const byte STX = 0x02;
    private const byte EOT = 0x04;
    private const byte ACK = 0x06;
    private const byte NAK = 0x15;
    private const byte CAN = 0x18;
    private const byte C = 0x43;

    private sealed class CaptureProgress : IProgress<double>
    {
        public double Last { get; private set; } = -1;
        public void Report(double value) => Last = value;
    }

    [Fact]
    public void Crc16_matches_the_xmodem_check_value()
    {
        // The canonical XMODEM CRC check: "123456789" → 0x31C3.
        Assert.Equal(0x31C3, YModemSender.Crc16(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void A_frame_carries_the_sequence_and_its_complement()
    {
        var payload = new byte[128];
        var frame = YModemSender.BuildFrame(0x2A, payload, payload.Length);

        Assert.Equal(SOH, frame[0]);
        Assert.Equal(0x2A, frame[1]);
        Assert.Equal(0xD5, frame[2]);
        Assert.Equal(133, frame.Length);
        // All-zero payload has CRC 0 with init 0.
        Assert.Equal(0, frame[^2]);
        Assert.Equal(0, frame[^1]);
    }

    [Fact]
    public async Task Uploads_a_file_with_a_header_packet_data_and_eot()
    {
        using var content = new MemoryStream(new byte[300]);
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(ACK, C, ACK, ACK, C); // header, data, EOT (each followed by 'C')
        var progress = new CaptureProgress();

        await YModemSender.UploadAsync(channel, "job.nc", content, content.Length, progress,
            TestContext.Current.CancellationToken);

        // Header: SOH, seq 0, name NUL size.
        Assert.Equal(SOH, channel.Written[0]);
        Assert.Equal(0, channel.Written[1]);
        Assert.Equal(0xFF, channel.Written[2]);
        var header = Encoding.ASCII.GetString(channel.Written.GetRange(3, 11).ToArray());
        Assert.StartsWith("job.nc\0" + "300", header);

        // 300 bytes exceed 128 → one STX (1024) packet, sequence 1.
        var dataOffset = 3 + 128 + 2;
        Assert.Equal(STX, channel.Written[dataOffset]);
        Assert.Equal(1, channel.Written[dataOffset + 1]);
        Assert.Equal(0xFE, channel.Written[dataOffset + 2]);

        // End of transfer.
        Assert.Equal(EOT, channel.Written[^1]);
        Assert.Equal(1, progress.Last);
    }

    [Fact]
    public async Task A_short_file_uses_the_128_byte_frame()
    {
        using var content = new MemoryStream(Encoding.ASCII.GetBytes("G0 X1\n"));
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(ACK, C, ACK, ACK, C);

        await YModemSender.UploadAsync(channel, "tiny.nc", content, content.Length, null,
            TestContext.Current.CancellationToken);

        var dataOffset = 3 + 128 + 2;
        Assert.Equal(SOH, channel.Written[dataOffset]);
        Assert.Equal(133, 3 + 128 + 2);
        Assert.Equal(133 + 133 + 1, channel.Written.Count);
    }

    [Fact]
    public async Task An_empty_file_sends_only_the_header_and_eot()
    {
        using var content = new MemoryStream();
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(ACK, C, ACK, C);

        await YModemSender.UploadAsync(channel, "empty.nc", content, 0, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(133 + 1, channel.Written.Count);
        Assert.Equal(EOT, channel.Written[^1]);
    }

    [Fact]
    public async Task A_nak_retries_the_same_packet()
    {
        using var content = new MemoryStream(new byte[100]);
        var channel = new ScriptedByteChannel();
        // header ACK+C, data NAK then ACK, EOT ACK+C
        channel.EnqueueReply(ACK, C, NAK, ACK, ACK, C);

        await YModemSender.UploadAsync(channel, "retry.nc", content, content.Length, null,
            TestContext.Current.CancellationToken);

        // header + two copies of the same 128-byte data frame + EOT
        Assert.Equal(133 + 133 + 133 + 1, channel.Written.Count);
        Assert.Equal(SOH, channel.Written[133]);
        Assert.Equal(SOH, channel.Written[266]);
        Assert.Equal(1, channel.Written[267]);
    }

    [Fact]
    public async Task A_cancelled_upload_still_sends_can_can()
    {
        // The receiver waits for the rest of the packet; without CAN it keeps its
        // stream detached and the controller stops answering commands. The abort
        // bytes must go out even though the caller's token is already dead.
        using var content = new MemoryStream(new byte[300]);
        var channel = new ScriptedByteChannel();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            YModemSender.UploadAsync(channel, "cancel.nc", content, content.Length, null, cts.Token));

        Assert.Equal(CAN, channel.Written[^2]);
        Assert.Equal(CAN, channel.Written[^1]);
    }

    [Fact]
    public async Task A_controller_cancel_aborts_and_signals_can_can()
    {
        using var content = new MemoryStream(new byte[100]);
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(ACK, C, CAN);

        var ex = await Assert.ThrowsAsync<YModemException>(() =>
            YModemSender.UploadAsync(channel, "cancel.nc", content, content.Length, null,
                TestContext.Current.CancellationToken));

        Assert.Contains("cancelled", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CAN, channel.Written[^2]);
        Assert.Equal(CAN, channel.Written[^1]);
    }

    [Fact]
    public async Task Missing_replies_exhaust_the_retries()
    {
        using var content = new MemoryStream(new byte[100]);
        var channel = new ScriptedByteChannel();

        await Assert.ThrowsAsync<YModemException>(() =>
            YModemSender.UploadAsync(channel, "silent.nc", content, content.Length, null,
                TestContext.Current.CancellationToken));

        // Header retried ten times, then aborted.
        Assert.Equal((133 * 10) + 2, channel.Written.Count);
    }
}
