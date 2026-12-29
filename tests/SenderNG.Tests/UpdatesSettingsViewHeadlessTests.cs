/*
 * UpdatesSettingsViewHeadlessTests.cs - Updates settings leaf rendering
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

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CNC.Core.Services;
using CNC.Core.ViewModels;
using SenderNG.Core.Modules;
using SenderNG.Modules.Fixed;
using Xunit;

namespace SenderNG.Tests;

[Collection("LocalizationState")]
public class UpdatesSettingsViewHeadlessTests
{
    [AvaloniaFact]
    public async Task Updates_leaf_shows_exactly_the_three_settings_and_disables_dependents()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-updates-ui-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(dir);
        var vm = new AppSettingsViewModel(settings, Array.Empty<IModule>());
        var leaf = ((AppSettingsGroupItem)vm.Groups[0]).Children.OfType<UpdatesSettingsLeaf>().Single();
        Assert.Equal(2, leaf.ChannelOptions.Count);
        vm.SelectedNode = leaf;

        var view = new AppSettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 560, Content = view };
        window.Show();
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Yield();
        }

        var checks = window.GetVisualDescendants().OfType<CheckBox>().ToList();
        Assert.Equal(2, checks.Count);
        Assert.Contains(checks, c => Equals(c.Content, "Enable updates"));
        var startup = checks.Single(c => Equals(c.Content, "Check for updates on startup"));
        var combo = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>());
        Assert.Equal(2, combo.ItemCount);
        Assert.True(startup.IsEnabled);
        Assert.True(combo.IsEnabled);

        leaf.UpdatesEnabled = false;
        Dispatcher.UIThread.RunJobs();

        Assert.False(startup.IsEnabled);
        Assert.False(combo.IsEnabled);
        Assert.True(checks.Single(c => Equals(c.Content, "Enable updates")).IsEnabled);

        window.Close();
        vm.Dispose();
    }
}
