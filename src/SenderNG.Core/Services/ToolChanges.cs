/*
 * ToolChanges.cs - tool-change blocks in a loaded program and the M6 -> pause rewrite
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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CNC.Core.Services;

/// <summary>
/// How this machine handles a CAM file's tool changes. <see cref="Ask"/> is the
/// unset state: a file with tool changes asks the operator and the answer can be
/// remembered into the profile. <see cref="Native"/> sends <c>M6</c> verbatim (a
/// real ATC, or an operator who knows the board takes it). <see cref="Pause"/>
/// never sends <c>M6</c>: the tool-change block runs as its program pause instead.
/// </summary>
public enum ToolChangeMode
{
    Ask = 0,
    Native = 1,
    Pause = 2,
}

/// <summary>The operator's answer to the load-time tool-change question.</summary>
public enum ToolChangeLoadChoice
{
    /// <summary>Load the file as written — <c>M6</c> goes to the controller.</summary>
    Proceed = 0,

    /// <summary>Load an in-memory copy whose <c>M6</c> blocks are program pauses.</summary>
    Convert = 1,
}

/// <summary>
/// One tool change in a loaded program, as the operator meets it: the pause point
/// (<c>M0</c> when the file has one, otherwise the <c>M6</c>), the tool it selects
/// and the CAM's message for it. Data only — no controller knowledge.
/// </summary>
/// <param name="Sequence">1-based send order of the pause point.</param>
/// <param name="FileLine">1-based file line of the pause point.</param>
/// <param name="M6Sequence">Send order of the <c>M6</c> line; 0 when the block is pause-only.</param>
/// <param name="M6FileLine">File line of the <c>M6</c>; 0 when the block is pause-only.</param>
/// <param name="Tool">Tool number from the adjacent <c>T</c> word, when the CAM wrote one.</param>
/// <param name="Message">Text of the adjacent <c>(MSG, …)</c>, verbatim.</param>
/// <param name="HasPause">True when the file already carries the <c>M0</c> for this change.</param>
public sealed record ToolChangeBlock(
    int Sequence,
    int FileLine,
    int M6Sequence,
    int M6FileLine,
    int? Tool,
    string? Message,
    bool HasPause);

/// <summary>
/// Finds the tool-change blocks in an already-parsed program and rewrites them into
/// program pauses. One pass over the entries the load gate produced — no second
/// parse — so the count, the card text and the converter all read the same truth.
/// <para>
/// Recognised shapes: <c>T</c>+<c>M6</c>+<c>(MSG)</c>+<c>M0</c> (FlatCAM original),
/// <c>T</c>+<c>M0</c>+<c>(MSG)</c> (converted / universal output), and
/// <c>M6 (MSG, …)</c> on one line (SenderNG's Excellon converter). A bare
/// <c>M0</c> with neither a tool nor a message next to it is a plain program pause,
/// not a tool change.
/// </para>
/// </summary>
public static class ToolChangeScan
{
    // Word-anchored so M06/M6/M00 all match and a longer number never does.
    private static readonly Regex M6Word = new(@"(?<![A-Z0-9])M0*6(?![0-9])", RegexOptions.Compiled);
    private static readonly Regex PauseWord = new(@"(?<![A-Z0-9])M0*0(?![0-9])", RegexOptions.Compiled);
    private static readonly Regex ToolWord = new(@"(?<![A-Z0-9])T([0-9]+)(?![0-9.])", RegexOptions.Compiled);
    private static readonly Regex MsgWord = new(
        @"\(\s*MSG\s*,(?<text>[^)]*)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The tool-change blocks in send order.</summary>
    public static IReadOnlyList<ToolChangeBlock> Scan(IReadOnlyList<GCodeProgramEntry> entries)
    {
        var blocks = new List<ToolChangeBlock>();
        if (entries.Count == 0)
            return blocks;

        // Entry indices consumed as a block's pause, so the pause-only pass below
        // cannot claim the same M0 twice.
        var claimed = new HashSet<int>();
        int? pendingTool = null;

        for (var i = 0; i < entries.Count; i++)
        {
            var code = CodeOf(entries[i].Text);
            if (code.Length == 0)
                continue;

            if (ToolWord.Match(code) is { Success: true } toolMatch
                && int.TryParse(toolMatch.Groups[1].Value, out var tool))
            {
                pendingTool = tool;
            }

            if (!M6Word.IsMatch(code))
                continue;

            var message = MessageOf(entries[i].Text) ?? MessageNear(entries, i, 2);
            var pauseIndex = FindPause(entries, i, claimed);

            blocks.Add(new ToolChangeBlock(
                pauseIndex >= 0 ? entries[pauseIndex].Sequence : entries[i].Sequence,
                pauseIndex >= 0 ? entries[pauseIndex].FileLine : entries[i].FileLine,
                entries[i].Sequence,
                entries[i].FileLine,
                pendingTool,
                message,
                pauseIndex >= 0));

            if (pauseIndex >= 0)
                claimed.Add(pauseIndex);

            pendingTool = null;
        }

        // Pause-only blocks: a converted file (or the Excellon universal output) has
        // T + (MSG) + M0 and no M6 at all.
        for (var i = 0; i < entries.Count; i++)
        {
            if (claimed.Contains(i))
                continue;

            var code = CodeOf(entries[i].Text);
            if (!PauseWord.IsMatch(code))
                continue;

            var message = MessageOf(entries[i].Text) ?? MessageNear(entries, i, 2);
            var tool = ToolNear(entries, i, 2);
            if (message is null && tool is null)
                continue; // a plain program pause, not a tool change

            blocks.Add(new ToolChangeBlock(
                entries[i].Sequence, entries[i].FileLine, 0, 0, tool, message, true));
            claimed.Add(i);
        }

        return blocks.OrderBy(b => b.Sequence).ToArray();
    }

    /// <summary>True when this line is a program pause (<c>M0</c>/<c>M00</c>), comments
    /// ignored — how the run card recognises a pause that is not a tool change.</summary>
    public static bool IsProgramPause(string text) => PauseWord.IsMatch(CodeOf(text));

    /// <summary>
    /// Rewrites the <c>M6</c> line of every tool-change block into the pause the
    /// block means: dropped when the file already carries its <c>M0</c>, replaced
    /// with <c>M0</c> when it does not. Line count and line numbers are preserved
    /// (the program grid and the block scan stay aligned), and a pause-only file
    /// comes back unchanged.
    /// </summary>
    /// <param name="program">The parsed program the blocks came from.</param>
    /// <param name="text">Its source text.</param>
    /// <param name="rewritten">Number of <c>M6</c> lines removed or replaced.</param>
    public static string ToPauseProgram(GCodeProgram program, string text, out int rewritten)
    {
        ArgumentNullException.ThrowIfNull(program);
        rewritten = 0;

        if (string.IsNullOrEmpty(text) || program.ToolChanges.Count == 0)
            return text;

        var lines = SplitLines(text);
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);

        foreach (var block in program.ToolChanges)
        {
            if (block.M6FileLine <= 0)
                continue;

            var index = block.M6FileLine - 1;
            if (index < 0 || index >= lines.Count)
                continue;

            var line = lines[index];
            if (block.HasPause)
            {
                // The file's own M0 is the pause; the M6 is the only unsupported word.
                var stripped = M6Word.Replace(line, string.Empty).TrimEnd();
                lines[index] = string.IsNullOrWhiteSpace(stripped) ? string.Empty : stripped;
            }
            else
            {
                lines[index] = M6Word.Replace(line, "M0");
            }

            rewritten++;
        }

        return string.Join(crlf ? "\r\n" : "\n", lines);
    }

    /// <summary>Comment- and string-free view of a line: parenthesised comments and
    /// everything after <c>;</c> removed, so a "M6" written in prose never matches.</summary>
    private static string CodeOf(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var code = Regex.Replace(text, @"\([^)]*\)", " ");
        var semi = code.IndexOf(';');
        if (semi >= 0)
            code = code[..semi];

        return code.Trim();
    }

    /// <summary>The <c>(MSG, …)</c> text on this line, when present.</summary>
    private static string? MessageOf(string text)
    {
        var match = MsgWord.Match(text ?? string.Empty);
        return match.Success ? match.Groups["text"].Value.Trim() : null;
    }

    /// <summary>Nearest <c>(MSG, …)</c> within <paramref name="radius"/> lines, closest first.</summary>
    private static string? MessageNear(IReadOnlyList<GCodeProgramEntry> entries, int index, int radius)
    {
        for (var distance = 1; distance <= radius; distance++)
        {
            var after = index + distance;
            if (after < entries.Count && MessageOf(entries[after].Text) is { } m1)
                return m1;

            var before = index - distance;
            if (before >= 0 && MessageOf(entries[before].Text) is { } m2)
                return m2;
        }

        return null;
    }

    /// <summary>Nearest <c>T</c> word within <paramref name="radius"/> lines, closest first.</summary>
    private static int? ToolNear(IReadOnlyList<GCodeProgramEntry> entries, int index, int radius)
    {
        for (var distance = 1; distance <= radius; distance++)
        {
            var before = index - distance;
            if (before >= 0 && ToolNumberOf(entries[before].Text) is { } t1)
                return t1;

            var after = index + distance;
            if (after < entries.Count && ToolNumberOf(entries[after].Text) is { } t2)
                return t2;
        }

        return null;
    }

    private static int? ToolNumberOf(string text)
    {
        var code = CodeOf(text);
        var match = ToolWord.Match(code);
        return match.Success && int.TryParse(match.Groups[1].Value, out var tool) ? tool : null;
    }

    /// <summary>
    /// The block's own <c>M0</c>, searched just after the <c>M6</c> (comments in
    /// between are skipped, a real command ends the search) and just before it
    /// (comments only), never one already claimed by another block.
    /// </summary>
    private static int FindPause(IReadOnlyList<GCodeProgramEntry> entries, int m6Index,
        HashSet<int> claimed)
    {
        for (var i = m6Index + 1; i < entries.Count && i <= m6Index + 3; i++)
        {
            if (claimed.Contains(i))
                continue;

            var code = CodeOf(entries[i].Text);
            if (code.Length == 0)
                continue; // comment-only line: the message usually lives here

            return PauseWord.IsMatch(code) ? i : -1;
        }

        for (var i = m6Index - 1; i >= 0 && i >= m6Index - 2; i--)
        {
            if (claimed.Contains(i))
                continue;

            var code = CodeOf(entries[i].Text);
            if (code.Length == 0)
                continue;

            return PauseWord.IsMatch(code) ? i : -1;
        }

        return -1;
    }

    /// <summary>Same split the load gate uses, so indices match entry file lines.</summary>
    private static List<string> SplitLines(string text) =>
        [.. text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None)];
}
