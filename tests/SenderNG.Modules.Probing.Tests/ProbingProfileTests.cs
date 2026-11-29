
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

using CNC.Core.Services;
using SenderNG.Modules.Probing.Core;
using Xunit;

namespace SenderNG.Modules.Probing.Tests;

public class ProbingProfileTests
{
    [Fact]
    public void Default_profile_matches_ioSender_defaults()
    {
        var p = ProbingProfile.CreateDefault();

        Assert.Equal("<Default>", p.Name);
        Assert.Equal(0d, p.RapidsFeedRate);
        Assert.Equal(100d, p.ProbeFeedRate);
        Assert.Equal(25d, p.LatchFeedRate);
        Assert.Equal(10d, p.ProbeDistance);
        Assert.Equal(0.5d, p.LatchDistance);
        Assert.Equal(2d, p.ProbeDiameter);
        Assert.Equal(5d, p.XYClearance);
        Assert.Equal(5d, p.Offset);
        Assert.Equal(0d, p.ProbeOffsetX);
        Assert.Equal(0d, p.ProbeOffsetY);
        Assert.Equal(3d, p.Depth);
        Assert.Equal(1d, p.TouchPlateHeight);
        Assert.Equal(1d, p.FixtureHeight);
        Assert.False(p.TouchPlateIsXY);
        Assert.False(p.ValidateProbeConnected);
        Assert.True(p.CheckProbeStatus);
        Assert.Equal(string.Empty, p.PreMacroName);
        Assert.Equal(string.Empty, p.PostMacroName);
    }

    [Fact]
    public void Add_creates_profile_from_working_values()
    {
        var profiles = new ProbingProfiles();
        profiles.Profiles.Add(ProbingProfile.CreateDefault());
        var working = ProbingProfile.CreateDefault();
        working.ProbeFeedRate = 250;
        working.ProbeDistance = 20;

        var added = profiles.Add("foam", working);

        Assert.Equal("foam", added.Name);
        Assert.Equal(250d, added.ProbeFeedRate);
        Assert.Equal(20d, added.ProbeDistance);
        Assert.Equal(2, profiles.Profiles.Count);
    }

    [Fact]
    public void Update_copies_working_values_into_existing_profile()
    {
        var profiles = new ProbingProfiles();
        var p = profiles.Add("p", ProbingProfile.CreateDefault());
        var working = ProbingProfile.CreateDefault();
        working.ProbeDiameter = 6d;
        working.TouchPlateIsXY = true;

        profiles.Update(p, working);

        Assert.Equal(6d, p.ProbeDiameter);
        Assert.True(p.TouchPlateIsXY);
    }

    [Fact]
    public void Delete_removes_profile_but_never_the_last_one()
    {
        var profiles = new ProbingProfiles();
        var a = profiles.Add("a", ProbingProfile.CreateDefault());
        var b = profiles.Add("b", ProbingProfile.CreateDefault());

        Assert.True(profiles.Delete(a));
        Assert.Single(profiles.Profiles);

        Assert.False(profiles.Delete(b));
        Assert.Single(profiles.Profiles);
    }

    [Fact]
    public void Renaming_profile_raises_property_changed_for_Name()
    {
        // The profile selector's dropdown binds to Name; renaming in place must
        // notify so the UI updates without reopening the widget.
        var p = ProbingProfile.CreateDefault();
        var notified = new List<string>();
        p.PropertyChanged += (_, e) => notified.Add(e.PropertyName ?? "");

        p.Name = "foam";

        Assert.Equal("foam", p.Name);
        Assert.Contains(nameof(ProbingProfile.Name), notified);
    }

    [Fact]
    public void Setting_same_name_does_not_raise_property_changed()
    {
        var p = ProbingProfile.CreateDefault();
        var notified = new List<string>();
        p.PropertyChanged += (_, e) => notified.Add(e.PropertyName ?? "");

        p.Name = "<Default>"; // unchanged

        Assert.Empty(notified);
    }

    [Fact]
    public void EnsureDefault_seeds_ioSender_default_when_empty()
    {
        var profiles = new ProbingProfiles();
        profiles.EnsureDefault();
        Assert.Single(profiles.Profiles);
        Assert.Equal("<Default>", profiles.Profiles[0].Name);
    }
}

public class ProbingProfileStoreTests : IDisposable
{
    private readonly string _dir;

    public ProbingProfileStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "senderng-profiles-" + Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public void Load_creates_default_when_file_missing()
    {
        var store = new ProbingProfileStore(Path.Combine(_dir, "probing.json"));
        var profiles = store.Load();
        Assert.Single(profiles.Profiles);
        Assert.Equal("<Default>", profiles.Profiles[0].Name);
    }

