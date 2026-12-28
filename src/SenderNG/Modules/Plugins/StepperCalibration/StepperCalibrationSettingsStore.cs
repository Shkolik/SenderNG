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

using System.Text.Json;
using CNC.Core.Services;

namespace SenderNG.Modules.Plugins;

/// <summary>Persisted wizard settings (profile scope): the default move distance and
/// feed rate. Steps/mm and backlash live on the controller; no local copy.</summary>
public sealed class StepperCalibrationSettings
{
    public const double DefaultDistance = 100d;
    public const double DefaultFeedRate = 500d;

    /// <summary>Signed default move distance (mm); the sign picks the move direction.</summary>
    public double Distance { get; set; } = DefaultDistance;

    /// <summary>Calibration move feed rate (mm/min), sent as the G1 F word.</summary>
    public double FeedRate { get; set; } = DefaultFeedRate;
}

/// <summary>Reads/writes the <c>stepper-calibration</c> section of a profile's
/// <c>ModuleSettings</c>. Tolerates both the in-memory dictionary and the JsonElement
/// shape produced by a profile save/load round-trip (JogConfigStore precedent).</summary>
public static class StepperCalibrationSettingsStore
{
    private const string SectionKey = "stepper-calibration";
    private const string DistanceKey = "Distance";
    private const string FeedRateKey = "FeedRate";

    public static StepperCalibrationSettings Load(MachineProfile profile)
    {
        var settings = new StepperCalibrationSettings();
        if (profile.ModuleSettings.TryGetValue(SectionKey, out var raw) &&
            AsObject(raw) is { } section)
        {
            // The sign is meaningful (it picks the move direction), so a negative
            // saved distance is valid; zero is not.
            if (ReadDouble(section, DistanceKey) is { } distance &&
                double.IsFinite(distance) && distance != 0)
                settings.Distance = distance;
            if (ReadDouble(section, FeedRateKey) is { } feedRate &&
                double.IsFinite(feedRate) && feedRate > 0)
                settings.FeedRate = feedRate;
        }
        return settings;
    }

    public static void Save(MachineProfile profile, StepperCalibrationSettings settings)
    {
        var section = profile.ModuleSettings.TryGetValue(SectionKey, out var raw) &&
                      AsObject(raw) is { } existing
            ? existing
            : [];
        section[DistanceKey] = settings.Distance;
        section[FeedRateKey] = settings.FeedRate;
        profile.ModuleSettings[SectionKey] = section;
    }

    private static Dictionary<string, object?>? AsObject(object? value) => value switch
    {
        Dictionary<string, object> typed => typed.ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
        JsonElement { ValueKind: JsonValueKind.Object } el => el.EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value),
        _ => null,
    };

    private static double? ReadDouble(IReadOnlyDictionary<string, object?> section, string key) =>
        section.TryGetValue(key, out var value)
            ? value switch
            {
                double d => d,
                int i => i,
                long l => l,
                JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetDouble(out var d) => d,
                _ => null,
            }
            : null;
}
