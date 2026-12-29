/*
 * UpdateManifest.cs - shared update manifest fragments and merge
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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReleaseManager;

public sealed record ManifestArtifact(string Asset, string Sha256, long Size);

public sealed record ManifestPluginArtifact(
    string Version,
    string Assembly,
    string Asset,
    string Sha256,
    long Size);

public sealed class ManifestPlatform
{
    public ManifestArtifact Core { get; init; } = null!;
    public Dictionary<string, ManifestPluginArtifact> Plugins { get; init; } = new(StringComparer.Ordinal);
}

public sealed class UpdateManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string Version { get; init; } = string.Empty;
    public string Tag { get; init; } = string.Empty;
    public string Channel { get; init; } = string.Empty;
    public IReadOnlyList<string> UserData { get; init; } = UpdateManifestFiles.DefaultUserData;
    public Dictionary<string, ManifestPlatform> Platforms { get; init; } = new(StringComparer.Ordinal);
}

public static class UpdateManifestFiles
{
    public const string FinalFileName = "update-manifest.json";
    public const string FragmentPrefix = "manifest-";

    /// <summary>Paths inside the portable install owned by the user, not by a release.
    /// The updater backs these up from the old install and restores them into the new one.</summary>
    public static readonly IReadOnlyList<string> DefaultUserData =
    [
        "global.json",
        "profiles",
        "probing.json",
        "heightmap.hmap.json",
        "grbl-settings-demo.txt"
    ];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static ManifestArtifact DescribeArtifact(string zipPath) => new(
        Path.GetFileName(zipPath),
        Sha256(zipPath),
        new FileInfo(zipPath).Length);

    public static ManifestPluginArtifact DescribePluginArtifact(
        string zipPath, string version, string assembly) => new(
        version,
        assembly,
        Path.GetFileName(zipPath),
        Sha256(zipPath),
        new FileInfo(zipPath).Length);

    public static void Write(string path, UpdateManifest manifest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, Json) + "\n", new UTF8Encoding(false));
    }

    public static UpdateManifest Read(string path)
    {
        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw new StagingException($"Invalid update manifest '{path}': {ex.Message}");
        }

        if (manifest is null)
            throw new StagingException($"Empty update manifest '{path}'.");
        if (manifest.SchemaVersion != 1)
            throw new StagingException($"Unsupported update manifest schema {manifest.SchemaVersion} in '{path}'.");
        if (string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.Tag) ||
            string.IsNullOrWhiteSpace(manifest.Channel))
            throw new StagingException($"Update manifest '{path}' is missing version, tag, or channel.");
        if (manifest.Platforms.Count == 0)
            throw new StagingException($"Update manifest '{path}' contains no platforms.");
        if (manifest.UserData.Count == 0 || manifest.UserData.Any(p =>
                string.IsNullOrWhiteSpace(p) || Path.IsPathRooted(p) ||
                p.Split('/', '\\').Any(segment => segment is ".." or "")))
            throw new StagingException($"Update manifest '{path}' has an invalid user-data path.");
        foreach (var (platform, entry) in manifest.Platforms)
        {
            if (entry.Core is null || string.IsNullOrWhiteSpace(entry.Core.Asset) ||
                string.IsNullOrWhiteSpace(entry.Core.Sha256) || entry.Core.Size <= 0)
                throw new StagingException($"Update manifest '{path}' has an invalid core entry for '{platform}'.");
            foreach (var (id, plugin) in entry.Plugins)
            {
                if (string.IsNullOrWhiteSpace(plugin.Asset) || string.IsNullOrWhiteSpace(plugin.Sha256) ||
                    plugin.Size <= 0 || string.IsNullOrWhiteSpace(plugin.Version) ||
                    string.IsNullOrWhiteSpace(plugin.Assembly))
                    throw new StagingException($"Update manifest '{path}' has an invalid plugin '{id}' for '{platform}'.");
            }
        }

        return manifest;
    }

    /// <summary>Combines the per-platform fragments into the one manifest attached to the release.</summary>
    public static UpdateManifest Merge(IEnumerable<string> paths)
    {
        var files = paths.OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (files.Count == 0)
            throw new StagingException("No per-platform update manifest fragments were found.");

        var fragments = files.Select(Read).ToList();
        var first = fragments[0];
        var platforms = new Dictionary<string, ManifestPlatform>(StringComparer.Ordinal);
        foreach (var fragment in fragments)
        {
            if (fragment.Version != first.Version || fragment.Tag != first.Tag || fragment.Channel != first.Channel)
                throw new StagingException(
                    $"Update manifest fragments disagree on release identity: " +
                    $"'{first.Version}/{first.Tag}/{first.Channel}' versus '{fragment.Version}/{fragment.Tag}/{fragment.Channel}'.");
            if (!fragment.UserData.SequenceEqual(first.UserData))
                throw new StagingException("Update manifest fragments disagree on user-data paths.");
            foreach (var (platform, entry) in fragment.Platforms)
            {
                if (!platforms.TryAdd(platform, entry))
                    throw new StagingException($"Update manifest contains platform '{platform}' more than once.");
            }
        }

        return new UpdateManifest
        {
            Version = first.Version,
            Tag = first.Tag,
            Channel = first.Channel,
            UserData = first.UserData,
            Platforms = platforms
        };
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

public static class ManifestCommand
{
    public const string Usage =
        "Usage: dotnet run --project tools/ReleaseManager -- merge-manifest --dir <assets-dir> --out <manifest.json>\n" +
        "Combines manifest-*.json fragments from all platform builds into update-manifest.json.";

    public static bool IsCommand(string[] args) =>
        args.Length > 0 && args[0] == "merge-manifest";

    public static int Run(string[] args)
    {
        string? dir = null;
        string? output = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dir":
                    dir = RequireValue(args, ref i);
                    break;
                case "--out":
                    output = RequireValue(args, ref i);
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine(Usage);
                    return 0;
                default:
                    throw new CliException($"Unknown option '{args[i]}'.\n\n{Usage}");
            }
        }

        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(output))
            throw new CliException(Usage);
        if (!Directory.Exists(dir))
            throw new CliException($"Manifest fragment directory not found: {dir}");

        var fragments = Directory.EnumerateFiles(dir, UpdateManifestFiles.FragmentPrefix + "*.json")
            .OrderBy(p => p, StringComparer.Ordinal);
        var merged = UpdateManifestFiles.Merge(fragments);
        UpdateManifestFiles.Write(output, merged);
        Console.WriteLine($"update manifest: {output} ({merged.Platforms.Count} platforms)");
        return 0;
    }

    private static string RequireValue(string[] args, ref int i)
    {
        if (i + 1 >= args.Length)
            throw new CliException($"Option '{args[i]}' requires a value.");
        return args[++i];
    }
}
