/*
 * SdCardHardwareTests.cs - env-gated bench tests against a real grblHAL controller with an SD card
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

using System.Reactive.Linq;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Modules.SdCard.Core;

namespace SenderNG.Modules.SdCard.Tests;

/// <summary>
/// Bench tests for the SD module against a real board on the network: the card
/// must be inserted (mount on demand), and the controller must be idle.
/// <para>
/// The board may boot into a critical alarm from floating inputs (e.g. an
/// E-stop input on a bare board); these tests unlock it with <c>$X</c> and fail
/// with the controller's own message when that is refused, rather than hanging.
/// </para>
/// </summary>
[Trait("Category", "Hardware")]
public class SdCardHardwareTests(ITestOutputHelper output) : IDisposable
{
    private const string EndpointVariable = "SENDERNG_HW_TCP";

    private RealGrblService? _service;
    private SdCardClient? _client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The network endpoint to test, or a skip when the variable is unset. The
    /// gate is runtime rather than discovery-time so the test never reports
    /// Passed without verifying anything (same contract as the serial
    /// <c>[HardwareFact]</c>).
    /// </summary>
    private static string RequireEndpoint()
    {
        var endpoint = Environment.GetEnvironmentVariable(EndpointVariable)?.Trim();
        if (string.IsNullOrWhiteSpace(endpoint))
            Assert.Skip($"{EndpointVariable} not set - network hardware test not requested");
        return endpoint!;
    }

    /// <summary>Connects, unlocks a boot alarm if present and returns the ready client.</summary>
    private async Task<SdCardClient> ConnectAsync()
    {
        var endpoint = RequireEndpoint();
        // ws://host[:port] exercises the same suite over the WebSocket transport.
        IGrblTransport transport = endpoint.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                                   endpoint.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)
            ? new WebSocketGrblTransport()
            : new TcpGrblTransport();
        _service = new RealGrblService(transport);
        await _service.ConnectAsync(endpoint);
        output.WriteLine($"connected to {endpoint}: {_service.ConnectionId}");

        await UnlockAsync(_service);
        await StopLeftoverJobAsync(_service);
        output.WriteLine($"state: {_service.State.FirstAsync().Wait().Status}");

        _client = new SdCardClient(_service, new FakeProgramHost());
        return _client;
    }

    private static async Task UnlockAsync(RealGrblService service)
    {
        var state = service.State.FirstAsync().Wait();
        if (!state.Status.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            await service.SendAsync("$X");
        }
        catch (Exception ex)
        {
            Assert.Fail($"the controller would not unlock ({ex.Message}) - a critical alarm " +
                        "(E-stop / hard limit) is latched; clear the input and retry");
        }
        await WaitUntilAsync(() =>
            !service.State.FirstAsync().Wait().Status.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A failed run can leave a file job streaming; end it before the next test.</summary>
    private static async Task StopLeftoverJobAsync(RealGrblService service)
    {
        if (string.IsNullOrEmpty(service.State.FirstAsync().Wait().SdStreamFile))
            return;
        service.SendRealtime(0x19);
        await WaitUntilAsync(() =>
            string.IsNullOrEmpty(service.State.FirstAsync().Wait().SdStreamFile), 8000);
    }

    [Fact]
    public async Task Mount_info_and_listing_answer_on_hardware()
    {
        var client = await ConnectAsync();

        var info = await client.ReadMountInfoAsync(Ct);
        if (info is null)
        {
            output.WriteLine("$FI reported no mounted drive - mounting with $FM");
            await client.MountAsync(Ct);
            info = await client.ReadMountInfoAsync(Ct);
        }

        Assert.NotNull(info);
        output.WriteLine($"{info!.Drive} @ {info.Path}: size {info.SizeText}, free {info.FreeText}");

        var filtered = await client.ListAsync(all: false, Ct);
        var everything = await client.ListAsync(all: true, Ct);
        output.WriteLine($"{filtered.Count} CNC file(s), {everything.Count} entr(y/ies) total");

        Assert.True(filtered.Count <= everything.Count);
        Assert.All(filtered, entry => Assert.False(entry.IsUnusable,
            $"the firmware reported an unusable name: {entry.Path}"));
    }

    [Fact]
    public async Task Upload_dump_delete_round_trip_on_hardware()
    {
        var client = await ConnectAsync();
        var name = $"bench-{Guid.NewGuid():N}"[..24] + ".nc";
        var remotePath = "/" + name;

        // Long enough to cross the 128-byte YModem boundary into the 1024-byte
        // framing (a single-packet upload is covered by the unit tests).
        var longText = string.Concat(Enumerable.Repeat("G1 X10 Y5 F100\n", 20));
        var directory = Path.Combine(Path.GetTempPath(), "sdcard-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var longFile = Path.Combine(directory, name);
        await File.WriteAllTextAsync(longFile, longText, Ct);

        try
        {
            await EnsureMountedAsync(client);

            await client.UploadAsync(longFile, name, null, Ct);
            output.WriteLine($"uploaded {name} ({longText.Length} bytes)");

            var files = await client.ListAsync(all: true, Ct);
            Assert.Contains(files, entry => !entry.IsDirectory && entry.Path.EndsWith(name, StringComparison.Ordinal));
            var entry = files.First(e => e.Path.EndsWith(name, StringComparison.Ordinal));
            Assert.Equal(longText.Length, entry.Size);

            var dumped = await client.ReadFileTextAsync(entry.Path, null, Ct);
            Assert.Equal(longText.ReplaceLineEndings("\n"), dumped);
            output.WriteLine("dump matched the uploaded content");

            await client.DeleteAsync(entry.Path, Ct);
            var after = await client.ListAsync(all: true, Ct);
            Assert.DoesNotContain(after, e => e.Path.EndsWith(name, StringComparison.Ordinal));
            output.WriteLine("delete removed the file");
        }
        finally
        {
            try
            {
                await client.DeleteAsync(remotePath, Ct);
            }
            catch
            {
                // Best effort: the file may never have been created.
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task EnsureMountedAsync(SdCardClient client)
    {
        if (await client.ReadMountInfoAsync(Ct) is null)
            await client.MountAsync(Ct);
    }

    private static bool IsStatus(RealGrblService service, string status) =>
        service.State.FirstAsync().Wait().Status.StartsWith(status, StringComparison.OrdinalIgnoreCase);

    /// <summary>~3 MB of plain g-code lines (ASCII, LF endings).</summary>
    private static async Task WriteLargeProgramAsync(string path)
    {
        const string line = "G1 X10 Y10 F200\n";
        var text = string.Concat(Enumerable.Repeat(line, 3_000_000 / line.Length));
        await File.WriteAllTextAsync(path, text);
    }

    /// <summary>
    /// Waits until the controller answers commands again. A cancelled dump keeps
    /// the firmware busy until it has pushed the rest of the file out.
    /// </summary>
    private static async Task WaitForCommandRecoveryAsync(SdCardClient client, int timeoutMs = 60000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            try
            {
                await client.ReadMountInfoAsync(Ct);
                return;
            }
            catch when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, Ct);
            }
        }
    }

    private static async Task TryDeleteAsync(SdCardClient client, string path)
    {
        try
        {
            await client.DeleteAsync(path, Ct);
        }
        catch
        {
            // Best effort: the file may not exist or the card may be unmounted.
        }
    }

    [Fact]
    public async Task Multi_megabyte_download_reports_progress_and_a_cancel_recovers()
    {
        var client = await ConnectAsync();
        await EnsureMountedAsync(client);
        var name = $"big-{Guid.NewGuid():N}"[..24] + ".nc";
        var local = Path.Combine(Path.GetTempPath(), name);
        await WriteLargeProgramAsync(local);
        var bytes = new FileInfo(local).Length;

        try
        {
            var upload = System.Diagnostics.Stopwatch.StartNew();
            await client.UploadAsync(local, name, null, Ct);
            output.WriteLine($"uploaded {bytes:N0} bytes in {upload.Elapsed.TotalSeconds:0.0}s");

            var dump = System.Diagnostics.Stopwatch.StartNew();
            var text = await client.ReadFileTextAsync("/" + name, null, Ct);
            output.WriteLine($"dumped {text.Length:N0} chars in {dump.Elapsed.TotalSeconds:0.0}s");
            Assert.Equal(bytes, text.Length);

            // Cancel halfway: the firmware keeps streaming the remainder, so the
            // console must stay quiet and the service must recover afterwards.
            var leaked = 0;
            using var subscription = _service!.ReceivedLines.Subscribe(line =>
            {
                // Only the dump content must stay out of the console; the recovery
                // command's own reply is expected to be echoed.
                if (line.StartsWith("G1 X10", StringComparison.Ordinal))
                    Interlocked.Increment(ref leaked);
            });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var cancelled = System.Diagnostics.Stopwatch.StartNew();
            // Cancel at half the full dump's measured duration: the same card and link
            // serve the second dump, so this is mid-transfer rather than racing a
            // fixed timer against a link that may be faster than 3 MB/2 s.
            var cancelDelay = TimeSpan.FromMilliseconds(
                Math.Clamp(dump.Elapsed.TotalMilliseconds / 2, 20, 3000));
            _ = Task.Run(async () =>
            {
                await Task.Delay(cancelDelay, Ct);
                try { await cts.CancelAsync(); } catch { }
            }, Ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.ReadFileTextAsync("/" + name, null, cts.Token));
            output.WriteLine($"cancel returned after {cancelled.Elapsed.TotalSeconds:0.0}s");
            Assert.True(cancelled.Elapsed < TimeSpan.FromSeconds(6),
                "the cancel did not return promptly; the dump kept the caller waiting");

            var drain = System.Diagnostics.Stopwatch.StartNew();
            await WaitForCommandRecoveryAsync(client);
            output.WriteLine($"commands usable again after {drain.Elapsed.TotalSeconds:0.0}s; " +
                             $"{Volatile.Read(ref leaked)} dump line(s) reached the console during the drain");
            Assert.Equal(0, Volatile.Read(ref leaked));

            // And a fresh exchange still works (a stale 'ok' must not be misread).
            Assert.NotNull(await client.ReadMountInfoAsync(Ct));
        }
        finally
        {
            File.Delete(local);
            await TryDeleteAsync(client, "/" + name);
        }
    }

    [Fact]
    public async Task Upload_abort_leaves_the_card_consistent_and_the_next_upload_works()
    {
        var client = await ConnectAsync();
        await EnsureMountedAsync(client);
        var name = $"abort-{Guid.NewGuid():N}"[..24] + ".nc";
        var small = $"ok-{Guid.NewGuid():N}"[..24] + ".nc";
        var local = Path.Combine(Path.GetTempPath(), name);
        var localSmall = Path.Combine(Path.GetTempPath(), small);
        await WriteLargeProgramAsync(local);
        await File.WriteAllTextAsync(localSmall, "G0 X1\nG0 X2\n", Ct);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.UploadAsync(local, name, null, cts.Token));
            output.WriteLine("upload aborted mid-transfer");

            await WaitForCommandRecoveryAsync(client);
            var entries = await client.ListAsync(all: true, Ct);
            var partial = entries.FirstOrDefault(e =>
                e.Path.EndsWith(name, StringComparison.Ordinal));
            output.WriteLine(partial is null
                ? "the aborted file was not created at all"
                : $"partial file left behind: {partial.Size} byte(s) — the module's delete covers it");
            if (partial is not null)
                await client.DeleteAsync(partial.Path, Ct);

            // The YModem state must be clean for the next transfer.
            await client.UploadAsync(localSmall, small, null, Ct);
            var after = await client.ListAsync(all: true, Ct);
            Assert.Contains(after, e => e.Path.EndsWith(small, StringComparison.Ordinal));
            output.WriteLine("a follow-up upload succeeded after the abort");
        }
        finally
        {
            File.Delete(local);
            File.Delete(localSmall);
            await TryDeleteAsync(client, "/" + name);
            await TryDeleteAsync(client, "/" + small);
        }
    }

    [Fact]
    public async Task Folder_rows_and_parent_navigation_work_on_hardware()
    {
        var client = await ConnectAsync();
        await EnsureMountedAsync(client);
        var dir = "d" + Guid.NewGuid().ToString("N")[..8];
        var inner = $"in-{Guid.NewGuid():N}"[..20] + ".nc";
        var local = Path.Combine(Path.GetTempPath(), inner);
        await File.WriteAllTextAsync(local, "G0 X1\n", Ct);
        // $650 is a persistent controller setting: read it first and put the exact
        // value back (never assume the reset value is 0).
        var originalOptions = await client.ReadFileSystemOptionsAsync(Ct);

        try
        {
            await client.CreateDirectoryAsync("/" + dir, Ct);
            await client.ChangeDirectoryAsync("/" + dir, Ct);
            await client.UploadAsync(local, inner, null, Ct);
            await client.ChangeDirectoryAsync("/" + dir, Ct);

            // Hierarchical listing (the $650 bit 2 shape the module navigates).
            if (originalOptions is not null)
                await client.WriteFileSystemOptionsAsync(originalOptions.Value | 4, Ct);
            var inside = await client.ListAsync(all: true, Ct);
            output.WriteLine("inside: " + string.Join(", ",
                inside.Select(e => $"{e.Name}({(e.IsDirectory ? "dir" : e.Size + "B")})")));
            Assert.Contains(inside, e => e.IsDirectory && e.Name == "..");
            Assert.Contains(inside, e => !e.IsDirectory && e.Name == inner);

            await client.ChangeDirectoryAsync("/", Ct);
            var root = await client.ListAsync(all: true, Ct);
            var folder = root.FirstOrDefault(e => e.IsDirectory && e.Name == dir);
            Assert.NotNull(folder);
            output.WriteLine($"root lists the folder as '{folder!.Path}' (size {folder.Size})");

            // Back down and clean up.
            await client.ChangeDirectoryAsync("/" + dir, Ct);
            await client.DeleteAsync("/" + dir + "/" + inner, Ct);
            await client.ChangeDirectoryAsync("/", Ct);
            await client.RemoveDirectoryAsync("/" + dir, Ct);
            output.WriteLine("folder navigated from both sides and removed");
        }
        finally
        {
            File.Delete(local);
            try
            {
                await client.ChangeDirectoryAsync("/", Ct);
                await TryDeleteAsync(client, "/" + dir + "/" + inner);
                try { await client.RemoveDirectoryAsync("/" + dir, Ct); } catch { }
                if (originalOptions is not null)
                    await client.WriteFileSystemOptionsAsync(originalOptions.Value, Ct);
            }
            catch
            {
                // restore is best effort
            }
        }
    }

    [Fact]
    public async Task Upload_of_a_binary_payload_with_0xFF_survives_the_transport_crc()
    {
        var client = await ConnectAsync();
        var name = $"bin-{Guid.NewGuid():N}"[..24] + ".bin";
        var local = Path.Combine(Path.GetTempPath(), name);
        string? remote = null;

        // Plenty of 0xFF (IAC) and 0x00 bytes: a transport that eats either would
        // fail the firmware's block CRC and the upload would give up after retries.
        var payload = new byte[4096];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 7 == 0 ? 0xFF : i % 11 == 0 ? 0x00 : i);
        await File.WriteAllBytesAsync(local, payload, Ct);

        try
        {
            await EnsureMountedAsync(client);
            await client.UploadAsync(local, name, null, Ct);
            remote = "/" + name;
            output.WriteLine($"uploaded {name} ({payload.Length} bytes with 0xFF/0x00)");

            var files = await client.ListAsync(all: true, Ct);
            var entry = files.Single(e => e.Path.EndsWith(name, StringComparison.Ordinal));
            Assert.Equal(payload.Length, entry.Size);

            await client.DeleteAsync(entry.Path, Ct);
            remote = null;
            output.WriteLine("binary payload arrived intact (CRC passed) and was deleted");
        }
        finally
        {
            File.Delete(local);
            if (remote is not null)
                await TryDeleteAsync(client, remote);
        }
    }

    [Fact]
    public async Task Controller_job_holds_resumes_and_a_controlled_stop_ends_it()
    {
        var client = await ConnectAsync();
        var service = _service!;
        var name = $"run-{Guid.NewGuid():N}"[..24] + ".nc";
        var local = Path.Combine(Path.GetTempPath(), name);
        await File.WriteAllTextAsync(local, string.Concat(Enumerable.Repeat("G4 P2\n", 30)), Ct);
        string? remote = null;

        try
        {
            await EnsureMountedAsync(client);
            await client.UploadAsync(local, name, null, Ct);
            remote = "/" + name;

            // Same command the MDI escape hatch sends (and what the machine's
            // screen does internally): the controller takes over the cycle.
            await service.SendAsync("$F=" + name);
            await WaitUntilAsync(() =>
                service.State.FirstAsync().Wait().SdStreamFile is not null, 6000);
            var running = service.State.FirstAsync().Wait();
            output.WriteLine($"job running: {running.SdStreamFile} at {running.SdStreamProgress}%");

            await Task.Delay(1500, Ct);
            service.SendRealtime(0x21); // feed hold
            await WaitUntilAsync(() => IsStatus(service, "Hold"), 4000);
            var held = service.State.FirstAsync().Wait();
            output.WriteLine($"hold: state={held.Status} file={held.SdStreamFile} at {held.SdStreamProgress}%");
            Assert.False(string.IsNullOrEmpty(held.SdStreamFile),
                "the file job must stay visible while it is held");

            // Cycle start resumes the stream. The controller reports Idle between
            // blocks, so progress moving is the proof — not a "Run" status word.
            var heldProgress = service.State.FirstAsync().Wait().SdStreamProgress;
            service.SendRealtime(0x7E);
            await WaitUntilAsync(() =>
                service.State.FirstAsync().Wait().SdStreamProgress != heldProgress, 8000);
            output.WriteLine($"resumed: progress {heldProgress}% -> " +
                             $"{service.State.FirstAsync().Wait().SdStreamProgress}%");

            await Task.Delay(1000, Ct);
            var beforeStop = service.State.FirstAsync().Wait();
            service.SendRealtime(0x19); // controlled stop — what the app's Stop sends
            output.WriteLine($"sent 0x19 (controlled stop) at {beforeStop.SdStreamProgress}%");
            await WaitUntilAsync(() =>
                string.IsNullOrEmpty(service.State.FirstAsync().Wait().SdStreamFile), 8000);

            // It must not restart on its own: the plugin closes the file on abort.
            await Task.Delay(3000, Ct);
            var stopped = service.State.FirstAsync().Wait();
            output.WriteLine($"after 0x19: state={stopped.Status} file='{stopped.SdStreamFile}'");
            Assert.True(string.IsNullOrEmpty(stopped.SdStreamFile),
                $"the file job restarted after a controlled stop (state {stopped.Status})");

            // And a late cycle start must not resurrect it.
            service.SendRealtime(0x7E);
            await Task.Delay(1500, Ct);
            var afterStart = service.State.FirstAsync().Wait();
            output.WriteLine($"after a late 0x7E: state={afterStart.Status} file='{afterStart.SdStreamFile}'");
            Assert.False(IsStatus(service, "Run"));

        }
        finally
        {
            File.Delete(local);
            if (remote is not null)
            {
                try
                {
                    // Stop a leftover dwell job before touching the card: a running
                    // stream ignores $FD= and would be left behind by a failed test.
                    if (!string.IsNullOrEmpty(service.State.FirstAsync().Wait().SdStreamFile))
                    {
                        service.SendRealtime(0x19);
                        await Task.Delay(1500, Ct);
                    }
                    await client.DeleteAsync(remote, Ct);
                }
                catch
                {
                    // A reset can leave the card unmounted; the next probe remounts.
                }
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met within the bench window");
            await Task.Delay(50, Ct);
        }
    }

    public void Dispose()
    {
        _client?.Dispose();
        _service?.Dispose();
    }
}
