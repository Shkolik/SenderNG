/*
 * GrblExchangeResult.cs - reply lines and terminal line of a multi-line command exchange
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

using System.Globalization;

namespace CNC.Core.Abstractions;

/// <summary>
/// Outcome of a multi-line controller exchange (<c>$F</c> listing, <c>$F&lt;=</c>
/// dump, <c>$FI</c>…). <see cref="Lines"/> holds every reply line before the
/// terminal one; <see cref="Terminal"/> is the controller's own terminator,
/// usually <c>ok</c> or <c>error:NN</c> — kept rather than thrown so a caller can
/// map a command-specific error (e.g. <c>error:64</c> "SD card not mounted")
/// instead of treating every non-ok reply as a transport failure.
/// </summary>
public sealed record GrblExchangeResult(IReadOnlyList<string> Lines, string Terminal)
{
    /// <summary>The controller accepted the command.</summary>
    public bool IsOk => Terminal.Equals("ok", StringComparison.OrdinalIgnoreCase);

    /// <summary>The controller rejected the command (<c>error</c> / <c>error:NN</c>).</summary>
    public bool IsError =>
        Terminal.Equals("error", StringComparison.OrdinalIgnoreCase) ||
        Terminal.StartsWith("error:", StringComparison.OrdinalIgnoreCase);

    /// <summary>The numeric code of an <c>error:NN</c> terminal line, when present.</summary>
    public int? ErrorCode =>
        IsError && Terminal.Length > 6 &&
        int.TryParse(Terminal[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
            ? code
            : null;
}
