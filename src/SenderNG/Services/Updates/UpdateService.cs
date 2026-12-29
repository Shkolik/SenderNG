/*
 * UpdateService.cs - public GitHub release and manifest discovery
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

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using SenderNG.Core.Updates;

namespace SenderNG.Services.Updates;

/// <summary>Reads the newest eligible GitHub release and validates its shared manifest.
/// GitHub is the only service involved; no feed, token, or account is required.</summary>
public sealed class UpdateService : IUpdateService
{
    public const string Repository = "Shkolik/SenderNG";
    public const string AssetName = "update-manifest.json";

    private const string ApiBase = "https://api.github.com";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly string _currentVersion;
    private readonly string? _platform;
    private readonly Dictionary<string, CachedBody> _cache = new(StringComparer.Ordinal);

    public UpdateService()
        : this(CreateHttpClient(), AppVersion.Current, UpdatePlatforms.Current)
    {
    }

    internal UpdateService(HttpClient http, string currentVersion, string? platform)
    {
        _http = http;
        _currentVersion = currentVersion;
        _platform = platform;
    }

    public async Task<UpdateCheckResult> CheckAsync(UpdateChannel channel, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_platform))
            return UpdateCheckResult.Failed("This operating system and architecture have no update package.");

        try
        {
            var release = await FindReleaseAsync(channel, ct);
            if (release is null)
                return UpdateCheckResult.UpToDate();

            var manifestAsset = release.Assets.FirstOrDefault(a =>
                string.Equals(a.Name, AssetName, StringComparison.Ordinal));
            if (manifestAsset is null)
                return UpdateCheckResult.Failed(
                    $"Release {release.TagName} does not include {AssetName}.");

            var manifestJson = await GetStringAsync(manifestAsset.BrowserDownloadUrl, ct)
                ?? throw new UpdateCheckException($"{AssetName} could not be downloaded.");
            var manifest = JsonSerializer.Deserialize<UpdateManifestData>(manifestJson, Json)
                ?? throw new UpdateCheckException("The update manifest is empty.");

            var version = TrimTag(release.TagName);
            if (manifest.SchemaVersion != 1)
                throw new UpdateCheckException($"Unsupported update manifest schema {manifest.SchemaVersion}.");
            if (!string.Equals(manifest.Version, version, StringComparison.Ordinal) ||
                !string.Equals(manifest.Tag, release.TagName, StringComparison.Ordinal))
                throw new UpdateCheckException("The update manifest does not match its GitHub release.");
            if (!string.Equals(manifest.Channel, "stable", StringComparison.Ordinal) &&
                !string.Equals(manifest.Channel, "weekly", StringComparison.Ordinal))
                throw new UpdateCheckException("The update manifest names an unknown release channel.");
            if (manifest.UserData.Count == 0 || manifest.UserData.Any(path => !IsSafeRelativePath(path)))
                throw new UpdateCheckException("The update manifest has an invalid user-data path.");
            if (channel == UpdateChannel.Stable &&
                (release.Prerelease || manifest.Channel != "stable"))
                throw new UpdateCheckException("The stable channel returned a non-stable release.");

            if (!manifest.Platforms.TryGetValue(_platform, out var platform) ||
                platform.Core is null || string.IsNullOrWhiteSpace(platform.Core.Asset))
                throw new UpdateCheckException($"Release {manifest.Version} has no package for {_platform}.");

            var urls = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (var asset in release.Assets)
            {
                if (Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var uri) &&
                    uri.Scheme == Uri.UriSchemeHttps)
                    urls[asset.Name] = uri;
            }
            if (!urls.ContainsKey(platform.Core.Asset))
                throw new UpdateCheckException(
                    $"Release {manifest.Version} is missing asset {platform.Core.Asset}.");

            var info = new UpdateInfo(
                manifest.Version,
                manifest.Tag,
                manifest.Channel,
                new Uri(release.HtmlUrl),
                release.PublishedAt ?? release.CreatedAt,
                release.Body ?? string.Empty,
                manifest,
                _platform,
                urls);
            return string.Equals(manifest.Version, _currentVersion, StringComparison.OrdinalIgnoreCase)
                ? UpdateCheckResult.UpToDate()
                : UpdateCheckResult.Available(info);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is UpdateCheckException or HttpRequestException or JsonException or
                                       IOException or TaskCanceledException)
        {
            return UpdateCheckResult.Failed(ex.Message);
        }
    }

    private async Task<GitHubRelease?> FindReleaseAsync(UpdateChannel channel, CancellationToken ct)
    {
        if (channel == UpdateChannel.Stable)
        {
            var body = await GetStringAsync(
                $"{ApiBase}/repos/{Repository}/releases/latest", ct, notFoundIsEmpty: true);
            if (string.IsNullOrWhiteSpace(body))
                return null;
            return JsonSerializer.Deserialize<GitHubRelease>(body, Json);
        }

        var listBody = await GetStringAsync(
            $"{ApiBase}/repos/{Repository}/releases?per_page=30", ct, notFoundIsEmpty: true);
        if (string.IsNullOrWhiteSpace(listBody))
            return null;
        var releases = JsonSerializer.Deserialize<List<GitHubRelease>>(listBody, Json) ?? [];
        return releases
            .Where(r => !r.Draft && !string.IsNullOrWhiteSpace(r.TagName))
            .OrderByDescending(r => r.PublishedAt ?? r.CreatedAt)
            .FirstOrDefault();
    }

    private async Task<string?> GetStringAsync(string url, CancellationToken ct, bool notFoundIsEmpty = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("SenderNG/" + UserAgentVersion(_currentVersion));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        if (_cache.TryGetValue(url, out var cached))
            request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(cached.ETag));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            return cached.Body;
        if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsEmpty)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new UpdateCheckException(DescribeHttpFailure(response));

        var body = await response.Content.ReadAsStringAsync(ct);
        var etag = response.Headers.ETag?.Tag;
        if (!string.IsNullOrWhiteSpace(etag))
            _cache[url] = new CachedBody(etag, body);
        return body;
    }

    private static string DescribeHttpFailure(HttpResponseMessage response)
    {
        var remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
            ? values.FirstOrDefault()
            : null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            (response.StatusCode == HttpStatusCode.Forbidden && remaining == "0"))
            return "GitHub's public request limit was reached. Try again later.";
        return $"GitHub returned {(int)response.StatusCode} ({response.ReasonPhrase}).";
    }

    private static string TrimTag(string tag) =>
        tag.StartsWith('v') ? tag[1..] : tag;

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            return false;
        return !path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or "..");
    }

    private static string UserAgentVersion(string version)
    {
        var cleaned = new string(version.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return cleaned.Length == 0 ? "unknown" : cleaned;
    }

    private static HttpClient CreateHttpClient() =>
        new() { Timeout = TimeSpan.FromSeconds(15) };

    private sealed record CachedBody(string ETag, string Body);

    private sealed class UpdateCheckException(string message) : Exception(message);

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string TagName { get; init; } = string.Empty;
        [JsonPropertyName("html_url")] public string HtmlUrl { get; init; } = string.Empty;
        [JsonPropertyName("body")] public string? Body { get; init; }
        [JsonPropertyName("draft")] public bool Draft { get; init; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; init; }
        [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; init; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; init; }
        [JsonPropertyName("assets")] public List<GitHubAsset> Assets { get; init; } = [];
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
        [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; init; } = string.Empty;
    }
}
