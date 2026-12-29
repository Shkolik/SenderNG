/*
 * UpdateServiceTests.cs - GitHub release selection and manifest validation tests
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
using System.Text;
using System.Text.Json;
using SenderNG.Core.Updates;
using SenderNG.Services.Updates;
using Xunit;

namespace SenderNG.Tests;

public class UpdateServiceTests
{
    private const string Latest = "https://api.github.com/repos/Shkolik/SenderNG/releases/latest";
    private const string List = "https://api.github.com/repos/Shkolik/SenderNG/releases?per_page=30";
    private const string ManifestUrl = "https://github.com/Shkolik/SenderNG/releases/download/v0.3.0/update-manifest.json";
    private const string WeeklyManifestUrl = "https://github.com/Shkolik/SenderNG/releases/download/v0.3.0-20261229/update-manifest.json";

    [Fact]
    public async Task Stable_check_returns_the_release_and_its_manifest()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, ManifestUrl);
        AddManifest(handler, ManifestUrl);
        var service = MakeService(handler);

        var result = await service.CheckAsync(UpdateChannel.Stable, TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        var update = Assert.IsType<UpdateInfo>(result.Update);
        Assert.Equal("0.3.0", update.Version);
        Assert.Equal("stable", update.Channel);
        Assert.Equal("win64", update.Platform);
        Assert.Equal("SenderNG-0.3.0-win64.zip", update.Manifest.Platforms["win64"].Core.Asset);
        Assert.Equal("SenderNG.Modules.Hpgl.dll",
            update.Manifest.Platforms["win64"].Plugins["hpgl"].Assembly);
        Assert.Equal("https://github.com/Shkolik/SenderNG/releases/download/v0.3.0/SenderNG-0.3.0-win64.zip",
            update.AssetUrls["SenderNG-0.3.0-win64.zip"].AbsoluteUri);
        var request = handler.Requests[0];
        Assert.Equal(Latest, request.Url);
        Assert.StartsWith("SenderNG/0.2.0", request.UserAgent);
        Assert.Contains("application/vnd.github+json", request.Accept);
    }

    [Fact]
    public async Task Installed_release_version_is_up_to_date()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, ManifestUrl);
        AddManifest(handler, ManifestUrl);

        var result = await MakeService(handler, current: "0.3.0").CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Update);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task Weekly_channel_takes_the_newest_published_weekly_or_stable_release()
    {
        var handler = new StubHandler();
        var releases = "[" +
            Release("v0.3.0", "0.3.0", prerelease: false, "2026-12-20T00:00:00Z", ManifestUrl) + "," +
            Release("v0.4.0-20261229", "0.4.0-20261229", prerelease: true, "2026-12-29T00:00:00Z", WeeklyManifestUrl) +
            "]";
        handler.Routes[List] = _ => Json(releases);
        AddManifest(handler, WeeklyManifestUrl, version: "0.4.0-20261229", tag: "v0.4.0-20261229",
            channel: "weekly");

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Weekly,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("0.4.0-20261229", result.Update!.Version);
        Assert.Equal("weekly", result.Update.Channel);
    }

    [Fact]
    public async Task No_stable_release_is_an_up_to_date_result()
    {
        var handler = new StubHandler();
        handler.Routes[Latest] = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Update);
    }

    [Fact]
    public async Task Release_without_a_manifest_fails_with_a_clear_message()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, manifestUrl: null, includeManifest: false);

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("update-manifest.json", result.Error);
    }

    [Fact]
    public async Task Manifest_that_disagrees_with_the_release_tag_fails()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, ManifestUrl);
        AddManifest(handler, ManifestUrl, version: "0.3.1", tag: "v0.3.0");

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("does not match", result.Error);
    }

    [Fact]
    public async Task Manifest_without_the_running_platform_fails()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, ManifestUrl);
        AddManifest(handler, ManifestUrl, platform: "linux-x64");

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("win64", result.Error);
    }

    [Fact]
    public async Task Manifest_core_asset_must_exist_in_the_release()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, ManifestUrl,
            coreAsset: "different.zip");
        AddManifest(handler, ManifestUrl);

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("SenderNG-0.3.0-win64.zip", result.Error);
    }

    [Fact]
    public async Task GitHub_rate_limit_is_reported_without_throwing()
    {
        var handler = new StubHandler();
        handler.Routes[Latest] = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            return response;
        };

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("request limit", result.Error);
    }

    [Fact]
    public async Task Network_failure_is_returned_as_a_failed_check()
    {
        var handler = new StubHandler();
        handler.Routes[Latest] = _ => throw new HttpRequestException("offline");

        var result = await MakeService(handler).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("offline", result.Error);
    }

    [Fact]
    public async Task Cached_release_response_is_revalidated_with_etag()
    {
        var handler = new StubHandler();
        AddRelease(handler, Latest, "v0.3.0", "0.3.0", prerelease: false, ManifestUrl, etag: "\"release-v1\"");
        AddManifest(handler, ManifestUrl);
        var service = MakeService(handler);

        var first = await service.CheckAsync(UpdateChannel.Stable, TestContext.Current.CancellationToken);
        var second = await service.CheckAsync(UpdateChannel.Stable, TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, first.Status);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, second.Status);
        Assert.Null(handler.Requests[0].IfNoneMatch);
        Assert.Equal("release-v1", handler.Requests[^2].IfNoneMatch?.Trim('"'));
    }

    [Fact]
    public async Task Unsupported_platform_fails_without_sending_requests()
    {
        var handler = new StubHandler();

        var result = await MakeService(handler, platform: null).CheckAsync(UpdateChannel.Stable,
            TestContext.Current.CancellationToken);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Empty(handler.Requests);
    }

    private static UpdateService MakeService(
        StubHandler handler, string current = "0.2.0", string? platform = "win64") =>
        new(new HttpClient(handler), current, platform);

    private static void AddRelease(
        StubHandler handler, string route, string tag, string version, bool prerelease,
        string? manifestUrl, bool includeManifest = true, string? coreAsset = null, string? etag = null)
    {
        handler.Routes[route] = _ => Json(
            Release(tag, version, prerelease, "2026-12-20T00:00:00Z", manifestUrl,
                includeManifest, coreAsset), etag);
    }

    private static string Release(
        string tag, string version, bool prerelease, string publishedAt,
        string? manifestUrl, bool includeManifest = true, string? coreAsset = null)
    {
        var assets = new List<object>
        {
            new
            {
                name = coreAsset ?? $"SenderNG-{version}-win64.zip",
                browser_download_url = $"https://github.com/Shkolik/SenderNG/releases/download/{tag}/{coreAsset ?? $"SenderNG-{version}-win64.zip"}"
            }
        };
        if (includeManifest)
        {
            assets.Add(new
            {
                name = UpdateService.AssetName,
                browser_download_url = manifestUrl
            });
        }
        return JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"https://github.com/Shkolik/SenderNG/releases/tag/{tag}",
            body = "Release notes",
            draft = false,
            prerelease,
            created_at = publishedAt,
            published_at = publishedAt,
            assets
        });
    }

    private static void AddManifest(
        StubHandler handler, string url, string version = "0.3.0", string tag = "v0.3.0",
        string channel = "stable", string platform = "win64")
    {
        handler.Routes[url] = _ => Json(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            version,
            tag,
            channel,
            userData = new[] { "global.json", "profiles" },
            platforms = new Dictionary<string, object>
            {
                [platform] = new
                {
                    core = new
                    {
                        asset = $"SenderNG-{version}-{platform}.zip",
                        sha256 = new string('a', 64),
                        size = 100
                    },
                    plugins = new Dictionary<string, object>
                    {
                        ["hpgl"] = new
                        {
                            version,
                            assembly = "SenderNG.Modules.Hpgl.dll",
                            asset = $"SenderNG-plugin-hpgl-{version}-{platform}.zip",
                            sha256 = new string('b', 64),
                            size = 50
                        }
                    }
                }
            }
        }));
    }

    private static HttpResponseMessage Json(string body, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (etag is not null)
            response.Headers.TryAddWithoutValidation("ETag", etag);
        return response;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Routes { get; } =
            new(StringComparer.Ordinal);
        public List<(string Url, string? IfNoneMatch, string UserAgent, string Accept)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var ifNoneMatch = request.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
            Requests.Add((url, ifNoneMatch, request.Headers.UserAgent.ToString(),
                string.Join(",", request.Headers.Accept)));

            if (!Routes.TryGetValue(url, out var route))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            if (ifNoneMatch is not null && request.Headers.IfNoneMatch.Any(e =>
                    string.Equals(e.Tag.Trim('"'), ifNoneMatch.Trim('"'), StringComparison.Ordinal)))
            {
                var cached = route(request);
                if (cached.Headers.ETag is not null)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            return Task.FromResult(route(request));
        }
    }
}
