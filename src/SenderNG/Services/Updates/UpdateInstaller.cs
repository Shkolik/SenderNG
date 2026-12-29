/*
 * UpdateInstaller.cs - downloads and stages a verified portable update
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

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SenderNG.Services.Updates;

public sealed record StagedUpdate(
    string Version,
    string StagingDirectory,
    string PlanPath,
    string HelperPath);

public interface IUpdateInstaller
{
    Task<StagedUpdate> PrepareAsync(UpdateInfo update, CancellationToken ct = default);

    void StartInstall(StagedUpdate staged, int waitingProcessId);
}

/// <summary>Downloads the core and matching releases of installed plugins into a
/// sibling staging directory. It never writes into the running installation; the
/// staged new application performs the replacement after this process exits.</summary>
public sealed class UpdateInstaller : IUpdateInstaller
{
    private static readonly JsonSerializerOptions PlanJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly HttpClient _http;
    private readonly string _installDirectory;
    private readonly string _stagingParent;

    public UpdateInstaller()
        : this(CreateHttpClient(), AppContext.BaseDirectory)
    {
    }

    internal UpdateInstaller(HttpClient http, string installDirectory, string? stagingParent = null)
    {
        _http = http;
        _installDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        _stagingParent = stagingParent ?? Path.GetDirectoryName(_installDirectory)
            ?? throw new InvalidOperationException("The installation folder has no parent folder to stage an update in.");
    }

    public async Task<StagedUpdate> PrepareAsync(UpdateInfo update, CancellationToken ct = default)
    {
        if (!update.Manifest.Platforms.TryGetValue(update.Platform, out var platform))
            throw new InvalidDataException($"The update has no package description for {update.Platform}.");

        var stagingDirectory = Path.Combine(
            _stagingParent, ".senderng-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            var downloads = Path.Combine(stagingDirectory, "downloads");
            var coreDirectory = Path.Combine(stagingDirectory, "payload", "core");
            var pluginsDirectory = Path.Combine(stagingDirectory, "payload", "plugins");
            Directory.CreateDirectory(downloads);
            Directory.CreateDirectory(pluginsDirectory);

            var coreZip = await DownloadAsync(update, platform.Core, downloads, ct);
            UpdateArchive.ExtractZipRoot(coreZip, "SenderNG", coreDirectory);
            var runner = OperatingSystem.IsWindows() ? "SenderNG.exe" : "SenderNG";
            var helper = Path.Combine(coreDirectory, runner);
            if (!File.Exists(helper))
                throw new InvalidDataException($"The update archive does not contain {runner}.");
            UpdateArchive.MakeExecutable(helper);

            var modules = Path.Combine(_installDirectory, "Modules");
            var selected = DetectInstalledPlugins(modules, platform);
            foreach (var id in selected)
            {
                if (!platform.Plugins.TryGetValue(id, out var plugin))
                    continue;
                var zip = await DownloadAsync(update, new UpdateManifestArtifact(
                    plugin.Asset, plugin.Sha256, plugin.Size), downloads, ct);
                var pluginDirectory = Path.Combine(pluginsDirectory, id);
                UpdateArchive.ExtractZipRoot(zip, id, pluginDirectory);
                File.Delete(Path.Combine(pluginDirectory, "README.txt"));
                if (!File.Exists(Path.Combine(pluginDirectory, plugin.Assembly)))
                    throw new InvalidDataException(
                        $"The update archive for plugin {id} does not contain {plugin.Assembly}.");
            }

            var plan = new UpdatePlan
            {
                TargetDirectory = _installDirectory,
                RunnerFileName = runner,
                Version = update.Version,
                InstalledPlugins = selected.ToList(),
                UserData = update.Manifest.UserData.Distinct(StringComparer.Ordinal).ToList()
            };
            var planPath = Path.Combine(stagingDirectory, "update-plan.json");
            await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(plan, PlanJson),
                new UTF8Encoding(false), ct);
            return new StagedUpdate(update.Version, stagingDirectory, planPath, helper);
        }
        catch
        {
            UpdateArchive.TryDeleteDirectory(stagingDirectory);
            throw;
        }
    }

    public void StartInstall(StagedUpdate staged, int waitingProcessId)
    {
        if (!File.Exists(staged.HelperPath))
            throw new FileNotFoundException("The staged update helper is missing.", staged.HelperPath);

        var start = new ProcessStartInfo
        {
            FileName = staged.HelperPath,
            WorkingDirectory = Path.GetDirectoryName(staged.HelperPath)!,
            UseShellExecute = false
        };
        start.ArgumentList.Add("--apply-update");
        start.ArgumentList.Add(staged.PlanPath);
        start.ArgumentList.Add("--wait-pid");
        start.ArgumentList.Add(waitingProcessId.ToString(CultureInfo.InvariantCulture));
        if (Process.Start(start) is null)
            throw new InvalidOperationException("The staged update helper could not be started.");
    }

    internal static IReadOnlyList<string> DetectInstalledPlugins(
        string modulesDirectory, UpdateManifestPlatform platform)
    {
        if (!Directory.Exists(modulesDirectory))
            return [];
        return platform.Plugins
            .Where(pair =>
                File.Exists(Path.Combine(modulesDirectory, pair.Value.Assembly)) ||
                Directory.Exists(Path.Combine(modulesDirectory, pair.Key)))
            .Select(pair => pair.Key)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<string> DownloadAsync(
        UpdateInfo update, UpdateManifestArtifact artifact, string downloads, CancellationToken ct)
    {
        if (!update.AssetUrls.TryGetValue(artifact.Asset, out var url))
            throw new InvalidDataException($"The release has no download URL for {artifact.Asset}.");
        if (artifact.Sha256.Length != 64 || !artifact.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException($"The manifest has an invalid SHA-256 for {artifact.Asset}.");
        if (artifact.Size <= 0)
            throw new InvalidDataException($"The manifest has an invalid size for {artifact.Asset}.");
        var fileName = Path.GetFileName(artifact.Asset);
        if (string.IsNullOrWhiteSpace(fileName) || fileName != artifact.Asset)
            throw new InvalidDataException($"The manifest has an invalid asset name '{artifact.Asset}'.");

        var path = Path.Combine(downloads, fileName);
        using (var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(ct);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, ct);
        }

        var file = new FileInfo(path);
        if (file.Length != artifact.Size)
            throw new InvalidDataException(
                $"{artifact.Asset} has size {file.Length}, expected {artifact.Size}.");
        string hash;
        await using (var stream = File.OpenRead(path))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        if (!string.Equals(hash, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{artifact.Asset} failed its SHA-256 check.");
        return path;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SenderNG");
        return client;
    }
}

internal sealed class UpdatePlan
{
    public int SchemaVersion { get; init; } = 1;
    public string TargetDirectory { get; init; } = string.Empty;
    public string RunnerFileName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public List<string> InstalledPlugins { get; init; } = [];
    public List<string> UserData { get; init; } = [];
}
