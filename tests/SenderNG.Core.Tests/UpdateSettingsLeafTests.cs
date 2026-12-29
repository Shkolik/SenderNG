/*
 * UpdateSettingsLeafTests.cs - global update settings persistence tests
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

using CNC.Core.Services;
using CNC.Core.ViewModels;
using SenderNG.Core.Modules;
using SenderNG.Core.Updates;
using Xunit;

namespace SenderNG.Core.Tests;

public class UpdateSettingsLeafTests
{
    [Fact]
    public void Defaults_are_enabled_stable_and_no_startup_check()
    {
        var (service, _) = MakeSettings();
        var leaf = LeafOf(new AppSettingsViewModel(service, Array.Empty<IModule>()));

        Assert.True(leaf.UpdatesEnabled);
        Assert.True(leaf.CanConfigure);
        Assert.Equal(UpdateChannel.Stable, leaf.SelectedChannel!.Value);
        Assert.False(leaf.CheckOnStartup);
    }

    [Fact]
    public void All_three_settings_persist_as_global_settings()
    {
        var (service, dir) = MakeSettings();
        var leaf = LeafOf(new AppSettingsViewModel(service, Array.Empty<IModule>()));

        leaf.SelectedChannel = leaf.ChannelOptions.Single(o => o.Value == UpdateChannel.Weekly);
        leaf.CheckOnStartup = true;
        leaf.UpdatesEnabled = false;

        var reloaded = new SettingsService(dir).Global;
        Assert.False(reloaded.UpdatesEnabled);
        Assert.Equal("weekly", reloaded.UpdateChannel);
        Assert.True(reloaded.CheckForUpdatesOnStartup);
        Assert.False(leaf.CanConfigure);
    }

    [Fact]
    public void Unknown_stored_channel_falls_back_to_stable()
    {
        var (service, _) = MakeSettings();
        service.Global.UpdateChannel = "nightly";
        var leaf = LeafOf(new AppSettingsViewModel(service, Array.Empty<IModule>()));

        Assert.Equal(UpdateChannel.Stable, leaf.SelectedChannel!.Value);
    }

    [Fact]
    public void Null_channel_selection_is_ignored()
    {
        var (service, _) = MakeSettings();
        var leaf = LeafOf(new AppSettingsViewModel(service, Array.Empty<IModule>()));
        leaf.SelectedChannel = leaf.ChannelOptions.Single(o => o.Value == UpdateChannel.Weekly);

        leaf.SelectedChannel = null;

        Assert.Equal(UpdateChannel.Weekly, leaf.SelectedChannel!.Value);
        Assert.Equal("weekly", service.Global.UpdateChannel);
    }

    private static (SettingsService Service, string Dir) MakeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-updates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return (new SettingsService(dir), dir);
    }

    private static UpdatesSettingsLeaf LeafOf(AppSettingsViewModel vm) =>
        ((AppSettingsGroupItem)vm.Groups[0]).Children.OfType<UpdatesSettingsLeaf>().Single();
}