    [Fact]
    public void Save_then_Load_roundtrips_profiles()
    {
        var store = new ProbingProfileStore(Path.Combine(_dir, "probing.json"));
        var profiles = store.Load();
        profiles.Add("v2", ProbingProfile.CreateDefault());
        profiles.Profiles[1].ProbeFeedRate = 300;
        profiles.Profiles[1].PreMacroName = "Park";
        profiles.Profiles[1].PostMacroName = "Clean";

        Assert.True(store.Save(profiles));

        var reloaded = new ProbingProfileStore(Path.Combine(_dir, "probing.json")).Load();
        Assert.Equal(2, reloaded.Profiles.Count);
        Assert.Equal(300d, reloaded.Profiles[1].ProbeFeedRate);
        Assert.Equal("Park", reloaded.Profiles[1].PreMacroName);
        Assert.Equal("Clean", reloaded.Profiles[1].PostMacroName);
        Assert.Equal(100d, reloaded.Profiles[0].ProbeFeedRate);
    }

    [Fact]
    public void Corrupt_file_falls_back_to_default()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "probing.json"), "not json {{{");
        var store = new ProbingProfileStore(Path.Combine(_dir, "probing.json"));
        var profiles = store.Load();
        Assert.Single(profiles.Profiles);
        Assert.Equal("<Default>", profiles.Profiles[0].Name);
    }

    [Fact]
    public void An_archive_holding_a_companion_written_by_the_real_store_validates_and_restores()
    {
        // End-to-end regression for the companion-validation defect (F1): this store writes
        // profiles/<id>.probing.json as a JSON ARRAY, so a validator that demanded
        // MachineProfile for every profiles/*.json refused the user's OWN backup and, because
        // Apply validates internally, wrote nothing. The companion here is the real writer's
        // output rather than a hand-built fixture - the shape every unit fixture got wrong.
        var source = Path.Combine(_dir, "source");
        GlobalSettingsStore.Save(source, new GlobalSettings());
        ProfilesStore.Save(source, new MachineProfile { Id = "mill", Name = "Mill" });

        var companion = ProfileSettingsPaths.CompanionPath(
            source, "mill", ProbingProfileStore.CompanionSuffix);
        var store = new ProbingProfileStore(companion);
        var profiles = new ProbingProfiles();
        profiles.Add("ferrous", ProbingProfile.CreateDefault());
        Assert.True(store.Save(profiles));

        var written = File.ReadAllText(companion);
        Assert.StartsWith("[", written.TrimStart()); // the array shape that used to be misread

        // Capture -> archive -> read -> validate -> restore into a fresh directory.
        var bundle = AppSettingsBundle.Capture(source, "test", DateTimeOffset.UtcNow);
        var zip = Path.Combine(_dir, "settings.ngsettings.zip");
        bundle.WriteTo(zip, DateTimeOffset.UtcNow);

        var read = AppSettingsBundle.ReadFrom(zip);
        Assert.True(read.Ok, read.Error);
        var validation = AppSettingsBundleValidator.Validate(read.Bundle!);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors));

        var result = AppSettingsRestore.Apply(Path.Combine(_dir, "target"), read.Bundle!);
        Assert.True(result.Ok, string.Join("; ", result.Failed));

        // The companion survives verbatim, and nothing tried to read it as a profile.
        Assert.Equal(written, File.ReadAllText(ProfileSettingsPaths.CompanionPath(
            Path.Combine(_dir, "target"), "mill", ProbingProfileStore.CompanionSuffix)));
    }

    [Fact]
    public void Save_is_refused_and_leaves_the_file_untouched_while_writes_are_blocked()
    {
        var path = Path.Combine(_dir, "probing.json");
        var store = new ProbingProfileStore(path);
        Assert.True(store.Save(store.Load())); // settle the file
        var before = File.ReadAllBytes(path);

        var blocked = new ProbingProfileStore(path, () => true);
        var profiles = blocked.Load();
        profiles.Add("v2", ProbingProfile.CreateDefault());

        Assert.False(blocked.Save(profiles));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Save_writes_normally_when_the_predicate_reports_no_block()
    {
        var path = Path.Combine(_dir, "probing.json");
        var store = new ProbingProfileStore(path, () => false);
        var profiles = store.Load();
        profiles.Add("v2", ProbingProfile.CreateDefault());

        Assert.True(store.Save(profiles));

        Assert.Equal(2, new ProbingProfileStore(path).Load().Profiles.Count);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
