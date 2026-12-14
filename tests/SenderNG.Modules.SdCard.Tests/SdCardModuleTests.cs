/*
 * SdCardModuleTests.cs - module contract, settings leaf and shipped locale keys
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

using System.Text.Json;
using SenderNG.Core.Modules;

namespace SenderNG.Modules.SdCard.Tests;

public class SdCardModuleTests
{
    [Fact]
    public void Module_identity_and_placement_match_the_contract()
    {
        var module = new SdCardModule();

        Assert.Equal("sdcard", module.Id);
        Assert.Equal(PanelHint.Flyout, module.Panel);
        Assert.False(module.IsVisibleByDefault); // opt-in: install, then enable in App Settings
        Assert.True(module.CanHide);
        Assert.Equal(52, module.Order);
        Assert.Empty(module.HotKeys);
    }

    [Fact]
    public void Plugin_metadata_is_declared()
    {
        var module = new SdCardModule();

        Assert.False(string.IsNullOrWhiteSpace(module.Version));
        Assert.False(string.IsNullOrWhiteSpace(module.Author));
        Assert.Equal("BSD-3-Clause", module.License);
    }

    [Fact]
    public void Settings_are_profile_scoped_and_expose_the_show_all_toggle()
    {
        var module = new SdCardModule();

        Assert.Equal(SettingsScope.Profile, module.Scope);
        var field = Assert.Single(module.GetBoolSettingFields());
        Assert.Equal("module.sdcard.showAll", field.Key);
        Assert.False(field.Get()); // default: the firmware's CNC whitelist
    }

    [Fact]
    public void The_shipped_catalog_carries_every_key_the_view_model_uses()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Locale", "en.json");
        Assert.True(File.Exists(path), $"missing catalog: {path}");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var strings = document.RootElement.GetProperty("strings");
        var keys = strings.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);

        string[] required =
        [
            "module.sdcard.name",
            "module.sdcard.description",
            "module.sdcard.showAll",
            "module.sdcard.refresh",
            "module.sdcard.download",
            "module.sdcard.downloadToRun",
            "module.sdcard.delete",
            "module.sdcard.deletePrompt",
            "module.sdcard.loadedToRun",
            "module.sdcard.notSupported",
            "module.sdcard.busy",
            "module.sdcard.err.unavailable",
        ];

        Assert.All(required, key => Assert.Contains(key, keys));
    }

    [Fact]
    public void Every_key_used_in_the_module_sources_exists_in_english()
    {
        var keys = ReadKeys(Path.Combine(AppContext.BaseDirectory, "Locale", "en.json"));
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SenderNG.sln")))
            root = root.Parent;
        Assert.NotNull(root);

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(
                     Path.Combine(root!.FullName, "src", "SenderNG.Modules.SdCard"), "*.cs",
                     SearchOption.AllDirectories))
        {
            foreach (System.Text.RegularExpressions.Match match in
                     System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file),
                         "\"(module\\.sdcard\\.[A-Za-z0-9_.]+)\""))
                used.Add(match.Groups[1].Value);
        }

        Assert.NotEmpty(used);
        var missing = used.Where(key => !keys.Contains(key)).OrderBy(key => key).ToArray();
        Assert.True(missing.Length == 0,
            "keys used in code but missing from en.json: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_shipped_locale_has_the_same_keys_as_english()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Locale");
        var english = ReadKeys(Path.Combine(directory, "en.json"));
        var files = Directory.GetFiles(directory, "*.json")
            .Where(file => !string.Equals(Path.GetFileName(file), "en.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => file)
            .ToArray();

        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var keys = ReadKeys(file);
            var missing = english.Except(keys, StringComparer.Ordinal).ToArray();
            var extra = keys.Except(english, StringComparer.Ordinal).ToArray();
            Assert.True(missing.Length == 0 && extra.Length == 0,
                $"{Path.GetFileName(file)} diverges from en.json (missing: {string.Join(", ", missing)}; extra: {string.Join(", ", extra)})");
        }
    }

    private static HashSet<string> ReadKeys(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("strings").EnumerateObject()
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
    }
}
