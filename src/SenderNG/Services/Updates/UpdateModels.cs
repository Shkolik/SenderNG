/*
 * UpdateModels.cs - update discovery models shared by the client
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

using SenderNG.Core.Updates;

namespace SenderNG.Services.Updates;

public interface IUpdateService
{
    Task<UpdateCheckResult> CheckAsync(UpdateChannel channel, CancellationToken ct = default);
}

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateInfo? Update, string? Error)
{
    public static UpdateCheckResult UpToDate() => new(UpdateCheckStatus.UpToDate, null, null);

    public static UpdateCheckResult Available(UpdateInfo update) =>
        new(UpdateCheckStatus.UpdateAvailable, update, null);

    public static UpdateCheckResult Failed(string error) =>
        new(UpdateCheckStatus.Failed, null, error);
}

public sealed record UpdateInfo(
    string Version,
    string Tag,
    string Channel,
    Uri ReleasePage,
    DateTimeOffset PublishedAt,
    string ReleaseNotes,
    UpdateManifestData Manifest,
    string Platform,
    IReadOnlyDictionary<string, Uri> AssetUrls);

public sealed class UpdateManifestData
{
    public int SchemaVersion { get; init; } = 1;
    public string Version { get; init; } = string.Empty;
    public string Tag { get; init; } = string.Empty;
    public string Channel { get; init; } = string.Empty;
    public IReadOnlyList<string> UserData { get; init; } = [];
    public Dictionary<string, UpdateManifestPlatform> Platforms { get; init; } =
        new(StringComparer.Ordinal);
}

public sealed class UpdateManifestPlatform
{
    public UpdateManifestArtifact Core { get; init; } = null!;
    public Dictionary<string, UpdateManifestPlugin> Plugins { get; init; } =
        new(StringComparer.Ordinal);
}

public sealed record UpdateManifestArtifact(string Asset, string Sha256, long Size);

public sealed record UpdateManifestPlugin(
    string Version,
    string Assembly,
    string Asset,
    string Sha256,
    long Size);
