/*
 * SdCardEntry.cs - one file-system entry the controller reported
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

namespace SenderNG.Modules.SdCard.Core;

/// <summary>
/// One entry of a grblHAL file-system listing: <c>[FILE:&lt;path&gt;|SIZE:&lt;n&gt;]</c>.
/// <see cref="Size"/> is -1 for a directory (and for the <c>..</c> parent row);
/// <see cref="IsUnusable"/> marks a name the firmware refuses to run (&gt;40 chars,
/// or containing <c>?</c>, <c>~</c>, <c>!</c>).
/// </summary>
public sealed record SdCardEntry(string Path, string Name, long Size, bool IsUnusable)
{
    /// <summary>A directory row (<c>SIZE:-1</c>), including the <c>..</c> parent.</summary>
    public bool IsDirectory => Size < 0;

    /// <summary>The <c>..</c> row: a directory row the view styles like a folder.</summary>
    public bool IsParent => Name == "..";

    /// <summary>Display name: directories get a trailing slash, the rest their leaf name.</summary>
    public string DisplayName => IsDirectory && Name != ".." ? Name + "/" : Name;

    /// <summary>Human-readable size; empty for directories.</summary>
    public string DisplaySize => IsDirectory ? string.Empty : SdCardProtocol.FormatSize(Size);

    /// <summary>Runnable program row: a file the controller accepts, not a macro.</summary>
    public bool IsRunnable =>
        !IsDirectory && !IsUnusable &&
        !SdCardProtocol.IsBinaryFile(Name) &&
        !Name.EndsWith(".macro", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One mounted file system from <c>$FI</c>:
/// <c>[FS:FatFs@/ size 3.72 GB, free 2.10 GB]</c>. The size/free text is kept as
/// the firmware formatted it (it rounds and may mislabel very large cards), and
/// <see cref="FreeBytes"/> is not available — grblHAL prints preformatted text.
/// </summary>
public sealed record SdCardMountInfo(string Drive, string Path, string SizeText, string FreeText)
{
    /// <summary>What the flyout shows for free space ("2.10 GB free"), or null.</summary>
    public string? FreeSpaceDisplay =>
        FreeText.Length > 0 ? string.Format(CultureInfo.InvariantCulture, "{0} free", FreeText) : null;
}
