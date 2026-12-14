/*
 * SdCardClientTests.cs - the controller-storage client against a scripted service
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

using CNC.Core.Abstractions;
using SenderNG.Modules.SdCard.Core;

namespace SenderNG.Modules.SdCard.Tests;

public class SdCardClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CaptureProgress<T> : IProgress<T>
    {
        public T? Last { get; private set; }
        public void Report(T value) => Last = value;
    }

    private static (FakeGrblService Grbl, FakeProgramHost Host, SdCardClient Client) Make()
    {
        var grbl = new FakeGrblService();
        var host = new FakeProgramHost();
        return (grbl, host, new SdCardClient(grbl, host));
    }

    [Fact]
    public async Task Remove_directory_sends_the_rmdir_command()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$FRD=/old"
            ? new GrblExchangeResult([], "ok")
            : null;

        await client.RemoveDirectoryAsync("/old", Ct);

        Assert.Contains("$FRD=/old", grbl.Sent);
    }

    [Fact]
    public async Task Create_directory_sends_the_mkdir_command()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$FMD=/jobs"
            ? new GrblExchangeResult([], "ok")
            : null;

        await client.CreateDirectoryAsync("/jobs", Ct);

        Assert.Contains("$FMD=/jobs", grbl.Sent);
    }

    [Fact]
    public async Task List_parses_entries_and_sorts_directories_first()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$F"
            ? new GrblExchangeResult(
                ["[FILE:/zeta.nc|SIZE:5]", "[FILE:/sub|SIZE:-1]", "[FILE:/alpha.nc|SIZE:10]"], "ok")
            : null;

        var entries = await client.ListAsync(all: false, Ct);

        Assert.Equal(3, entries.Count);
        Assert.True(entries[0].IsDirectory);
        Assert.Equal("alpha.nc", entries[1].Name);
        Assert.Equal("zeta.nc", entries[2].Name);
    }

    [Fact]
    public async Task List_uses_the_all_command_when_asked()
    {
        var (grbl, _, client) = Make();

        await client.ListAsync(all: true, Ct);

        Assert.Contains("$F+", grbl.Sent);
    }

    [Fact]
    public async Task A_controller_error_surfaces_its_code()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = _ => new GrblExchangeResult([], "error:65");

        var ex = await Assert.ThrowsAsync<SdCardCommandException>(() => client.ListAsync(false, Ct));

        Assert.Equal(65, ex.ErrorCode);
    }

    [Fact]
    public async Task Operations_require_an_idle_controller()
    {
        var (grbl, _, client) = Make();
        grbl.PushState(state => state.Status = "Run");

        await Assert.ThrowsAsync<SdCardBusyException>(() => client.ListAsync(false, Ct));
        Assert.DoesNotContain(grbl.Sent, command => command.StartsWith("$F", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_controller_driven_job_counts_as_busy_even_in_idle()
    {
        var (grbl, _, client) = Make();
        grbl.PushState(state => state.SdStreamFile = "job.nc");

        await Assert.ThrowsAsync<SdCardBusyException>(() => client.ReadMountInfoAsync(Ct));
    }

    [Fact]
    public async Task Dump_joins_the_lines_and_reports_bytes()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$F<=/job.nc"
            ? new GrblExchangeResult(["G21 G90", "G0 X10", "M2"], "ok")
            : null;
        var progress = new CaptureProgress<long>();

        var text = await client.ReadFileTextAsync("/job.nc", progress, Ct);

        Assert.Equal("G21 G90\nG0 X10\nM2\n", text);
        Assert.True(progress.Last > 0);
    }

    [Fact]
    public async Task Dump_drops_the_final_empty_line_the_firmware_adds_at_eof()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$F<=/job.nc"
            ? new GrblExchangeResult(["G0 X1", "M2", ""], "ok")
            : null;

        var text = await client.ReadFileTextAsync("/job.nc", ct: Ct);

        Assert.Equal("G0 X1\nM2\n", text);
    }

    [Fact]
    public async Task Dump_does_not_stop_at_a_line_that_looks_like_a_reply()
    {
        // The $F<= stream is unframed: a file line "ok" must not end the exchange.
        // With the listed size known, only the real terminal is accepted.
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$F<=/job.nc"
            ? new GrblExchangeResult(["G0 X1", "ok", "M2", "ok"], "ok")
            : null;

        var text = await client.ReadFileTextAsync("/job.nc", null, Ct, expectedSize: 12);

        Assert.Equal("G0 X1\nok\nM2\n", text);
    }

    [Fact]
    public async Task Listings_and_dumps_are_quiet_exchanges()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command switch
        {
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]"], "ok"),
            "$F<=/job.nc" => new GrblExchangeResult(["G0 X1"], "ok"),
            _ => null,
        };

        await client.ListAsync(all: false, Ct);
        await client.ReadFileTextAsync("/job.nc", null, Ct);

        Assert.True(grbl.Exchanges.Single(e => e.Command == "$F").Quiet);
        Assert.True(grbl.Exchanges.Single(e => e.Command == "$F<=/job.nc").Quiet);
    }

    [Fact]
    public async Task Delete_sends_the_unlink_command_with_the_path()
    {
        var (grbl, _, client) = Make();

        await client.DeleteAsync("/sub/job.nc", Ct);

        Assert.Contains("$FD=/sub/job.nc", grbl.Sent);
    }

    [Fact]
    public async Task Mount_sends_the_mount_command()
    {
        var (grbl, _, client) = Make();

        await client.MountAsync(Ct);

        Assert.Contains("$FM", grbl.Sent);
    }

    [Fact]
    public async Task Mount_info_returns_null_when_no_drive_was_reported()
    {
        var (_, _, client) = Make();

        Assert.Null(await client.ReadMountInfoAsync(Ct));
    }

    [Fact]
    public async Task Mount_info_parses_the_drive_line()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$FI"
            ? new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok")
            : null;

        var info = await client.ReadMountInfoAsync(Ct);

        Assert.NotNull(info);
        Assert.Equal("2.10 GB free", info.FreeSpaceDisplay);
    }

    [Fact]
    public async Task Change_directory_prefers_CWD_on_new_builds()
    {
        var (grbl, _, client) = Make();

        await client.ChangeDirectoryAsync("/sub", Ct);

        Assert.Contains("$CWD=/sub", grbl.Sent);
    }

    [Fact]
    public async Task Change_directory_falls_back_to_the_run_argument_on_old_builds()
    {
        var (grbl, _, client) = Make();
        grbl.Capabilities = grbl.Capabilities with { Build = 20210101 };

        await client.ChangeDirectoryAsync("/sub", Ct);

        Assert.Contains("$F=/sub", grbl.Sent);
    }

    [Fact]
    public async Task Load_to_run_dumps_the_file_and_hands_the_text_to_the_host()
    {
        var (grbl, host, client) = Make();
        grbl.Responder = command => command == "$F<=/job.nc"
            ? new GrblExchangeResult(["G0 X1", "M2"], "ok")
            : null;

        var loaded = await client.LoadToRunAsync("/job.nc", "job.nc", ct: Ct);

        Assert.True(loaded);
        Assert.Equal("G0 X1\nM2\n", host.LoadedText);
        Assert.Equal("job.nc", host.LoadedName);
    }

    [Fact]
    public async Task Load_to_run_reports_a_refused_load()
    {
        var (grbl, host, client) = Make();
        host.Result = false;
        grbl.Responder = _ => new GrblExchangeResult(["G1 X5 X6"], "ok");

        Assert.False(await client.LoadToRunAsync("/bad.nc", "bad.nc", ct: Ct));
    }

    [Fact]
    public async Task A_disconnected_service_refuses_operations()
    {
        var (grbl, _, client) = Make();
        grbl.IsConnected = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReadMountInfoAsync(Ct));
    }

    [Fact]
    public async Task The_working_directory_is_null_when_the_build_has_no_PWD()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$PWD"
            ? new GrblExchangeResult([], "error:2")
            : null;

        Assert.Null(await client.ReadWorkingDirectoryAsync(Ct));
    }

    [Fact]
    public async Task The_working_directory_is_parsed_from_the_CWD_line()
    {
        var (grbl, _, client) = Make();
        grbl.Responder = command => command == "$PWD"
            ? new GrblExchangeResult(["[CWD:/sub]"], "ok")
            : null;

        Assert.Equal("/sub", await client.ReadWorkingDirectoryAsync(Ct));
    }

    [Fact]
    public async Task Upload_streams_the_file_over_the_byte_channel()
    {
        var (grbl, _, client) = Make();
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(0x06, 0x43, 0x06, 0x06, 0x43); // ACK C, ACK, ACK C
        grbl.ByteChannel = channel;

        var path = Path.Combine(Path.GetTempPath(), "sdcard-upload-" + Guid.NewGuid().ToString("N") + ".nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", Ct);
        try
        {
            await client.UploadAsync(path, "job.nc", null, Ct);
        }
        finally
        {
            File.Delete(path);
        }

        Assert.Equal(1, grbl.ByteChannelsOpened);
        Assert.Equal(0x04, channel.Written[^1]); // EOT
        Assert.Contains((byte)'j', channel.Written);
    }

    [Fact]
    public async Task Upload_is_refused_when_ymodem_is_not_advertised()
    {
        var (grbl, _, client) = Make();
        grbl.Capabilities = grbl.Capabilities with { HasYModemUpload = false };

        var path = Path.Combine(Path.GetTempPath(), $"sdcard-{Guid.NewGuid():N}.nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", Ct);
        try
        {
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                client.UploadAsync(path, "job.nc", null, Ct));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Upload_refuses_a_name_the_controller_cannot_store()
    {
        var (_, _, client) = Make();

        var path = Path.Combine(Path.GetTempPath(), $"sdcard-{Guid.NewGuid():N}.nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", Ct);
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                client.UploadAsync(path, "bad:name.nc", null, Ct));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Upload_reports_a_missing_local_file()
    {
        var (_, _, client) = Make();

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            client.UploadAsync(Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid().ToString("N")),
                "job.nc", null, Ct));
    }

    [Fact]
    public async Task Upload_reports_a_transport_without_byte_mode()
    {
        var (grbl, _, client) = Make();
        var path = Path.GetTempFileName();
        try
        {
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                client.UploadAsync(path, "job.nc", null, Ct));
            Assert.Equal(1, grbl.ByteChannelsOpened);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
