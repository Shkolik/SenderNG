/*
 * YModemSender.cs - YModem (XMODEM-CRC variant) file sender for grblHAL uploads
 */

/*

Copyright (c) 2019-2026 Io Engineering (Terje Io)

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

using System.Globalization;
using System.Text;
using CNC.Core.Abstractions;

namespace SenderNG.Modules.SdCard.Core;

/// <summary>The controller ended (or refused) the transfer.</summary>
public class YModemException(string message) : Exception(message);

/// <summary>
/// Sends one file to grblHAL's SD plugin over YModem (XMODEM-CRC framing). The
/// firmware side (<c>ymodem.c</c>) is a receiver that deliberately does NOT send
/// the usual initial <c>'C'</c>: the host starts by writing the first frame, and
/// the controller switches to receive mode when it sees <c>SOH</c>/<c>STX</c>.
/// <list type="bullet">
/// <item>Packet 0 payload is <c>&lt;name&gt;\0&lt;size&gt;\0</c>, zero-padded to 128 bytes.</item>
/// <item>Data packets are 128 or 1024 bytes (SOH/STX + seq + ~seq + payload + CRC16-CCITT).</item>
/// <item>The controller answers ACK (then <c>'C'</c> after packet 0 and after EOT), NAK (retry) or CAN CAN (abort).</item>
/// <item>A cancelled transfer leaves a zero-length file on the card — the client removes
/// that zero-length stub when the upload fails or is cancelled.</item>
/// </list>
/// </summary>
public static class YModemSender
{
    private const byte SOH = 0x01;
    private const byte STX = 0x02;
    private const byte EOT = 0x04;
    private const byte ACK = 0x06;
    private const byte NAK = 0x15;
    private const byte CAN = 0x18;
    private const byte C = (byte)'C';

    private const int MaxRetries = 10;
    private static readonly TimeSpan HeaderReplyWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DataReplyWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TrailingWindow = TimeSpan.FromMilliseconds(500);
    private const long ProgressChunkBytes = 64 * 1024;

    /// <summary>
    /// Uploads <paramref name="content"/> to the controller as
    /// <paramref name="remoteName"/>. <paramref name="contentLength"/> is the
    /// declared size the firmware uses to trim the last packet.
    /// </summary>
    public static async Task UploadAsync(
        IGrblByteChannel channel,
        string remoteName,
        Stream content,
        long contentLength,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(content);
        if (contentLength < 0)
            throw new ArgumentOutOfRangeException(nameof(contentLength));

        // CAN is 0x18, which the normal grbl stream treats as a reset: abort bytes are
        // only safe while the receiver is known to be inside a YModem transfer and has
        // not ended it (received CAN or EOT already acknowledged).
        var receiverEngaged = false;
        var finishing = false;
        try
        {
            await SendHeaderAsync(channel, remoteName, contentLength, cancellationToken,
                () => receiverEngaged = true).ConfigureAwait(false);

            var buffer = new byte[1024];
            var sequence = 1;
            long sent = 0, reported = 0;
            while (sent < contentLength)
            {
                var want = (int)Math.Min(buffer.Length, contentLength - sent);
                var read = await content.ReadAsync(buffer.AsMemory(0, want), cancellationToken)
                    .ConfigureAwait(false);
                if (read <= 0)
                    throw new YModemException(
                        $"The file ended before all {contentLength} bytes were read ({sent} sent).");

                // 128-byte frames for short reads (the firmware trims the last packet
                // by the declared size, so padding is only framing).
                var length = read <= 128 ? 128 : 1024;
                var payload = new byte[length];
                Array.Copy(buffer, payload, read);

                await SendFrameWithRetryAsync(channel, (byte)sequence, payload, length,
                    DataReplyWindow, cancellationToken).ConfigureAwait(false);

                sequence = (sequence + 1) & 0xFF;
                sent += read;
                if (progress is not null && (sent - reported >= ProgressChunkBytes || sent >= contentLength))
                {
                    reported = sent;
                    progress.Report(contentLength == 0 ? 1 : Math.Clamp((double)sent / contentLength, 0, 1));
                }
            }

            // From here the receiver may already be done (EOT can be ACKed/lost):
            // abort bytes would land in the normal parser as a reset.
            finishing = true;
            await FinishAsync(channel, cancellationToken).ConfigureAwait(false);
            progress?.Report(1);
        }
        catch (ReceiverAbortedException)
        {
            // The controller ended the transfer; its stream is already restored.
            throw;
        }
        catch
        {
            if (receiverEngaged && !finishing)
                await AbortAsync(channel).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task SendHeaderAsync(
        IGrblByteChannel channel, string remoteName, long contentLength, CancellationToken ct,
        Action onEngaged)
    {
        var name = Encoding.ASCII.GetBytes(remoteName);
        var size = Encoding.ASCII.GetBytes(contentLength.ToString(CultureInfo.InvariantCulture));
        if (name.Length + 1 + size.Length + 1 > 128)
            throw new YModemException("The file name and size do not fit the YModem header packet.");

        var payload = new byte[128];
        name.CopyTo(payload, 0);
        size.CopyTo(payload, name.Length + 1);

        // The first SOH of the header is what puts the controller into YModem mode
        // (its "initial SOH" trap). From the moment the frame starts going out the
        // receiver may be waiting for packet 0, so a cancel must be answered with
        // CAN even if the ACK has not arrived yet — otherwise the board stays in
        // YModem mode and silently swallows every later command.
        ct.ThrowIfCancellationRequested();
        onEngaged();
        await SendFrameWithRetryAsync(channel, 0, payload, payload.Length, HeaderReplyWindow, ct)
            .ConfigureAwait(false);

        // Packet 0 is acknowledged with ACK followed by 'C' (receiver is ready).
        // Consume the 'C' or it would be read as the reply to the first data packet.
        await ConsumeTrailingByteAsync(channel, TrailingWindow, ct).ConfigureAwait(false);
    }

    private static async Task FinishAsync(IGrblByteChannel channel, CancellationToken ct)
    {
        var reply = await SendAndAwaitAsync(channel, new byte[] { EOT }, DataReplyWindow, ct).ConfigureAwait(false);
        if (reply == CAN)
            throw new ReceiverAbortedException("The controller cancelled the transfer.");
        if (reply != ACK)
            throw new YModemException($"The controller did not acknowledge the end of the transfer ({Describe(reply)}).");

        await ConsumeTrailingByteAsync(channel, TrailingWindow, ct).ConfigureAwait(false);
    }

    private static async Task SendFrameWithRetryAsync(
        IGrblByteChannel channel, byte sequence, byte[] payload, int length,
        TimeSpan replyWindow, CancellationToken ct)
    {
        var frame = BuildFrame(sequence, payload, length);
        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            var reply = await SendAndAwaitAsync(channel, frame, replyWindow, ct).ConfigureAwait(false);
            if (reply == ACK)
                return;
            if (reply == CAN)
                throw new ReceiverAbortedException("The controller cancelled the transfer.");
            if (reply == C)
                continue; // a stale trailing 'C' — resend, do not count it as a failure
            // NAK or timeout: retry the same packet.
        }
        throw new YModemException("The controller did not accept a data packet after 10 attempts.");
    }

    private static async Task<int> SendAndAwaitAsync(
        IGrblByteChannel channel, byte[] bytes, TimeSpan window, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Write the frame whole. A cancellation in the middle of a frame would
        // leave the receiver mid-packet, where the abort CAN pair is swallowed as
        // payload; the frame is a few KB, so let it complete and check the caller's
        // token at the next frame boundary.
        using var write = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await channel.WriteAsync(bytes, write.Token).ConfigureAwait(false);
        return await channel.ReadByteAsync(window, ct).ConfigureAwait(false);
    }

    /// <summary>Reads and discards the controller's trailing <c>'C'</c> byte.</summary>
    private static async Task ConsumeTrailingByteAsync(
        IGrblByteChannel channel, TimeSpan window, CancellationToken ct)
    {
        // A missing byte is not fatal: the next reply is still framed by the
        // controller's own ACK/NAK sequence.
        await channel.ReadByteAsync(window, ct).ConfigureAwait(false);
    }

    private static async Task AbortAsync(IGrblByteChannel channel)
    {
        try
        {
            // CAN CAN is the receiver's abort sequence; it truncates the partial file.
            // It must NOT inherit the caller's token: on a cancel that token is
            // already dead, and without CAN the firmware keeps waiting for the
            // next packet with its stream detached (the board stops answering).
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await channel.WriteAsync(new byte[] { CAN, CAN }, cts.Token).ConfigureAwait(false);
            // Let the receiver consume both CANs and restore its command stream
            // before the caller's next byte (the post-transfer '?' poll) arrives.
            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best effort: the caller's exception is the one worth surfacing.
        }
    }

    /// <summary>SOH/STX + sequence + complement + payload + CRC16 (big-endian).</summary>
    internal static byte[] BuildFrame(byte sequence, byte[] payload, int length)
    {
        var frame = new byte[3 + length + 2];
        frame[0] = length == 128 ? SOH : STX;
        frame[1] = sequence;
        frame[2] = (byte)(sequence ^ 0xFF);
        Array.Copy(payload, 0, frame, 3, length);

        var crc = Crc16(payload.AsSpan(0, length));
        frame[3 + length] = (byte)(crc >> 8);
        frame[4 + length] = (byte)(crc & 0xFF);
        return frame;
    }

    /// <summary>CRC16-CCITT (XMODEM: poly 0x1021, init 0, no reflection).</summary>
    internal static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
        }
        return crc;
    }

    private static string Describe(int reply) => reply switch
    {
        -1 => "no reply",
        ACK => "ACK",
        NAK => "NAK",
        CAN => "CAN",
        _ => $"0x{reply:X2}",
    };

    /// <summary>The receiver ended the transfer itself; never answer it with CAN
    /// (its stream is already back in command mode, where CAN means reset).</summary>
    private sealed class ReceiverAbortedException(string message) : YModemException(message);
}
