/*
 * UpdateManifestTests.cs - update manifest fragment and merge tests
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

namespace ReleaseManager.Tests;

public class UpdateManifestTests
{
    [Fact]
    public void Merge_combines_platforms_and_plugin_entries()
    {
        var dir = TempDir.New();
        var win = WriteFragment(dir, "win64", [Plugin("excellon", "0.3.0")]);
        var linux = WriteFragment(dir, "linux-x64", [Plugin("hpgl", "0.3.0")]);

        var merged = UpdateManifestFiles.Merge([win, linux]);

        Assert.Equal("0.3.0", merged.Version);
        Assert.Equal("v0.3.0", merged.Tag);
        Assert.Equal("stable", merged.Channel);
        Assert.Equal(["linux-x64", "win64"], merged.Platforms.Keys.OrderBy(k => k));
        Assert.Equal("SenderNG.Modules.excellon.dll", merged.Platforms["win64"].Plugins["excellon"].Assembly);
        Assert.Equal("SenderNG-modules-hpgl.zip", merged.Platforms["linux-x64"].Plugins["hpgl"].Asset);
    }

    [Fact]
    public void Merge_rejects_mismatched_release_identity()
    {
        var dir = TempDir.New();
        var win = WriteFragment(dir, "win64", version: "0.3.0", plugins: []);
        var linux = WriteFragment(dir, "linux-x64", version: "0.3.1", plugins: []);

        var error = Assert.Throws<StagingException>(() => UpdateManifestFiles.Merge([win, linux]));
        Assert.Contains("disagree on release identity", error.Message);
    }

    [Fact]
    public void Merge_rejects_duplicate_platforms()
    {
        var dir = TempDir.New();
        var first = WriteFragment(dir, "win64", plugins: []);
        var second = WriteFragment(TempDir.New(), "win64", plugins: []);

        var error = Assert.Throws<StagingException>(() => UpdateManifestFiles.Merge([first, second]));
        Assert.Contains("more than once", error.Message);
    }

    [Fact]
    public void Manifest_command_writes_the_merged_manifest()
    {
        var dir = TempDir.New();
        WriteFragment(dir, "win64", [Plugin("plotter", "0.3.0")]);
        var output = Path.Combine(dir, UpdateManifestFiles.FinalFileName);

        var exit = ManifestCommand.Run(["merge-manifest", "--dir", dir, "--out", output]);

        Assert.Equal(0, exit);
        var merged = UpdateManifestFiles.Read(output);
        Assert.True(merged.Platforms.ContainsKey("win64"));
        Assert.True(merged.Platforms["win64"].Plugins.ContainsKey("plotter"));
    }

    private static ManifestPluginArtifact Plugin(string id, string version) => new(
        version,
        $"SenderNG.Modules.{id}.dll",
        $"SenderNG-modules-{id}.zip",
        new string('a', 64),
        42);

    private static string WriteFragment(
        string dir,
        string platform,
        ManifestPluginArtifact[]? plugins = null,
        string version = "0.3.0")
    {
        var entries = new Dictionary<string, ManifestPluginArtifact>(StringComparer.Ordinal);
        foreach (var plugin in plugins ?? [])
            entries[plugin.Asset.Replace("SenderNG-modules-", "").Replace(".zip", "")] = plugin;
        var manifest = new UpdateManifest
        {
            Version = version,
            Tag = "v" + version,
            Channel = "stable",
            Platforms = new Dictionary<string, ManifestPlatform>(StringComparer.Ordinal)
            {
                [platform] = new()
                {
                    Core = new ManifestArtifact($"SenderNG-{version}-{platform}.zip", new string('b', 64), 100),
                    Plugins = entries
                }
            }
        };
        var path = Path.Combine(dir, $"manifest-{platform}.json");
        UpdateManifestFiles.Write(path, manifest);
        return path;
    }
}
