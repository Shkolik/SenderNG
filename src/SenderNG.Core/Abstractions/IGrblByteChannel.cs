/*
 * IGrblByteChannel.cs - raw byte duplex channel for binary protocols (YModem)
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

namespace CNC.Core.Abstractions;

/// <summary>
/// A short-lived raw byte channel over the controller connection, for protocols
/// that are not line-oriented — grblHAL's YModem file upload is the only user
/// today. While a channel is open the service stops its line reader and status
/// poll (the transport's read side belongs to the caller); disposing the channel
/// discards leftover bytes, restarts the reader and re-syncs the status with a
/// fresh <c>?</c>.
/// <para>
/// The channel is only available when the transport supports raw bytes
/// (<see cref="IGrblByteTransport"/>). WebSocket, raw TCP and serial do; a
/// transport without byte mode makes <c>OpenByteChannelAsync</c> return null.
/// </para>
/// </summary>
public interface IGrblByteChannel : IAsyncDisposable
{
    /// <summary>Writes raw bytes (no line terminator is appended).</summary>
    Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>Reads one byte, or -1 when no byte arrived within the timeout.</summary>
    Task<int> ReadByteAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Drops whatever the transport has buffered inbound.</summary>
    void DiscardInput();
}
