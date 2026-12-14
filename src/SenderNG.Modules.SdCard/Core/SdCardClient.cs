/*
 * SdCardClient.cs - the module's controller-storage client (list, mount, dump, delete)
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

using System.Text;
using CNC.Core.Abstractions;
using CNC.Core.Services;

namespace SenderNG.Modules.SdCard.Core;

/// <summary>The controller rejected a file-system command (<c>error:NN</c>).</summary>
public sealed class SdCardCommandException(int? errorCode, string reply)
    : Exception($"Controller rejected the request ({reply}).")
{
    public int? ErrorCode { get; } = errorCode;
}

/// <summary>The controller is not idle, so file operations would be refused or
/// silently dropped (while a controller-driven job streams, non-realtime input
/// is discarded without a reply).</summary>
public sealed class SdCardBusyException()
    : Exception("The controller is busy; file operations need an idle machine.");

/// <summary>
/// Serialized access to the controller's file system over the ordinary command
/// channel. Every operation needs an idle controller; the service's FIFO already
/// serializes commands, and this client additionally refuses to start an
/// operation while another is in flight (a listing and a dump must never
/// interleave their reply lines).
/// </summary>
public sealed class SdCardClient : IDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How often a dump reports progress: per line would post tens of
    /// thousands of UI updates for a large program.</summary>
    private const int ProgressChunkBytes = 4096;

    private readonly IGrblService _grbl;
    private readonly IProgramHost _programHost;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly IDisposable _stateSubscription;
    private MachineState _latest = new();
    private bool _disposed;

    public SdCardClient(IGrblService grbl, IProgramHost programHost)
    {
        _grbl = grbl ?? throw new ArgumentNullException(nameof(grbl));
        _programHost = programHost ?? throw new ArgumentNullException(nameof(programHost));
        _stateSubscription = grbl.State.Subscribe(state => _latest = state);
    }

    /// <summary>Latest machine state (the module gates its commands on it).</summary>
    public MachineState State => _latest;

    /// <summary>Whether the transport session is open.</summary>
    public bool IsConnected => _grbl.IsConnected;

    /// <summary>True when the connected controller advertises a browsable file system.</summary>
    public bool IsSupported =>
        _grbl.IsConnected && _grbl.Capabilities.IsKnown && _grbl.Capabilities.HasFileSystem;

    /// <summary>True when a file can be written from the host (YModem enabled).</summary>
    public bool CanUpload =>
        IsSupported && _grbl.Capabilities.HasYModemUpload;

    /// <summary>True when the controller's FS-stream build has the folder commands.</summary>
    public bool CanManageFolders =>
        IsSupported && _grbl.Capabilities.Build >= SdCardProtocol.FolderCommandsBuild;

    /// <summary>File operations are only safe on an idle machine with no
    /// controller-driven job in progress.</summary>
    public bool IsMachineReady =>
        _grbl.IsConnected &&
        _latest.Status.StartsWith("Idle", StringComparison.OrdinalIgnoreCase) &&
        _latest.SdStreamFile is null;

    /// <summary>Mount information (<c>$FI</c>), or null when the controller printed
    /// nothing (e.g. no mounted drives).</summary>
    public Task<SdCardMountInfo?> ReadMountInfoAsync(CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var reply = await ExchangeAsync(SdCardProtocol.MountInfo, ct).ConfigureAwait(false);
            // $FI only exists in newer FS-stream builds; an older one answers
            // "unknown command". Treat that as "no mount info" so the listing
            // itself can still be tried instead of failing the whole refresh.
            if (reply.IsError && reply.ErrorCode == 3)
                return (SdCardMountInfo?)null;
            ThrowOnError(reply);
            foreach (var line in reply.Lines)
                if (SdCardProtocol.ParseMountInfo(line) is { } info)
                    return info;
            return (SdCardMountInfo?)null;
        }, ct);

    /// <summary>Mount the card as the root file system.</summary>
    public Task MountAsync(CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            ThrowOnError(await ExchangeAsync(SdCardProtocol.Mount, ct).ConfigureAwait(false));
            return true;
        }, ct);

    /// <summary>The controller's <c>$650</c> file-system option bits, or null when
    /// the build has no such setting.</summary>
    public Task<int?> ReadFileSystemOptionsAsync(CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var reply = await ExchangeAsync("$650", ct).ConfigureAwait(false);
            if (reply.IsError)
                return (int?)null;
            foreach (var line in reply.Lines)
            {
                var text = line.Trim();
                if (text.StartsWith("$650=", StringComparison.Ordinal) &&
                    int.TryParse(text.AsSpan(5), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var value))
                    return value;
            }
            return (int?)null;
        }, ct);

    /// <summary>Write the <c>$650</c> file-system option bits.</summary>
    public Task WriteFileSystemOptionsAsync(int value, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            ThrowOnError(await ExchangeAsync(
                "$650=" + value.ToString(System.Globalization.CultureInfo.InvariantCulture), ct).ConfigureAwait(false));
            return true;
        }, ct);

    /// <summary>
    /// List the storage. <paramref name="all"/> uses <c>$F+</c> (every file type);
    /// otherwise the firmware's CNC whitelist applies. Entries are sorted
    /// directories-first, then by name.
    /// </summary>
    public Task<IReadOnlyList<SdCardEntry>> ListAsync(bool all, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var command = all ? SdCardProtocol.ListAll : SdCardProtocol.List;
            // Quiet: a directory listing must not flood the console with one line
            // per file (it can be thousands on a big card).
            var reply = await ExchangeAsync(command, ct, quiet: true).ConfigureAwait(false);
            ThrowOnError(reply);

            var entries = new List<SdCardEntry>();
            foreach (var line in reply.Lines)
                if (SdCardProtocol.ParseEntry(line) is { } entry)
                    entries.Add(entry);

            entries.Sort(static (a, b) =>
                a.IsDirectory != b.IsDirectory
                    ? (a.IsDirectory ? -1 : 1)
                    : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return (IReadOnlyList<SdCardEntry>)entries;
        }, ct);

    /// <summary>The current working directory, or null when the build has no <c>$PWD</c>.</summary>
    public Task<string?> ReadWorkingDirectoryAsync(CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var reply = await ExchangeAsync(SdCardProtocol.WorkingDirectory, ct).ConfigureAwait(false);
            if (reply.IsError)
                return null;
            foreach (var line in reply.Lines)
                if (SdCardProtocol.ParseWorkingDirectory(line) is { } cwd)
                    return cwd;
            return null;
        }, ct);

    /// <summary>
    /// Change the current working directory. Newer builds have <c>$CWD=</c>;
    /// older ones only navigate through <c>$F=&lt;dir&gt;</c> (which needs the
    /// hierarchical-listing option).
    /// </summary>
    public Task ChangeDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var prefix = _grbl.Capabilities.Build >= SdCardProtocol.ChangeDirectoryBuild
                ? SdCardProtocol.ChangeDirectoryPrefix
                : SdCardProtocol.LegacyChangeDirectoryPrefix;
            ThrowOnError(await ExchangeAsync(prefix + path, ct).ConfigureAwait(false));
            return true;
        }, ct);

    /// <summary>
    /// Dump a file's text (<c>$F&lt;=</c>, idle/check only — text files only, which
    /// is exactly what g-code is). Progress reports the bytes received so far.
    /// </summary>
    public Task<string> ReadFileTextAsync(string path, IProgress<long>? progress = null,
        CancellationToken ct = default, long? expectedSize = null) =>
        RunAsync(() => DumpTextAsync(path, progress, ct, expectedSize), ct);

    /// <summary>Delete a file (<c>$FD=</c>).</summary>
    public Task DeleteAsync(string path, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            ThrowOnError(await ExchangeAsync(SdCardProtocol.DeletePrefix + path, ct).ConfigureAwait(false));
            return true;
        }, ct);

    /// <summary>Create a directory (<c>$FMD=</c>).</summary>
    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            ThrowOnError(await ExchangeAsync(SdCardProtocol.MakeDirectoryPrefix + path, ct).ConfigureAwait(false));
            return true;
        }, ct);

    /// <summary>Remove an empty directory (<c>$FRD=</c>).</summary>
    public Task RemoveDirectoryAsync(string path, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            ThrowOnError(await ExchangeAsync(SdCardProtocol.RemoveDirectoryPrefix + path, ct).ConfigureAwait(false));
            return true;
        }, ct);

    /// <summary>
    /// Uploads a local file to the controller's storage over YModem, into the
    /// controller's current working directory. Requires the YM capability (the
    /// firmware advertises it only when the active stream supports byte writes) and
    /// a transport with a raw byte channel; while the transfer runs the service's
    /// line reader and status poll are stopped.
    /// </summary>
    public Task UploadAsync(string localPath, string remoteName,
        IProgress<double>? progress = null, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var info = new FileInfo(localPath);
            if (!info.Exists)
                throw new FileNotFoundException("The file to upload does not exist.", localPath);
            if (!_grbl.Capabilities.HasYModemUpload)
                throw new NotSupportedException("The controller does not accept uploads (YModem disabled).");
            if (!SdCardProtocol.IsValidUploadName(remoteName))
                throw new ArgumentException(
                    "The file name cannot be written to the controller's storage.", nameof(remoteName));

            var channel = await _grbl.OpenByteChannelAsync(ct).ConfigureAwait(false)
                ?? throw new NotSupportedException("This connection cannot carry a raw byte transfer.");
            await using (channel)
            {
                await using var content = info.OpenRead();
                await YModemSender.UploadAsync(channel, remoteName, content, info.Length, progress, ct)
                    .ConfigureAwait(false);
            }
            return true;
        }, ct);

    /// <summary>
    /// Dump a file and hand it to the host's Open gate ("download to run"). The
    /// shell parses/validates it and loads it into the Program tab; the operator
    /// starts the run, so the sender keeps owning the cycle.
    /// </summary>
    public Task<bool> LoadToRunAsync(string path, string displayName,
        IProgress<long>? progress = null, CancellationToken ct = default, long? expectedSize = null) =>
        RunAsync(async () =>
        {
            var text = await DumpTextAsync(path, progress, ct, expectedSize).ConfigureAwait(false);
            return await _programHost.LoadTextAsync(text, displayName, ct).ConfigureAwait(false);
        }, ct);

    /// <summary>The dump exchange itself; the caller already owns the operation gate.</summary>
    private async Task<string> DumpTextAsync(string path, IProgress<long>? progress, CancellationToken ct,
        long? expectedSize = null)
    {
        // Quiet: a dumped program is tens of thousands of lines.
        // The dump is unframed: a file containing a line that looks like a reply
        // ("ok", "error:...") must not end the exchange early. The terminal line is
        // only accepted once the accumulated content accounts for the listed size
        // (LF files match exactly; CRLF files differ by one byte per line).
        long received = 0;
        var linesSeen = 0;
        var isLast = (Func<string, bool>)(line =>
        {
            if (SdCardProtocol.IsTerminal(line))
            {
                if (expectedSize is null || received + linesSeen >= expectedSize.Value)
                    return true;
                // A content line that merely looks like a reply still counts.
            }
            received += line.Length + 1;
            linesSeen++;
            return false;
        });
        var reply = await ExchangeAsync(SdCardProtocol.DumpPrefix + path, ct, quiet: true, isLast)
            .ConfigureAwait(false);
        ThrowOnError(reply);

        // The firmware terminates every line with an EOL and appends one at EOF,
        // so a file ending with a newline arrives as a final empty line. Drop
        // exactly that one: a genuine trailing blank line (two newlines) keeps
        // its own empty line, and a file without a final newline has none.
        var count = reply.Lines.Count;
        if (count > 0 && reply.Lines[count - 1].Length == 0)
            count--;

        var text = new StringBuilder();
        long bytes = 0, reported = 0;
        for (var i = 0; i < count; i++)
        {
            var line = reply.Lines[i];
            text.Append(line).Append('\n');
            bytes += line.Length + 1;
            if (progress is not null && bytes - reported >= ProgressChunkBytes)
            {
                reported = bytes;
                progress.Report(bytes);
            }
        }
        progress?.Report(bytes);
        return text.ToString();
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_grbl.IsConnected)
            throw new InvalidOperationException("Not connected.");
        if (!_operationGate.Wait(0))
            throw new SdCardBusyException();
        try
        {
            if (!IsMachineReady)
                throw new SdCardBusyException();
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private Task<GrblExchangeResult> ExchangeAsync(string command, CancellationToken ct, bool quiet = false) =>
        _grbl.ExchangeAsync(command, SdCardProtocol.IsTerminal, CommandTimeout, ct, quiet);

    private Task<GrblExchangeResult> ExchangeAsync(string command, CancellationToken ct, bool quiet,
        Func<string, bool> isLast) =>
        _grbl.ExchangeAsync(command, isLast, CommandTimeout, ct, quiet);

    private static void ThrowOnError(GrblExchangeResult reply)
    {
        if (reply.IsError)
            throw new SdCardCommandException(reply.ErrorCode, reply.Terminal);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stateSubscription.Dispose();
        _operationGate.Dispose();
    }
}
