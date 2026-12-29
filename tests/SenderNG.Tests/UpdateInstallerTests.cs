/*
 * UpdateInstallerTests.cs - verified staging and portable replacement tests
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

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SenderNG.Services.Updates;
using Xunit;

namespace SenderNG.Tests;

public class UpdateInstallerTests
{
    private static readonly string Platform = UpdatePlatforms.Current ?? "win64";
    private static readonly string Runner = OperatingSystem.IsWindows() ? "SenderNG.exe" : "SenderNG";

    [Fact]
    public async Task Prepare_stages_core_and_only_installed_repo_plugins()
    {
        using var fixture = new UpdateFixture(plugins: ["hpgl", "excellon"]);
        fixture.InstallFile("Modules/SenderNG.Modules.Common.dll", "sdk-v1");
        fixture.InstallFile("Modules/SenderNG.Modules.Hpgl.dll", "hpgl-v1");
        fixture.InstallFile("Modules/hpgl/Locale/en.json", "old-locale");
        fixture.InstallFile("Modules/Thing.dll", "custom");
        fixture.InstallFile("global.json", "{\"theme\":\"dark\"}");
        var installer = fixture.CreateInstaller();

        var staged = await installer.PrepareAsync(fixture.Info, TestContext.Current.CancellationToken);

        Assert.Equal("0.4.0", staged.Version);
        Assert.True(File.Exists(staged.HelperPath));
        Assert.True(File.Exists(staged.PlanPath));
        Assert.Equal("new-core", File.ReadAllText(Path.Combine(staged.StagingDirectory, "payload", "core", "SenderNG.dll")));
        Assert.True(File.Exists(Path.Combine(staged.StagingDirectory, "payload", "plugins", "hpgl", "SenderNG.Modules.Hpgl.dll")));
        Assert.False(Directory.Exists(Path.Combine(staged.StagingDirectory, "payload", "plugins", "excellon")));
        var plan = JsonSerializer.Deserialize<UpdatePlan>(
            File.ReadAllText(staged.PlanPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(["hpgl"], plan.InstalledPlugins);
        Assert.Contains("global.json", plan.UserData);
        Assert.Contains("profiles", plan.UserData);
        Assert.Equal([$"SenderNG-0.4.0-{Platform}.zip", $"SenderNG-plugin-hpgl-0.4.0-{Platform}.zip"],
            fixture.Downloads);
        Assert.Equal("{\"theme\":\"dark\"}", fixture.InstallText("global.json"));
        Assert.Equal("hpgl-v1", fixture.InstallText("Modules/SenderNG.Modules.Hpgl.dll"));
    }

    [Fact]
    public async Task Prepare_rejects_a_hash_mismatch_and_removes_its_staging()
    {
        using var fixture = new UpdateFixture(coreShaOverride: new string('0', 64));
        var installer = fixture.CreateInstaller();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.PrepareAsync(fixture.Info, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.StagingParent));
    }

    [Fact]
    public void Extract_rejects_archive_entries_outside_the_expected_root()
    {
        var dir = TempDirectory();
        var zip = Path.Combine(dir, "bad.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("SenderNG/../escaped.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }

        var destination = Path.Combine(dir, "out");
        Assert.Throws<InvalidDataException>(() => UpdateArchive.ExtractZipRoot(zip, "SenderNG", destination));
        Assert.False(File.Exists(Path.Combine(dir, "escaped.txt")));
    }

    [Fact]
    public void Detect_installed_plugins_accepts_assembly_or_module_directory()
    {
        var root = TempDirectory();
        var modules = Path.Combine(root, "Modules");
        Directory.CreateDirectory(Path.Combine(modules, "hpgl"));
        Directory.CreateDirectory(Path.Combine(modules, "excellon"));
        File.WriteAllText(Path.Combine(modules, "SenderNG.Modules.Excellon.dll"), "dll");
        var platform = new UpdateManifestPlatform
        {
            Plugins = new Dictionary<string, UpdateManifestPlugin>
            {
                ["hpgl"] = Plugin("hpgl", "0.4.0"),
                ["excellon"] = Plugin("excellon", "0.4.0"),
                ["plotter"] = Plugin("plotter", "0.4.0")
            }
        };

        var found = UpdateInstaller.DetectInstalledPlugins(modules, platform);

        Assert.Equal(["excellon", "hpgl"], found);
    }

    [Fact]
    public async Task Apply_installs_core_and_selected_plugins_while_preserving_user_data_and_other_plugins()
    {
        using var fixture = new UpdateFixture(plugins: ["hpgl", "excellon"]);
        fixture.InstallFile("SenderNG.dll", "old-core");
        fixture.InstallFile("Modules/SenderNG.Modules.Common.dll", "old-sdk");
        fixture.InstallFile("Modules/Silk.NET.Obsolete.dll", "stale-core-dependency");
        fixture.InstallFile("Modules/SenderNG.Modules.Hpgl.dll", "old-hpgl");
        fixture.InstallFile("Modules/hpgl/Locale/en.json", "old-locale");
        fixture.InstallFile("Modules/hpgl/obsolete.txt", "old-only-file");
        fixture.InstallFile("Modules/Thing.dll", "custom-assembly");
        fixture.InstallFile("Modules/thing/Locale/en.json", "custom-locale");
        fixture.InstallFile("Modules/Legacy.dll", "removed-from-release");
        fixture.InstallFile("Modules/legacy/extra.json", "legacy-payload");
        fixture.InstallFile("global.json", "{\"theme\":\"dark\"}");
        fixture.InstallFile("profiles/mill.json", "{\"id\":\"mill\"}");
        fixture.InstallFile("profiles/mill.probing.json", "probe-grid");
        fixture.InstallFile("profiles/archive/kept.txt", "nested-user-data");
        fixture.InstallFile("probing.json", "probes");
        fixture.InstallFile("heightmap.hmap.json", "heightmap");
        fixture.InstallFile("grbl-settings-demo.txt", "demo-settings");

        var staged = await fixture.CreateInstaller().PrepareAsync(fixture.Info, TestContext.Current.CancellationToken);
        var launched = new List<(string Exe, string Directory)>();
        var engine = new UpdateApplyEngine(
            (_, _, _) => Task.FromResult(true),
            (exe, dir) =>
            {
                launched.Add((exe, dir));
                return new FakeProcess(alive: true);
            },
            TimeSpan.Zero, TimeSpan.Zero);

        var result = await engine.ApplyAsync(fixture.Plan(staged), staged.StagingDirectory, 123,
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal("new-core", fixture.InstallText("SenderNG.dll"));
        Assert.Equal("new-sdk", fixture.InstallText("Modules/SenderNG.Modules.Common.dll"));
        Assert.False(File.Exists(fixture.InstallPath("Modules/Silk.NET.Obsolete.dll")));
        Assert.Equal("new-hpgl", fixture.InstallText("Modules/SenderNG.Modules.Hpgl.dll"));
        Assert.Equal("new-hpgl-locale", fixture.InstallText("Modules/hpgl/Locale/en.json"));
        Assert.False(File.Exists(fixture.InstallPath("Modules/hpgl/obsolete.txt")));
        Assert.False(Directory.Exists(fixture.InstallPath("Modules/excellon")));
        Assert.Equal("custom-assembly", fixture.InstallText("Modules/Thing.dll"));
        Assert.Equal("custom-locale", fixture.InstallText("Modules/thing/Locale/en.json"));
        Assert.Equal("removed-from-release", fixture.InstallText("Modules/Legacy.dll"));
        Assert.Equal("legacy-payload", fixture.InstallText("Modules/legacy/extra.json"));
        Assert.Equal("{\"theme\":\"dark\"}", fixture.InstallText("global.json"));
        Assert.Equal("{\"id\":\"mill\"}", fixture.InstallText("profiles/mill.json"));
        Assert.Equal("probe-grid", fixture.InstallText("profiles/mill.probing.json"));
        Assert.Equal("nested-user-data", fixture.InstallText("profiles/archive/kept.txt"));
        Assert.Equal("probes", fixture.InstallText("probing.json"));
        Assert.Equal("heightmap", fixture.InstallText("heightmap.hmap.json"));
        Assert.Equal("demo-settings", fixture.InstallText("grbl-settings-demo.txt"));
        Assert.Equal(fixture.InstallPath(Runner), Assert.Single(launched).Exe);
        Assert.Equal(fixture.InstallDirectory, launched[0].Directory);
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*candidate*"));
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*backup*"));
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*failed*"));
    }

    [Fact]
    public async Task Failed_first_launch_restores_the_previous_installation()
    {
        using var fixture = new UpdateFixture(plugins: ["hpgl"]);
        fixture.InstallFile("SenderNG.dll", "old-core");
        fixture.InstallFile("Modules/SenderNG.Modules.Common.dll", "old-sdk");
        fixture.InstallFile("Modules/SenderNG.Modules.Hpgl.dll", "old-hpgl");
        fixture.InstallFile("Modules/hpgl/obsolete.txt", "old-only-file");
        fixture.InstallFile("Modules/Thing.dll", "custom");
        fixture.InstallFile("global.json", "{\"theme\":\"dark\"}");
        fixture.InstallFile("profiles/mill.json", "{\"id\":\"mill\"}");
        var staged = await fixture.CreateInstaller().PrepareAsync(fixture.Info, TestContext.Current.CancellationToken);
        var launched = new List<string>();
        var engine = new UpdateApplyEngine(
            (_, _, _) => Task.FromResult(true),
            (exe, _) =>
            {
                launched.Add(exe);
                return new FakeProcess(alive: launched.Count != 1);
            },
            TimeSpan.Zero, TimeSpan.Zero);

        var result = await engine.ApplyAsync(fixture.Plan(staged), staged.StagingDirectory, 0,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("exited during startup", result.Message);
        Assert.Equal("old-core", fixture.InstallText("SenderNG.dll"));
        Assert.Equal("old-sdk", fixture.InstallText("Modules/SenderNG.Modules.Common.dll"));
        Assert.Equal("old-hpgl", fixture.InstallText("Modules/SenderNG.Modules.Hpgl.dll"));
        Assert.Equal("old-only-file", fixture.InstallText("Modules/hpgl/obsolete.txt"));
        Assert.Equal("custom", fixture.InstallText("Modules/Thing.dll"));
        Assert.Equal("{\"theme\":\"dark\"}", fixture.InstallText("global.json"));
        Assert.Equal("{\"id\":\"mill\"}", fixture.InstallText("profiles/mill.json"));
        Assert.Equal(2, launched.Count);
        Assert.Equal(fixture.InstallPath(Runner), launched[1]);
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*backup*"));
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*failed*"));
    }

    [Fact]
    public async Task Bad_payload_never_touches_the_current_installation()
    {
        using var fixture = new UpdateFixture(plugins: []);
        fixture.InstallFile("SenderNG.dll", "old-core");
        fixture.InstallFile("global.json", "settings");
        var emptyStage = TempDirectory();
        var launched = 0;
        var engine = new UpdateApplyEngine(
            (_, _, _) => Task.FromResult(true),
            (_, _) =>
            {
                launched++;
                return new FakeProcess(alive: true);
            },
            TimeSpan.Zero, TimeSpan.Zero);

        var result = await engine.ApplyAsync(fixture.Plan(emptyStage, staged: false), emptyStage, 0,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(0, launched);
        Assert.Equal("old-core", fixture.InstallText("SenderNG.dll"));
        Assert.Equal("settings", fixture.InstallText("global.json"));
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*backup*"));
        Assert.Empty(Directory.EnumerateDirectories(fixture.InstallParent, "*candidate*"));
    }

    [Fact]
    public async Task Timed_out_previous_process_leaves_the_installation_unchanged()
    {
        using var fixture = new UpdateFixture(plugins: []);
        fixture.InstallFile("SenderNG.dll", "old-core");
        var stage = TempDirectory();
        var engine = new UpdateApplyEngine(
            (_, _, _) => Task.FromResult(false),
            (_, _) =>
            {
                Assert.Fail("Nothing should launch while the old process is still running.");
                return null;
            },
            TimeSpan.Zero, TimeSpan.Zero);

        var result = await engine.ApplyAsync(fixture.Plan(stage, staged: false), stage, 42,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("did not exit", result.Message);
        Assert.Equal("old-core", fixture.InstallText("SenderNG.dll"));
    }

    private static UpdateManifestPlugin Plugin(string id, string version) => new(
        version,
        $"SenderNG.Modules.{id}.dll",
        $"SenderNG-plugin-{id}-{version}-{Platform}.zip",
        new string('a', 64),
        10);

    private static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "senderng-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakeProcess(bool alive) : ILaunchedUpdateProcess
    {
        public Task<bool> StaysAliveAsync(TimeSpan grace, CancellationToken ct) => Task.FromResult(alive);
        public void Dispose() { }
    }

    private sealed class FileServer : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];
        public void Add(string url, byte[] data) => _files[url] = data;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(request.RequestUri.Segments[^1]);
            return Task.FromResult(_files.TryGetValue(url, out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class UpdateFixture : IDisposable
    {
        private readonly string _root;
        private readonly FileServer _server = new();
        public UpdateInfo Info { get; }
        public string InstallParent { get; }
        public string InstallDirectory { get; }
        public string StagingParent { get; }
        public List<string> Downloads => _server.Requests;

        public UpdateFixture(string[]? plugins = null, string? coreShaOverride = null)
        {
            _root = TempDirectory();
            InstallParent = Path.Combine(_root, "install-parent");
            InstallDirectory = Path.Combine(InstallParent, "SenderNG");
            StagingParent = Path.Combine(_root, "stage-parent");
            Directory.CreateDirectory(InstallDirectory);
            Directory.CreateDirectory(StagingParent);

            var coreZip = MakeZip("SenderNG", Path.Combine(_root, "packages"), dir =>
            {
                File.WriteAllText(Path.Combine(dir, Runner), "runner");
                File.WriteAllText(Path.Combine(dir, "SenderNG.dll"), "new-core");
                Directory.CreateDirectory(Path.Combine(dir, "Modules"));
                File.WriteAllText(Path.Combine(dir, "Modules", "SenderNG.Modules.Common.dll"), "new-sdk");
                File.WriteAllText(Path.Combine(dir, "Modules", "SenderNG.Modules.Common.Render.dll"), "new-render-sdk");
                File.WriteAllText(Path.Combine(dir, "LICENSE"), "BSD");
            });
            var coreName = $"SenderNG-0.4.0-{Platform}.zip";
            var assets = new Dictionary<string, (string File, string Sha, long Size)>
            {
                [coreName] = (coreZip, Sha(coreZip), new FileInfo(coreZip).Length)
            };
            var pluginEntries = new Dictionary<string, UpdateManifestPlugin>(StringComparer.Ordinal);
            foreach (var id in plugins ?? [])
            {
                var assembly = $"SenderNG.Modules.{char.ToUpperInvariant(id[0])}{id[1..]}.dll";
                var zip = MakeZip(id, Path.Combine(_root, "packages"), dir =>
                {
                    File.WriteAllText(Path.Combine(dir, assembly), $"new-{id}");
                    Directory.CreateDirectory(Path.Combine(dir, id, "Locale"));
                    File.WriteAllText(Path.Combine(dir, id, "Locale", "en.json"), $"new-{id}-locale");
                    File.WriteAllText(Path.Combine(dir, "README.txt"), "readme");
                });
                var asset = $"SenderNG-plugin-{id}-0.4.0-{Platform}.zip";
                var sha = Sha(zip);
                var size = new FileInfo(zip).Length;
                assets[asset] = (zip, sha, size);
                pluginEntries[id] = new UpdateManifestPlugin("0.4.0", assembly, asset, sha, size);
            }

            var urls = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (var (name, value) in assets)
            {
                var url = new Uri("https://downloads.test/" + name);
                urls[name] = url;
                _server.Add(url.AbsoluteUri, File.ReadAllBytes(value.File));
            }
            var core = new UpdateManifestArtifact(coreName,
                coreShaOverride ?? assets[coreName].Sha, assets[coreName].Size);
            var manifest = new UpdateManifestData
            {
                Version = "0.4.0",
                Tag = "v0.4.0",
                Channel = "stable",
                UserData = ["global.json", "profiles", "probing.json", "heightmap.hmap.json",
                    "grbl-settings-demo.txt"],
                Platforms = new Dictionary<string, UpdateManifestPlatform>
                {
                    [Platform] = new() { Core = core, Plugins = pluginEntries }
                }
            };
            Info = new UpdateInfo("0.4.0", "v0.4.0", "stable",
                new Uri("https://github.com/Shkolik/SenderNG/releases/tag/v0.4.0"),
                DateTimeOffset.Parse("2026-12-29T00:00:00Z"), string.Empty, manifest, Platform, urls);
        }

        public UpdateInstaller CreateInstaller()
        {
            var client = new HttpClient(_server);
            return new UpdateInstaller(client, InstallDirectory, StagingParent);
        }

        public UpdatePlan Plan(string stagingDirectory, bool staged = true) => new()
        {
            TargetDirectory = InstallDirectory,
            RunnerFileName = Runner,
            Version = "0.4.0",
            InstalledPlugins = staged
                ? JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllText(Path.Combine(stagingDirectory, "update-plan.json")),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.InstalledPlugins
                : [],
            UserData = Info.Manifest.UserData.ToList()
        };

        public UpdatePlan Plan(StagedUpdate staged) => Plan(staged.StagingDirectory);

        public string InstallPath(string relative) => Path.Combine(InstallDirectory, relative);
        public string InstallText(string relative) => File.ReadAllText(InstallPath(relative));
        public void InstallFile(string relative, string content)
        {
            var path = InstallPath(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private string MakeZip(string rootName, string packages, Action<string> populate)
        {
            var source = Path.Combine(_root, "sources", Guid.NewGuid().ToString("N"), rootName);
            Directory.CreateDirectory(source);
            populate(source);
            var zip = Path.Combine(packages, Guid.NewGuid().ToString("N") + ".zip");
            Directory.CreateDirectory(packages);
            ZipFile.CreateFromDirectory(source, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
            return zip;
        }

        private static string Sha(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
    }
}
