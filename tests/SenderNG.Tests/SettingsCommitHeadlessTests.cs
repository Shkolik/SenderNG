/*
 * SettingsCommitHeadlessTests.cs - settings TextBoxes commit on lost focus or Enter, not per keystroke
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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Localization;
using SenderNG.Modules.Plotter.GL.Settings;
using SenderNG.Modules.Plotter.Settings;
using SenderNG.Modules.Plugins;
using SenderNG.Modules.Shared;
using SenderNG.Services;
using Xunit;

namespace SenderNG.Tests;

public class SettingsCommitHeadlessTests
{
    private static SettingsService MakeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-commit-hl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new SettingsService(dir);
    }

    /// <summary>Run queued dispatcher jobs and yield so the headless
    /// SynchronizationContext runs a pending layout/render.</summary>
    private static async Task Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(16);
        await Task.Yield();
    }

    /// <summary>Blur = focus any other focusable control (or the window). Focus
    /// on another control raises LostFocus on the TextBox.</summary>
    private static void Blur(Window window, Control box)
    {
        var target = window.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c is { Focusable: true, IsVisible: true, IsEnabled: true }
                && !ReferenceEquals(c, box));
        (target ?? window).Focus();
    }

    private static void RaiseEnter(TextBox box) => box.RaiseEvent(new KeyEventArgs
    {
        RoutedEvent = InputElement.KeyDownEvent,
        Key = Key.Enter,
    });

    [AvaloniaFact]
    public async Task Jog_distance_typing_reaches_the_vm_only_after_a_commit()
    {
        var settings = MakeSettings();
        var vm = new JogViewModel(
            new DemoGrblService(new MachineProfile(), localization: HeadlessTestCatalog.Locale),
            settings);
        var view = new JogSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var saves = 0;
        settings.Changed += () => saves++;

        // Distance1's box is the view's first TextBox (JogSettingsView.axaml:69).
        var box = window.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        var before = vm.Config.Distance1;
        box.Text = "4321";
        await Pump();
        Assert.Equal(0, saves);            // RED today: PropertyChanged pushes per keystroke
        Assert.Equal(before, vm.Config.Distance1);

        Blur(window, box);
        await Pump();
        Assert.Equal(1, saves);
        Assert.Equal(4321d, vm.Config.Distance1);
    }

    [AvaloniaFact]
    public async Task Jog_distance_enter_commits_while_the_box_keeps_focus()
    {
        var settings = MakeSettings();
        var vm = new JogViewModel(
            new DemoGrblService(new MachineProfile(), localization: HeadlessTestCatalog.Locale),
            settings);
        var view = new JogSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var saves = 0;
        settings.Changed += () => saves++;

        var box = window.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        box.Text = "555";
        await Pump();
        Assert.Equal(0, saves);

        RaiseEnter(box);
        await Pump();
        Assert.Equal(1, saves);
        Assert.Equal(555d, vm.Config.Distance1);
        Assert.Same(box, window.FocusManager?.GetFocusedElement());
    }

    [AvaloniaFact]
    public async Task Jog_garbage_text_never_reaches_the_vm_and_saves_nothing()
    {
        var settings = MakeSettings();
        var vm = new JogViewModel(
            new DemoGrblService(new MachineProfile(), localization: HeadlessTestCatalog.Locale),
            settings);
        var view = new JogSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var saves = 0;
        settings.Changed += () => saves++;

        var box = window.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        var before = vm.Config.Distance1;
        box.Text = "abc";
        await Pump();
        Blur(window, box);
        await Pump();

        Assert.Equal(0, saves);            // NumericText returned DoNothing: no setter, no write
        Assert.Equal(before, vm.Config.Distance1);
    }

    [AvaloniaFact]
    public async Task Macro_name_typing_reaches_the_vm_only_after_a_commit()
    {
        var settings = MakeSettings();
        var vm = new MacroViewModel(settings,
            new DemoGrblService(new MachineProfile(), localization: HeadlessTestCatalog.Locale));
        vm.AddMacroCommand.Execute(null); // AddMacro sets SelectedMacro (MacroViewModel.cs:180)
        var view = new MacroView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var saves = 0;
        settings.Changed += () => saves++;

        // The Name box precedes the Code box (MacroView.axaml:53 < :57).
        var box = window.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        box.Text = "Renamed";
        await Pump();
        Assert.Equal(0, saves);
        Assert.Equal("Macro 1", vm.SelectedMacro!.Name);

        Blur(window, box);
        await Pump();
        Assert.Equal(1, saves);
        Assert.Equal("Renamed", vm.SelectedMacro!.Name);
    }

    [AvaloniaFact]
    public async Task Converter_settings_ZHome_reaches_the_vm_only_after_a_commit()
    {
        var settings = MakeSettings();
        var services = new ServiceCollection()
            .AddSingleton(settings)
            .BuildServiceProvider();
        var vm = new ConverterSettingsViewModel(services, "test-module", "Test");
        var view = new ConverterSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var saves = 0;
        settings.Changed += () => saves++;

        var box = window.GetVisualDescendants().OfType<TextBox>().First(); // ZHome (:56)
        box.Focus();
        var before = vm.ZHome;
        box.Text = "4321";
        await Pump();
        Assert.Equal(0, saves);
        Assert.Equal(before, vm.ZHome);

        Blur(window, box);
        await Pump();
        Assert.Equal(1, saves);
        Assert.Equal(4321d, vm.ZHome);
    }

    [AvaloniaFact]
    public async Task Converter_settings_render_a_unit_after_each_dimensioned_input()
    {
        // The App Settings leaf used to show bare numbers: "Z home 25" said nothing about
        // what 25 was. Every length/rate field now carries its unit after the box, while the
        // dimensionless scale factors stay bare.
        var settings = MakeSettings();
        var services = new ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton(HeadlessTestCatalog.Locale)
            .BuildServiceProvider();
        var vm = new ConverterSettingsViewModel(services, "test-module", "Test");
        var view = new ConverterSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var texts = window.GetVisualDescendants().OfType<TextBlock>()
            .Select(t => t.Text ?? string.Empty).ToList();

        // Four Z heights plus the tool diameter are lengths…
        Assert.Equal(5, texts.Count(t => t == "mm"));
        // …the spindle speed is an rpm…
        Assert.Single(texts, t => t == "rpm");
        // …and feed and plunge are rates.
        Assert.Equal(2, texts.Count(t => t == "mm/min"));
    }

    [AvaloniaFact]
    public async Task Jog_settings_inputs_use_the_shared_field_typography()
    {
        // The six step/speed boxes were the only 10px inputs in App Settings, visibly
        // smaller than the 11px fields everywhere else; they must match the card.
        var settings = MakeSettings();
        var vm = new JogViewModel(
            new DemoGrblService(new MachineProfile(), localization: HeadlessTestCatalog.Locale),
            settings);
        var view = new JogSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var boxes = window.GetVisualDescendants().OfType<TextBox>().ToList();
        Assert.Equal(6, boxes.Count);
        Assert.All(boxes, b => Assert.Equal(11d, b.FontSize));
        Assert.All(boxes, b => Assert.Equal(24d, b.Height));
    }

    [AvaloniaFact]
    public async Task Closing_flushes_a_focused_boxes_pending_text_into_the_source()
    {
        var settings = MakeSettings();
        var vm = new JogViewModel(
            new DemoGrblService(new MachineProfile(), localization: HeadlessTestCatalog.Locale),
            settings);
        var view = new JogSettingsView { DataContext = vm };
        var window = new Window { Content = view };
        window.Show();
        await Pump();

        var saves = 0;
        settings.Changed += () => saves++;

        var box = window.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        box.Text = "999";
        await Pump();
        Assert.Equal(0, saves);

        BindingCommit.CommitFocused(window); // what Window.Closing invokes at both sites
        await Pump();
        Assert.Equal(1, saves);
        Assert.Equal(999d, vm.Config.Distance1);
    }
}
