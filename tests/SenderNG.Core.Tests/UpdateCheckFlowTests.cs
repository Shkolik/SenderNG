/*
 * UpdateCheckFlowTests.cs - manual update command and result dialog model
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

using CNC.Core.Abstractions;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Updates;
using SenderNG.Services.Updates;
using SenderNG.ViewModels;
using Xunit;

namespace SenderNG.Core.Tests;

public class UpdateCheckFlowTests
{
    [Fact]
    public async Task Manual_check_passes_the_selected_channel_and_shows_the_result_dialog()
    {
        var handler = new StubUpdateService { Result = UpdateCheckResult.UpToDate() };
        var dialogs = new StubDialogs();
        using var vm = Build(handler, dialogs, enabled: true);
        vm.SettingsService.Global.UpdateChannel = "weekly";
        vm.SettingsService.SaveGlobal(vm.SettingsService.Global);

        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));
        await vm.CheckForUpdatesAsync();

        Assert.Equal(UpdateChannel.Weekly, Assert.Single(handler.Channels));
        Assert.NotNull(vm.LastUpdateCheck);
        Assert.False(vm.LastUpdateCheck!.HasUpdate);
        Assert.Same(vm.LastUpdateCheck, Assert.Single(dialogs.ViewModels));
        Assert.Equal("Check for updates", Assert.Single(dialogs.Titles));
    }

    [Fact]
    public async Task Disabled_updates_make_the_manual_command_unavailable_and_skip_requests()
    {
        var handler = new StubUpdateService { Result = UpdateCheckResult.UpToDate() };
        var dialogs = new StubDialogs();
        using var vm = Build(handler, dialogs, enabled: false);

        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        await vm.CheckForUpdatesAsync();

        Assert.Empty(handler.Channels);
        Assert.Empty(dialogs.ViewModels);
        Assert.Null(vm.LastUpdateCheck);
    }

    [Fact]
    public void Disabling_updates_live_disables_the_help_command()
    {
        var handler = new StubUpdateService { Result = UpdateCheckResult.UpToDate() };
        using var vm = Build(handler, new StubDialogs(), enabled: true);
        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));

        vm.SettingsService.Global.UpdatesEnabled = false;
        vm.SettingsService.SaveGlobal(vm.SettingsService.Global);

        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
    }

    [Fact]
    public void Available_result_offers_the_release_page()
    {
        var update = new UpdateInfo(
            "0.4.0",
            "v0.4.0",
            "stable",
            new Uri("https://github.com/Shkolik/SenderNG/releases/tag/v0.4.0"),
            DateTimeOffset.Parse("2026-12-29T00:00:00Z"),
            string.Empty,
            new UpdateManifestData(),
            "win64",
            new Dictionary<string, Uri>());
        var result = UpdateCheckResult.Available(update);

        var vm = new UpdateCheckViewModel(result, "0.3.0");

        Assert.True(vm.HasUpdate);
        Assert.True(vm.HasReleasePage);
        Assert.Contains("0.4.0", vm.Headline);
        Assert.Equal(update.ReleasePage.AbsoluteUri, vm.ReleaseUrl);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void Failed_result_shows_the_failure_detail()
    {
        var vm = new UpdateCheckViewModel(UpdateCheckResult.Failed("rate limit"), "0.3.0");

        Assert.False(vm.HasUpdate);
        Assert.True(vm.HasError);
        Assert.False(vm.HasReleasePage);
        Assert.Equal("rate limit", vm.Detail);
        Assert.True(vm.HasDetail);
    }

    private static MainViewModel Build(IUpdateService updates, IDialogService dialogs, bool enabled)
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-update-flow-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(dir);
        settings.Global.UpdatesEnabled = enabled;
        settings.SaveGlobal(settings.Global);
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        var provider = services.BuildServiceProvider();
        return new MainViewModel(
            new DemoGrblService(settings.Load()),
            settings,
            provider,
            dialogs: dialogs,
            updates: updates);
    }

    private sealed class StubUpdateService : IUpdateService
    {
        public UpdateCheckResult Result { get; set; } = UpdateCheckResult.UpToDate();
        public List<UpdateChannel> Channels { get; } = [];

        public Task<UpdateCheckResult> CheckAsync(UpdateChannel channel, CancellationToken ct = default)
        {
            Channels.Add(channel);
            return Task.FromResult(Result);
        }
    }

    private sealed class StubDialogs : IDialogService
    {
        public List<object> ViewModels { get; } = [];
        public List<string> Titles { get; } = [];

        public Task<bool?> ShowDialogAsync(string title, object viewModel,
            (double Width, double Height)? preferredSize = null,
            (double Width, double Height)? minSize = null)
        {
            Titles.Add(title);
            ViewModels.Add(viewModel);
            return Task.FromResult<bool?>(true);
        }
    }
}
