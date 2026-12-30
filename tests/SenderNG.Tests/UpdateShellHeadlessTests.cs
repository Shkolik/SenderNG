/*
 * UpdateShellHeadlessTests.cs - top-right update availability button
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
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Localization;
using SenderNG.Core.Updates;
using SenderNG.Services.Updates;
using SenderNG.ViewModels;
using Xunit;

namespace SenderNG.Tests;

[Collection("LocalizationState")]
public class UpdateShellHeadlessTests
{
    [AvaloniaFact]
    public async Task Startup_offer_renders_at_the_top_right_on_the_menu_row()
    {
        var previous = LocalizationService.Current;
        MainWindow? window = null;
        MainViewModel? vm = null;
        try
        {
            LocalizationService.Current = LocalizationService.LoadFromDirectory(
                Path.Combine(AppContext.BaseDirectory, "Locale"));
            var dir = Path.Combine(Path.GetTempPath(), "senderng-update-shell-" + Guid.NewGuid().ToString("N"));
            var settings = new SettingsService(dir);
            settings.Global.CheckForUpdatesOnStartup = true;
            settings.SaveGlobal(settings.Global);
            var services = new ServiceCollection();
            services.AddSingleton(settings);
            var provider = services.BuildServiceProvider();
            vm = new MainViewModel(
                new DemoGrblService(settings.Load()),
                settings,
                provider,
                updates: new StubUpdateService());
            await vm.CheckForUpdatesOnStartupAsync();
            window = new MainWindow { DataContext = vm };
            window.Show();
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(16);
                await Task.Yield();
            }

            var button = window.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Update available!"));
            var menu = window.GetVisualDescendants().OfType<Menu>().First();
            var buttonTop = button.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            var buttonCenter = button.TranslatePoint(
                new Point(0, button.Bounds.Height / 2), window)!.Value.Y;
            var buttonRight = button.TranslatePoint(
                new Point(button.Bounds.Width, 0), window)!.Value.X;
            var menuCenter = menu.TranslatePoint(new Point(0, menu.Bounds.Height / 2), window)!.Value.Y;

            Assert.InRange(Math.Abs(buttonCenter - menuCenter), 0, 4);
            Assert.True(buttonTop < 40);
            Assert.True(buttonRight > window.Bounds.Width - 20);
            Assert.Same(vm.InstallAvailableUpdateCommand, button.Command);
            Assert.Equal(FontWeight.SemiBold, button.FontWeight);
        }
        finally
        {
            window?.Close();
            vm?.Dispose();
            LocalizationService.Current = previous;
        }
    }

    [AvaloniaFact]
    public async Task Manual_check_dialog_exposes_the_install_action()
    {
        var previous = LocalizationService.Current;
        Window? window = null;
        try
        {
            LocalizationService.Current = LocalizationService.LoadFromDirectory(
                Path.Combine(AppContext.BaseDirectory, "Locale"));
            var installed = false;
            var info = new UpdateInfo(
                "0.4.0", "v0.4.0", "stable",
                new Uri("https://github.com/Shkolik/SenderNG/releases/tag/v0.4.0"),
                DateTimeOffset.Parse("2026-12-29T00:00:00Z"), string.Empty,
                new UpdateManifestData(), "win64", new Dictionary<string, Uri>());
            var vm = new UpdateCheckViewModel(UpdateCheckResult.Available(info), "0.3.0",
                _ => installed = true);
            window = new Window
            {
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = new SenderNG.Views.UpdateCheckView { DataContext = vm }
            };
            window.Show();
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(16);
                await Task.Yield();
            }

            var install = window.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Download and install"));
            Assert.Same(vm.InstallCmd, install.Command);
            Assert.True(window.Bounds.Width >= 280, $"dialog width was {window.Bounds.Width}");
            Assert.True(window.Bounds.Height >= 100, $"dialog height was {window.Bounds.Height}");
            var installRight = install.TranslatePoint(
                new Point(install.Bounds.Width, 0), window)!.Value.X;
            var installBottom = install.TranslatePoint(
                new Point(0, install.Bounds.Height), window)!.Value.Y;
            Assert.True(installRight <= window.Bounds.Width - 11,
                $"install button reached x={installRight} in width {window.Bounds.Width}");
            var bottomMargin = window.Bounds.Height - installBottom;
            Assert.InRange(bottomMargin, 11, 13);
            install.Command!.Execute(install.CommandParameter);

            Assert.True(installed);
        }
        finally
        {
            window?.Close();
            LocalizationService.Current = previous;
        }
    }

    private sealed class StubUpdateService : IUpdateService
    {
        public Task<UpdateCheckResult> CheckAsync(UpdateChannel channel, CancellationToken ct = default) =>
            Task.FromResult(UpdateCheckResult.Available(new UpdateInfo(
                "0.4.0",
                "v0.4.0",
                "stable",
                new Uri("https://github.com/Shkolik/SenderNG/releases/tag/v0.4.0"),
                DateTimeOffset.Parse("2026-12-29T00:00:00Z"),
                string.Empty,
                new UpdateManifestData(),
                "win64",
                new Dictionary<string, Uri>())));
    }
}
