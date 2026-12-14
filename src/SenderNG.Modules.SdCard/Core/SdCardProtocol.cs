/*
 * SdCardProtocol.cs - grblHAL file-system command spellings and reply parsers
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
/// The grblHAL SD plugin's host-facing command set (Plugin_SD_card: sdcard.c,
/// fs_stream.c) and the parsers for its reply lines. Everything here is pure so
/// it can be tested against captured controller output.
/// </summary>
public static class SdCardProtocol
{
    /// <summary>Mount the card as the root file system.</summary>
    public const string Mount = "$FM";

    /// <summary>Mount information: one <c>[FS:...]</c> line per mounted drive.</summary>
    public const string MountInfo = "$FI";

    /// <summary>List CNC-related file types (the filtered listing).</summary>
    public const string List = "$F";

    /// <summary>List every file type.</summary>
    public const string ListAll = "$F+";

    /// <summary>Change the current working directory (builds that have it).</summary>
    public const string ChangeDirectoryPrefix = "$CWD=";

    /// <summary>Older builds navigate folders through the run command's argument.</summary>
    public const string LegacyChangeDirectoryPrefix = "$F=";

    /// <summary>Dump a file's text to the host (Idle/Check only).</summary>
    public const string DumpPrefix = "$F<=";

    /// <summary>Delete a file.</summary>
    public const string DeletePrefix = "$FD=";

    /// <summary>Create a directory (present in the same builds as <c>$FD=</c>).</summary>
    public const string MakeDirectoryPrefix = "$FMD=";

    /// <summary>Remove an empty directory.</summary>
    public const string RemoveDirectoryPrefix = "$FRD=";

    /// <summary>Print the current working directory (<c>[CWD:...]</c>).</summary>
    public const string WorkingDirectory = "$PWD";

    /// <summary>The <c>[NEWOPT:]</c> build that introduced <c>$CWD=</c>.</summary>
    public const int ChangeDirectoryBuild = 20260311;

    /// <summary>Folder commands (<c>$FMD=</c>/<c>$FRD=</c>) exist from this FS-stream revision.</summary>
    public const int FolderCommandsBuild = 20260726;

    /// <summary>Extensions whose bytes are not text: <c>$F&lt;=</c> is a text dump and would
    /// corrupt them, so the module does not offer Download for these.</summary>
    private static readonly string[] BinaryExtensions =
    [
        "bin", "dat", "hex", "elf", "svf", "img", "iso",
        "png", "jpg", "jpeg", "gif", "bmp", "webp", "pdf",
        "zip", "gz", "7z", "rar", "tar",
        "wav", "mp3", "ogg", "exe", "dll", "so", "stl", "3mf", "obj",
    ];

    /// <summary>True when the name looks binary and must not be saved through the text dump.</summary>
    public static bool IsBinaryFile(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1)
            return false;
        var extension = name[(dot + 1)..];
        return BinaryExtensions.Any(e => e.Equals(extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A reply terminator: grblHAL answers a command with <c>ok</c> or
    /// <c>error</c>/<c>error:NN</c>. Multi-line replies end with exactly one of
    /// these after their content lines.
    /// </summary>
    public static bool IsTerminal(string line) =>
        line == "ok" || line == "error" ||
        line.StartsWith("error:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parse one listing row. The path is taken verbatim up to the LAST
    /// <c>|SIZE:</c> so a file name containing <c>|</c> or <c>:</c> (the firmware
    /// only rejects <c>?</c>, <c>~</c>, <c>!</c>) cannot shift the fields.
    /// </summary>
    public static SdCardEntry? ParseEntry(string line)
    {
        if (line is null || !line.StartsWith("[FILE:", StringComparison.Ordinal) || !line.EndsWith(']'))
            return null;

        var body = line.AsSpan(6, line.Length - 7);
        var sizeIndex = body.LastIndexOf("|SIZE:", StringComparison.Ordinal);
        if (sizeIndex <= 0)
            return null;

        var path = body[..sizeIndex].ToString();
        var rest = body[(sizeIndex + 6)..];
        var unusable = rest.EndsWith("|UNUSABLE", StringComparison.Ordinal);
        if (unusable)
            rest = rest[..^"|UNUSABLE".Length];

        if (!long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
            return null;

        return new SdCardEntry(path, LeafName(path), size, unusable);
    }

    /// <summary>Parse one <c>[FS:FatFs@/ size 3.72 GB, free 2.10 GB]</c> line.</summary>
    public static SdCardMountInfo? ParseMountInfo(string line)
    {
        if (line is null || !line.StartsWith("[FS:", StringComparison.Ordinal) || !line.EndsWith(']'))
            return null;

        var body = line[4..^1];
        var at = body.IndexOf('@');
        if (at <= 0)
            return null;

        var drive = body[..at];
        var rest = body[(at + 1)..];
        var sizeIndex = rest.IndexOf(" size ", StringComparison.Ordinal);
        if (sizeIndex < 0)
            return new SdCardMountInfo(drive, rest, string.Empty, string.Empty);

        var path = rest[..sizeIndex];
        var tail = rest[(sizeIndex + " size ".Length)..];
        var freeIndex = tail.IndexOf(", free ", StringComparison.Ordinal);
        return freeIndex < 0
            ? new SdCardMountInfo(drive, path, tail, string.Empty)
            : new SdCardMountInfo(drive, path, tail[..freeIndex], tail[(freeIndex + ", free ".Length)..]);
    }

    /// <summary>Parse the <c>[CWD:/sub]</c> reply of <c>$PWD</c>.</summary>
    public static string? ParseWorkingDirectory(string line)
    {
        if (line is null || !line.StartsWith("[CWD:", StringComparison.Ordinal) || !line.EndsWith(']'))
            return null;

        return line[5..^1];
    }

    /// <summary>The last path segment, preserving <c>..</c> and a bare root.</summary>
    public static string LeafName(string path)
    {
        if (path.Length == 0)
            return path;
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? trimmed : trimmed[(slash + 1)..];
    }

    /// <summary>Human-readable size; the listing's -1 (directory) renders empty.</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes < 0)
            return string.Empty;
        if (bytes < 1024)
            return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
        if (bytes < 1024L * 1024)
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#} KB", bytes / 1024.0);
        if (bytes < 1024L * 1024 * 1024)
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#} MB", bytes / (1024.0 * 1024));
        return string.Format(CultureInfo.InvariantCulture, "{0:0.#} GB", bytes / (1024.0 * 1024 * 1024));
    }

    /// <summary>
    /// True when a name can be written to the controller's storage. The firmware
    /// only checks length (&gt;40 = unusable) and the characters <c>?</c>, <c>~</c>,
    /// <c>!</c>; this is deliberately stricter where the protocol would break:
    /// no path separators (the upload name is relative to the cwd), no
    /// <c>|</c>/<c>:</c> (listing fields), ASCII only (the YModem header is
    /// narrow chars).
    /// </summary>
    public static bool IsValidUploadName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 40)
            return false;
        if (name is "." or "..")
            return false;
        foreach (var c in name)
        {
            if (c is '?' or '~' or '!' or '|' or ':' or '/' or '\\')
                return false;
            if (c < ' ' || c > '~')
                return false;
        }
        return true;
    }

    /// <summary>
    /// The file extension the filtered listing shows. An upload whose extension is
    /// outside the firmware's whitelist would exist but be invisible in the default
    /// listing, so the module offers to normalize it (e.g. <c>.g</c> → <c>.nc</c>).
    /// </summary>
    public static readonly string[] ListedExtensions =
        ["nc", "ncc", "ngc", "cnc", "gcode", "txt", "text", "tap", "macro"];

    /// <summary>Whether <c>$F</c> (as opposed to <c>$F+</c>) lists this name.</summary>
    public static bool IsListedFileType(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1)
            return false;
        var extension = name[(dot + 1)..];
        return ListedExtensions.Any(e => e.Equals(extension, StringComparison.OrdinalIgnoreCase));
    }
}
