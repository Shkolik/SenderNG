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
        Assert.Contains("SenderNG", vm.LastUpdateCheck.Headline);
        Assert.Contains("is up to date", vm.LastUpdateCheck.Headline);
        Assert.False(vm.LastUpdateCheck.HasDetail);
        Assert.Same(vm.LastUpdateCheck, Assert.Single(dialogs.ViewModels));
        Assert.Equal("Check for updates", Assert.Single(dialogs.Titles));
        Assert.Equal((460d, 180d), Assert.Single(dialogs.PreferredSizes));
        Assert.Equal((420d, 150d), Assert.Single(dialogs.MinSizes));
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
        Assert.False(vm.CanInstall);
    }

    [Fact]
    public void Failed_result_hides_technical_details()
    {
        var vm = new UpdateCheckViewModel(UpdateCheckResult.Failed("rate limit"), "0.3.0");

        Assert.False(vm.HasUpdate);
        Assert.True(vm.HasError);
        Assert.False(vm.HasReleasePage);
        Assert.Equal("No updates found", vm.Headline);
        Assert.DoesNotContain("rate limit", vm.Headline);
        Assert.Equal(string.Empty, vm.Detail);
        Assert.False(vm.HasDetail);
    }

    [Fact]
    public void Available_result_invokes_install_then_closes_the_dialog()
    {
        var update = AvailableUpdate();
        var vm = new UpdateCheckViewModel(UpdateCheckResult.Available(update), "0.3.0",
            requested =>
            {
                Assert.Same(update, requested);
            });
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        Assert.True(vm.CanInstall);
        Assert.True(vm.InstallCmd.CanExecute(null));
        vm.InstallCmd.Execute(null);

        Assert.True(closed);
    }

    [Fact]
    public async Task Startup_check_shows_the_update_button_without_opening_a_dialog()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Available(AvailableUpdate()) };
        var dialogs = new StubDialogs();
        var installer = new StubInstaller();
        using var vm = Build(updates, dialogs, enabled: true, checkOnStartup: true, installer: installer);

        await vm.CheckForUpdatesOnStartupAsync();

        Assert.True(vm.IsUpdateButtonVisible);
        Assert.Equal("Update available", vm.UpdateButtonText);
        Assert.Contains("0.4.0", vm.UpdateButtonToolTip);
        Assert.True(vm.InstallAvailableUpdateCommand.CanExecute(null));
        Assert.Empty(dialogs.ViewModels);
        Assert.Equal(UpdateChannel.Stable, Assert.Single(updates.Channels));
    }

    [Fact]
    public async Task Startup_check_is_silent_when_disabled_or_no_update_exists()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Available(AvailableUpdate()) };
        using (var vm = Build(updates, new StubDialogs(), enabled: true, checkOnStartup: false))
        {
            await vm.CheckForUpdatesOnStartupAsync();
            Assert.Empty(updates.Channels);
            Assert.False(vm.IsUpdateButtonVisible);
        }

        updates = new StubUpdateService { Result = UpdateCheckResult.UpToDate() };
        using (var vm = Build(updates, new StubDialogs(), enabled: true, checkOnStartup: true))
        {
            await vm.CheckForUpdatesOnStartupAsync();
            Assert.Single(updates.Channels);
            Assert.False(vm.IsUpdateButtonVisible);
        }
    }

    [Fact]
    public async Task Startup_button_installs_the_offer_and_closes_for_the_handoff()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Available(AvailableUpdate()) };
        var installer = new StubInstaller();
        var shutDown = false;
        using var vm = Build(updates, new StubDialogs(), enabled: true, checkOnStartup: true,
            installer: installer, shutdown: () => shutDown = true);
        await vm.CheckForUpdatesOnStartupAsync();

        await vm.InstallUpdateAsync(vm.StartupUpdate);

        Assert.True(shutDown);
        Assert.Equal("0.4.0", installer.Prepared!.Version);
        Assert.Equal(1, installer.StartCount);
        Assert.True(installer.WaitingProcessId > 0);
        Assert.False(vm.IsUpdateButtonVisible);
    }

    [Fact]
    public async Task Manual_check_install_action_uses_the_same_handoff()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Available(AvailableUpdate()) };
        var dialogs = new StubDialogs();
        var installer = new StubInstaller();
        var shutDown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = Build(updates, dialogs, enabled: true, installer: installer,
            shutdown: () => shutDown.TrySetResult());
        await vm.CheckForUpdatesAsync();
        var check = Assert.IsType<UpdateCheckViewModel>(Assert.Single(dialogs.ViewModels));

        check.InstallCmd.Execute(null);
        await shutDown.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, installer.StartCount);
        Assert.False(vm.IsUpdateButtonVisible);
    }

    [Fact]
    public async Task Install_failure_keeps_the_offer_and_reports_the_error()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Available(AvailableUpdate()) };
        var installer = new StubInstaller { Failure = new IOException("disk full") };
        var log = new StubLog();
        var shutDown = false;
        using var vm = Build(updates, new StubDialogs(), enabled: true, checkOnStartup: true,
            installer: installer, shutdown: () => shutDown = true, updateLog: log);
        await vm.CheckForUpdatesOnStartupAsync();

        await vm.InstallUpdateAsync(vm.StartupUpdate);

        Assert.False(shutDown);
        Assert.Equal(0, installer.StartCount);
        Assert.True(vm.IsUpdateButtonVisible);
        Assert.True(vm.InstallAvailableUpdateCommand.CanExecute(null));
        Assert.DoesNotContain("disk full", vm.Status);
        Assert.Equal("Could not install the update.", vm.Status);
        Assert.Contains("disk full", Assert.Single(log.Messages));
    }

    [Fact]
    public async Task Manual_check_failure_is_generic_and_logged()
    {
        const string technical = "Release v0.3.0 does not include update-manifest.json.";
        var updates = new StubUpdateService { Result = UpdateCheckResult.Failed(technical) };
        var log = new StubLog();
        using var vm = Build(updates, new StubDialogs(), enabled: true, updateLog: log);

        await vm.CheckForUpdatesAsync();

        Assert.Equal("No updates found", vm.LastUpdateCheck!.Headline);
        Assert.Equal(string.Empty, vm.LastUpdateCheck.Detail);
        Assert.DoesNotContain("manifest", vm.LastUpdateCheck.Headline);
        Assert.Contains(technical, Assert.Single(log.Messages));
    }

    [Fact]
    public async Task Startup_check_failure_stays_silent_and_logs_the_cause()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Failed("GitHub returned 503") };
        var dialogs = new StubDialogs();
        var log = new StubLog();
        using var vm = Build(updates, dialogs, enabled: true, checkOnStartup: true, updateLog: log);

        await vm.CheckForUpdatesOnStartupAsync();

        Assert.False(vm.IsUpdateButtonVisible);
        Assert.Empty(dialogs.ViewModels);
        Assert.Contains("GitHub returned 503", Assert.Single(log.Messages));
    }

    [Fact]
    public async Task Active_machine_connection_blocks_installation_before_downloading()
    {
        var updates = new StubUpdateService { Result = UpdateCheckResult.Available(AvailableUpdate()) };
        var installer = new StubInstaller();
        using var vm = Build(updates, new StubDialogs(), enabled: true, checkOnStartup: true,
            installer: installer, grbl: new ConnectedGrbl());
        await vm.CheckForUpdatesOnStartupAsync();

        await vm.InstallUpdateAsync(vm.StartupUpdate);

        Assert.Null(installer.Prepared);
        Assert.Equal(0, installer.StartCount);
        Assert.True(vm.IsUpdateButtonVisible);
        Assert.Contains("Disconnect", vm.Status);
    }

    private static UpdateInfo AvailableUpdate() => new(
        "0.4.0",
        "v0.4.0",
        "stable",
        new Uri("https://github.com/Shkolik/SenderNG/releases/tag/v0.4.0"),
        DateTimeOffset.Parse("2026-12-29T00:00:00Z"),
        string.Empty,
        new UpdateManifestData(),
        "win64",
        new Dictionary<string, Uri>());

    private static MainViewModel Build(
        IUpdateService updates, IDialogService dialogs, bool enabled,
        bool checkOnStartup = false, IUpdateInstaller? installer = null, Action? shutdown = null,
        IGrblService? grbl = null, IUpdateLog? updateLog = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-update-flow-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(dir);
        settings.Global.UpdatesEnabled = enabled;
        settings.Global.CheckForUpdatesOnStartup = checkOnStartup;
        settings.SaveGlobal(settings.Global);
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        var provider = services.BuildServiceProvider();
        return new MainViewModel(
            grbl ?? new DemoGrblService(settings.Load()),
            settings,
            provider,
            dialogs: dialogs,
            updates: updates,
            installer: installer,
            shutdownForUpdate: shutdown,
            updateLog: updateLog);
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
        public List<(double Width, double Height)?> PreferredSizes { get; } = [];
        public List<(double Width, double Height)?> MinSizes { get; } = [];

        public Task<bool?> ShowDialogAsync(string title, object viewModel,
            (double Width, double Height)? preferredSize = null,
            (double Width, double Height)? minSize = null)
        {
            Titles.Add(title);
            ViewModels.Add(viewModel);
            PreferredSizes.Add(preferredSize);
            MinSizes.Add(minSize);
            return Task.FromResult<bool?>(true);
        }
    }

    private sealed class StubInstaller : IUpdateInstaller
    {
        public Exception? Failure { get; set; }
        public StagedUpdate? Prepared { get; private set; }
        public int StartCount { get; private set; }
        public int WaitingProcessId { get; private set; }

        public Task<StagedUpdate> PrepareAsync(UpdateInfo update, CancellationToken ct = default)
        {
            if (Failure is not null)
                return Task.FromException<StagedUpdate>(Failure);
            Prepared = new StagedUpdate(update.Version, Path.GetTempPath(),
                Path.Combine(Path.GetTempPath(), "plan.json"),
                Path.Combine(Path.GetTempPath(), OperatingSystem.IsWindows() ? "SenderNG.exe" : "SenderNG"));
            return Task.FromResult(Prepared);
        }

        public void StartInstall(StagedUpdate staged, int waitingProcessId)
        {
            StartCount++;
            WaitingProcessId = waitingProcessId;
        }
    }

    private sealed class ConnectedGrbl : IGrblService
    {
        public bool IsConnected => true;
        public string ConnectionId => "COM5";
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Empty<MachineState>();
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    private sealed class StubLog : IUpdateLog
    {
        public List<string> Messages { get; } = [];
        public void Write(string message) => Messages.Add(message);
    }
}
