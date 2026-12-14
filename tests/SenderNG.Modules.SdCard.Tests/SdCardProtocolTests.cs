/*
 * SdCardProtocolTests.cs - reply-line parsing and upload-name rules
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

using SenderNG.Modules.SdCard.Core;

namespace SenderNG.Modules.SdCard.Tests;

public class SdCardProtocolTests
{
    [Fact]
    public void Parses_a_file_row()
    {
        var entry = SdCardProtocol.ParseEntry("[FILE:/job.nc|SIZE:1234]");

        Assert.NotNull(entry);
        Assert.Equal("/job.nc", entry.Path);
        Assert.Equal("job.nc", entry.Name);
        Assert.Equal(1234, entry.Size);
        Assert.False(entry.IsDirectory);
        Assert.False(entry.IsUnusable);
        Assert.Equal(1234, entry.Size);
        Assert.True(entry.IsRunnable);
    }

    [Fact]
    public void Parses_a_directory_row_as_size_minus_one()
    {
        var entry = SdCardProtocol.ParseEntry("[FILE:/sub|SIZE:-1]");

        Assert.NotNull(entry);
        Assert.True(entry.IsDirectory);
        Assert.Equal("sub/", entry.DisplayName);
        Assert.Equal(string.Empty, entry.DisplaySize);
        Assert.False(entry.IsRunnable);
    }

    [Fact]
    public void Parses_the_parent_row_verbatim()
    {
        var entry = SdCardProtocol.ParseEntry("[FILE:..|SIZE:-1]");

        Assert.NotNull(entry);
        Assert.Equal("..", entry.Name);
        Assert.Equal("..", entry.DisplayName);
    }

    [Fact]
    public void Parses_the_unusable_marker_and_refuses_to_run_it()
    {
        // Current firmware spells the marker UNUSABLE (ioSender still looks for
        // INVALID, and a name containing ? ~ ! or over 40 chars gets it).
        var entry = SdCardProtocol.ParseEntry("[FILE:/bad?name.nc|SIZE:10|UNUSABLE]");

        Assert.NotNull(entry);
        Assert.True(entry.IsUnusable);
        Assert.False(entry.IsRunnable);
        Assert.Equal("/bad?name.nc", entry.Path);
    }

    [Fact]
    public void A_pipe_or_colon_in_a_name_cannot_shift_the_fields()
    {
        // The firmware only rejects ? ~ !, so a name may contain | and :. Splitting
        // on the LAST |SIZE: keeps the path intact.
        var entry = SdCardProtocol.ParseEntry("[FILE:/a|b:c.nc|SIZE:42]");

        Assert.NotNull(entry);
        Assert.Equal("/a|b:c.nc", entry.Path);
        Assert.Equal(42, entry.Size);
    }

    [Fact]
    public void Non_listing_lines_are_ignored()
    {
        Assert.Null(SdCardProtocol.ParseEntry("ok"));
        Assert.Null(SdCardProtocol.ParseEntry("[FILE:/x.nc]"));
        Assert.Null(SdCardProtocol.ParseEntry("[FILE:/x.nc|SIZE:abc]"));
        Assert.Null(SdCardProtocol.ParseEntry("[FS:FatFs@/ size 1 GB]"));
    }

    [Fact]
    public void Parses_mount_info()
    {
        var info = SdCardProtocol.ParseMountInfo("[FS:FatFs@/ size 3.72 GB, free 2.10 GB]");

        Assert.NotNull(info);
        Assert.Equal("FatFs", info.Drive);
        Assert.Equal("/", info.Path);
        Assert.Equal("3.72 GB", info.SizeText);
        Assert.Equal("2.10 GB", info.FreeText);
        Assert.Equal("2.10 GB free", info.FreeSpaceDisplay);
    }

    [Fact]
    public void Mount_info_without_free_space_still_parses()
    {
        var info = SdCardProtocol.ParseMountInfo("[FS:FatFs@/ size 3.72 GB]");

        Assert.NotNull(info);
        Assert.Equal("3.72 GB", info.SizeText);
        Assert.Equal(string.Empty, info.FreeText);
        Assert.Null(info.FreeSpaceDisplay);
    }

    [Fact]
    public void Parses_the_working_directory_line()
    {
        Assert.Equal("/sub", SdCardProtocol.ParseWorkingDirectory("[CWD:/sub]"));
        Assert.Null(SdCardProtocol.ParseWorkingDirectory("[CWD]"));
        Assert.Null(SdCardProtocol.ParseWorkingDirectory("ok"));
    }

    [Theory]
    [InlineData("/job.nc", "job.nc")]
    [InlineData("sub/job.nc", "job.nc")]
    [InlineData("sub/", "sub")]
    [InlineData("..", "..")]
    [InlineData("/", "")]
    public void Leaf_name_handles_paths_and_parent(string path, string expected) =>
        Assert.Equal(expected, SdCardProtocol.LeafName(path));

    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(3 * 1024 * 1024, "3 MB")]
    [InlineData(-1, "")]
    public void Formats_sizes(long bytes, string expected) =>
        Assert.Equal(expected, SdCardProtocol.FormatSize(bytes));

    [Theory]
    [InlineData("job.nc", true)]
    [InlineData("job", true)]
    [InlineData("my file.nc", true)]
    [InlineData("Ünïcode.nc", false)]
    [InlineData("a|b.nc", false)]
    [InlineData("a:b.nc", false)]
    [InlineData("dir/job.nc", false)]
    [InlineData("dir\\job.nc", false)]
    [InlineData("bad?name.nc", false)]
    [InlineData("bad~name.nc", false)]
    [InlineData("bad!name.nc", false)]
    public void Upload_names_must_be_safe_for_the_protocol(string name, bool expected) =>
        Assert.Equal(expected, SdCardProtocol.IsValidUploadName(name));

    [Fact]
    public void Upload_names_longer_than_the_firmware_limit_are_refused() =>
        Assert.False(SdCardProtocol.IsValidUploadName(new string('a', 41)));

    [Theory]
    [InlineData("job.nc", true)]
    [InlineData("job.NGC", true)]
    [InlineData("job.gcode", true)]
    [InlineData("P100.macro", true)]
    [InlineData("job.g", false)]
    [InlineData("job.mpf", false)]
    [InlineData("job", false)]
    public void The_filtered_listing_only_shows_the_firmware_whitelist(string name, bool expected) =>
        Assert.Equal(expected, SdCardProtocol.IsListedFileType(name));
}
