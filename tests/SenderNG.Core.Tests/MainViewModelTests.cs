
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

using System.Reactive.Subjects;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.ViewModels;
using SenderNG.Modules.Plugins;
using SenderNG.Modules.Fixed;
using SenderNG.Core.Localization;
using SenderNG.Core.Modules;

namespace SenderNG.Core.Tests;

public class MainViewModelTests
{
    private static MachineProfile PortSettings(string port) =>
        new() { Connection = new MachineConnection { SerialPort = port } };

    private sealed class StubModule : IModule
    {
        public string Id => "stub";
        public string Name => "Stub";
        public int Order => 0;
        public IReadOnlyList<HotKey> HotKeys { get; } = [];
        public void RegisterServices(IServiceCollection services) { }
        public object CreateViewModel(IServiceProvider serviceProvider) => new object();
        public object CreateView(object viewModel) => new object();
    }

    private sealed class MenuStubModule(string id, string name) : IModule
    {
        public string Id => id;
        public string Name => name;
        public int Order => 0;
        public PanelHint Panel => PanelHint.Menu;
        public IReadOnlyList<HotKey> HotKeys { get; } = [];
        public void RegisterServices(IServiceCollection services) { }
        public object CreateViewModel(IServiceProvider serviceProvider) => new object();
        public object CreateView(object viewModel) => new object();
    }

    private static SettingsService MakeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-tests-" + Guid.NewGuid().ToString("N"));
        return new SettingsService(dir);
    }

    private static ServiceProvider MakeProvider(SettingsService settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void MainViewModel_IsDemo_true_initially_when_demo_service_registered()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings));

        Assert.True(vm.IsDemo);
        Assert.IsType<DemoGrblService>(vm.Grbl);
    }

    [Fact]
    public void MainViewModel_seeds_modules_from_injected_modules()
    {
        var settings = MakeSettings();
        IModule[] modules = [new StubModule(), new StubModule()];
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings), modules: modules);

        Assert.Equal(2, vm.Modules.Count);
        Assert.All(vm.Modules, m => Assert.IsType<StubModule>(m));
    }

    [Fact]
    public void SelectModuleCommand_builds_view_via_factory()
    {
        var settings = MakeSettings();
        IModule[] modules = [new StubModule()];
        Func<IModule, object> factory = m => new ViewStub();
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings), modules: modules, viewFactory: factory);

        Assert.Null(vm.SelectedModule);
        Assert.Null(vm.CurrentModuleView);

        vm.SelectModuleCommand.Execute(modules[0]);

        Assert.Same(modules[0], vm.SelectedModule);
        Assert.IsType<ViewStub>(vm.CurrentModuleView);
    }

    [Fact]
    public void SelectModuleCommand_ignores_null_parameter()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings), viewFactory: _ => new ViewStub());

        vm.SelectModuleCommand.Execute(null);

        Assert.Null(vm.SelectedModule);
        Assert.Null(vm.CurrentModuleView);
    }

    private sealed class ViewStub;

    [Fact]
    public async Task LoadTextAsync_loads_module_supplied_gcode_through_the_open_gate()
    {
        // "Download to run" path: the SD module hands the shell g-code text and a
        // display name; it must go through the same parse/validate/limits gate as
        // File → Open and must never enter the recent-files list (no local path).
        var settings = MakeSettings();
        var grbl = new DemoGrblService(settings.Load());
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<ProgramViewModel>();
        using var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);

        var loaded = await vm.LoadTextAsync("G21\nG0 X10\nM2", "sd:job.nc");

        Assert.True(loaded);
        var program = provider.GetRequiredService<ProgramViewModel>();
        Assert.Equal(3, program.ProgramRows.Count);
        Assert.Equal("sd:job.nc", vm.CurrentFileName);
        Assert.Empty(vm.RecentFiles);
    }

    [Fact]
    public async Task LoadTextAsync_refuses_invalid_gcode_and_keeps_the_previous_program()
    {
        var settings = MakeSettings();
        var grbl = new DemoGrblService(settings.Load());
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<ProgramViewModel>();
        using var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);
        var program = provider.GetRequiredService<ProgramViewModel>();

        Assert.True(await vm.LoadTextAsync("G0 X0\nM2", "good.nc"));
        var rows = program.ProgramRows.Count;

        // "G1 X5 X6" repeats the X word — the engine rejects it, exactly as it
        // would for a file opened from disk.
        Assert.False(await vm.LoadTextAsync("G1 X5 X6", "bad.nc"));
        Assert.Equal(rows, program.ProgramRows.Count);
        Assert.Equal("good.nc", vm.CurrentFileName);
    }

    [Fact]
    public async Task Cancelling_a_load_closes_the_tool_change_prompt()
    {
        var settings = MakeSettings();
        var profile = settings.Load();
        profile.ToolChangeMode = CNC.Core.Services.ToolChangeMode.Ask;
        settings.Save(profile);
        var grbl = new DemoGrblService(profile);
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<ProgramViewModel>();
        using var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);
        using var cts = new CancellationTokenSource();

        var load = vm.LoadTextAsync("M6 T1\nG0 X0\nM2", "tc.nc", cts.Token);
        for (var i = 0; i < 2000 && !vm.IsLoadPromptVisible; i++)
            await Task.Delay(10);
        Assert.True(vm.IsLoadPromptVisible, "the tool-change question should be shown");

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        Assert.False(vm.IsLoadPromptVisible, "a cancelled load must close its prompt");
    }

    [Fact]
    public void Startup_state_is_not_connected_with_clear_indicators()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RealGrblService(), settings, MakeProvider(settings));

        Assert.False(vm.IsDemo);       // the app no longer starts in demo mode
        Assert.False(vm.IsConnected);
        Assert.Equal("NOT CONNECTED", vm.MachineStateDisplay);
        Assert.Contains("Not connected", vm.Status);
        Assert.Equal("SenderNG (NOT CONNECTED)", vm.Title);
    }

    private sealed class ConnectedGrbl(string connectionId) : IGrblService
    {
        public bool IsConnected => true;
        public string ConnectionId { get; } = connectionId;
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Empty<MachineState>();
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    [Fact]
    public async Task Title_names_the_connected_serial_port_and_loaded_program()
    {
        var settings = MakeSettings();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<ProgramViewModel>();
        using var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(new ConnectedGrbl("COM5"), settings, provider);

        Assert.Equal("SenderNG (connected COM5)", vm.Title);

        Assert.True(await vm.LoadTextAsync("G0 X0\nM2", "cool_stuff.gcode"));
        Assert.Equal("SenderNG (connected COM5) - cool_stuff.gcode", vm.Title);
    }

    [Fact]
    public void Title_names_the_connected_network_endpoint()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new ConnectedGrbl("192.168.5.1:23"), settings, MakeProvider(settings));

        Assert.Equal("SenderNG (connected 192.168.5.1:23)", vm.Title);
    }

    [Fact]
    public async Task Title_shows_demo_mode_only_while_demo_is_connected()
    {
        var settings = MakeSettings();
        var demo = new DemoGrblService(settings.Load());
        var vm = new MainViewModel(demo, settings, MakeProvider(settings));

        Assert.Equal("SenderNG (NOT CONNECTED)", vm.Title);

        await demo.ConnectAsync("demo");
        Assert.Equal("SenderNG (DEMO mode)", vm.Title);

        demo.Disconnect();
        Assert.Equal("SenderNG (NOT CONNECTED)", vm.Title);
    }

    [Fact]
    public void Startup_with_proxy_on_real_service_is_not_demo()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings);
        var proxy = new GrblServiceProxy(provider.GetRequiredService<RealGrblService>());
        var vm = new MainViewModel(proxy, settings, provider);

        Assert.False(vm.IsDemo);
        Assert.False(vm.IsConnected);
        Assert.Same(proxy, vm.Grbl);
    }

    [Fact]
    public async Task Connect_dialog_demo_choice_activates_demo_mode()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings);
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<DemoGrblService>(), settings, provider, dialogs: dialogs);

        Assert.False(vm.IsConnected);
        Assert.Equal("NOT CONNECTED", vm.MachineStateDisplay);

        var task = vm.ShowConnectDialogAsync();
        var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
        connectVm.SelectedIndex = (int)CNC.Core.ViewModels.ConnectMode.Demo;
        connectVm.DemoAxes = 5;
        connectVm.ConnectCommand.Execute(null);
        await task;

        Assert.True(vm.IsDemo);
        Assert.True(vm.IsConnected);
        Assert.Equal(5, vm.Grbl.Capabilities.NumAxes);
        Assert.Equal(5, settings.Load().DemoAxes);
        Assert.Contains("Demo mode", vm.Status);
    }

    [Fact]
    public async Task Connect_dialog_cancel_leaves_app_disconnected()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings);
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<RealGrblService>(), settings, provider, dialogs: dialogs);

        var task = vm.ShowConnectDialogAsync();
        var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
        connectVm.CancelCommand.Execute(null);
        await task;

        Assert.False(vm.IsConnected);
        Assert.Equal("Connect cancelled", vm.Status);
    }

    [Fact]
    public async Task Connect_dialog_title_is_the_localized_view_model_title()
    {
        // The About dialog's machinery: the window title is driven by the view
        // model's locale-resolved Title, so it follows the selected language
        // instead of the hard-coded English "Connect".
        var settings = MakeSettings();
        var localization = LocalizationService.LoadFromDirectory(
            Path.Combine(AppContext.BaseDirectory, "Locale"));
        localization.SetLocale("ru");
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        services.AddSingleton(localization);
        var provider = services.BuildServiceProvider();

        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<RealGrblService>(), settings, provider, dialogs: dialogs);
        try
        {
            var task = vm.ShowConnectDialogAsync();
            var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);

            Assert.Equal(connectVm.Title, dialogs.LastTitle);
            Assert.Equal("Подключиться", dialogs.LastTitle);

            connectVm.CancelCommand.Execute(null);
            await task;
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task Connect_dialog_network_choice_connects_over_tcp()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var serverCts = new CancellationTokenSource();
        var server = RunFakeGrblServerAsync(listener, serverCts.Token);
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var settings = MakeSettings();
            var provider = MakeProvider(settings);
            var dialogs = new StubDialogService();
            var vm = new MainViewModel(provider.GetRequiredService<RealGrblService>(), settings, provider, dialogs: dialogs);

            var task = vm.ShowConnectDialogAsync();
            var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
            connectVm.SelectedIndex = (int)CNC.Core.ViewModels.ConnectMode.Network;
            connectVm.NetworkEndpoint = $"127.0.0.1:{port}";
            connectVm.ConnectCommand.Execute(null);
            await task;

            Assert.False(vm.IsDemo);
            Assert.True(vm.IsConnected);
            Assert.Contains($"Connected: 127.0.0.1:{port}", vm.Status);
            // Only successful connects are persisted, into the global settings.
            var saved = new SettingsService(settings.SettingsDir).Load();
            Assert.Equal($"127.0.0.1:{port}", saved.Connection.LastNetworkEndpoint);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await server;
        }
    }

    [Fact]
    public async Task Connect_dialog_websocket_choice_connects_over_websocket()
    {
        // A controller flashed with only the WebSocket plugin: the ws:// scheme in
        // the endpoint must select WebSocketGrblTransport and complete the handshake.
        await using var server = FakeGrblWebSocketServer.Start(GrblWebSocketReply);
        var settings = MakeSettings();
        var provider = MakeProvider(settings);
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<RealGrblService>(), settings, provider, dialogs: dialogs);

        var task = vm.ShowConnectDialogAsync();
        var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
        connectVm.SelectedIndex = (int)CNC.Core.ViewModels.ConnectMode.Network;
        connectVm.NetworkEndpoint = $"ws://127.0.0.1:{server.Port}";
        connectVm.ConnectCommand.Execute(null);
        await task;

        Assert.False(vm.IsDemo);
        Assert.True(vm.IsConnected);
        Assert.Contains($"Connected: ws://127.0.0.1:{server.Port}", vm.Status);
        var saved = new SettingsService(settings.SettingsDir).Load();
        Assert.Equal($"ws://127.0.0.1:{server.Port}", saved.Connection.LastNetworkEndpoint);
    }

    /// <summary>Answers the connect handshake for the fake WebSocket server.</summary>
    private static string? GrblWebSocketReply(string request) => request.TrimEnd('\r', '\n') switch
    {
        "$I" => "[VER:1.1f.20230820:]\n[OPT:V,15,128]\nok\n",
        "$G" => "[GC:G0 G54 G17 G21 G90 G94 M5 M9 T0 F0 S0]\nok\n",
        "$#" => "[G54:0,0,0]\nok\n",
        "?" => "<Idle|MPos:0,0,0|FS:0,0>\n",
        _ => "ok\n",
    };

    /// <summary>
    /// Minimal grbl-over-TCP responder: answers the connect handshake ($I/$#/$G
    /// and any command with "ok") and the realtime '?' poll, so a network connect
    /// completes exactly as it does against a controller. A socket that accepts
    /// but never speaks is now a failed connection, so tests must answer.
    /// </summary>
    private static async Task RunFakeGrblServerAsync(
        System.Net.Sockets.TcpListener listener, CancellationToken ct)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            var pending = new List<byte>();
            var buffer = new byte[256];
            while (!ct.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read == 0)
                    return;

                for (var i = 0; i < read; i++)
                {
                    var b = buffer[i];
                    if (b == (byte)'?')
                    {
                        await WriteAsync(stream, "<Idle|MPos:0,0,0|FS:0,0>\n", ct);
                        continue;
                    }

                    if (b == (byte)'\n')
                    {
                        var line = System.Text.Encoding.ASCII.GetString(pending.ToArray()).TrimEnd('\r');
                        pending.Clear();
                        var reply = line switch
                        {
                            "$I" => "[VER:1.1f.20230820:]\n[OPT:V,15,128]\nok\n",
                            "$G" => "[GC:G0 G54 G17 G21 G90 G94 M5 M9 T0 F0 S0]\nok\n",
                            "$#" => "[G54:0,0,0]\nok\n",
                            _ => "ok\n",
                        };
                        await WriteAsync(stream, reply, ct);
                        continue;
                    }

                    pending.Add(b);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (System.Net.Sockets.SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task WriteAsync(
        System.Net.Sockets.NetworkStream stream, string text, CancellationToken ct)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes, ct);
    }

    private sealed class StubDialogService : IDialogService
    {
        public object? LastVm { get; private set; }

        public string? LastTitle { get; private set; }

        public Task<bool?> ShowDialogAsync(string title, object viewModel,
            (double Width, double Height)? preferredSize = null,
            (double Width, double Height)? minSize = null)
        {
            LastVm = viewModel;
            LastTitle = title;
            var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (viewModel is IClosableDialog closable)
                closable.CloseRequested += (_, r) => tcs.TrySetResult(r);
            return tcs.Task;
        }
    }

    [Fact]
    public async Task ConnectCommand_sets_status_connected_on_success()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings));

        vm.ConnectCommand.Execute(null);
        await Task.Yield();

        Assert.Contains("Connected", vm.Status);
    }

    [Fact]
    public async Task Connect_without_dialog_connects_to_persisted_port()
    {
        // With no dialog service (unit tests) Connect falls back to the persisted
        // port directly; port selection moved into the ConnectViewModel dialog.
        var settings = MakeSettings();
        settings.Save(PortSettings("COM7"));
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings));

        vm.ConnectCommand.Execute(null);
        await Task.Yield();

        Assert.Contains("COM7", vm.Status);
    }

    [Fact]
    public async Task Successful_serial_connect_persists_globally()
    {
        var settings = MakeSettings();
        settings.Save(PortSettings("COM7"));
        var vm = new MainViewModel(new DemoGrblService(new MachineProfile()), settings, MakeProvider(settings));

        vm.ConnectCommand.Execute(null);
        await Task.Yield();

        var saved = new SettingsService(settings.SettingsDir).Load();
        Assert.Equal("COM7", saved.Connection.LastSerialPort);
    }

    [Fact]
    public async Task Failed_connect_does_not_persist()
    {
        var settings = MakeSettings();
        settings.Save(PortSettings("nonexistent-port-xyz"));
        var vm = new MainViewModel(new RealGrblService(), settings, MakeProvider(settings));

        vm.ConnectCommand.Execute(null);
        // Connects are async now (the serial open is off-loaded so it cannot freeze
        // the UI): wait for the failed attempt instead of assuming it ran inline.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!vm.Status.StartsWith("Connection failed", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        var saved = new SettingsService(settings.SettingsDir).Load();
        Assert.Empty(saved.Connection.LastSerialPort);
        Assert.StartsWith("Connection failed", vm.Status);
    }

    [Fact]
    public async Task ConnectCommand_sets_status_failed_and_does_not_throw_on_bad_port()
    {
        var settings = MakeSettings();
        settings.Save(PortSettings("nonexistent-port-xyz"));
        var vm = new MainViewModel(new RealGrblService(), settings, MakeProvider(settings));

        vm.ConnectCommand.Execute(null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!vm.Status.StartsWith("Connection failed", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.StartsWith("Connection failed", vm.Status);
    }

    [Fact]
    public void Gating_commands_disabled_when_not_connected()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RealGrblService(), settings, MakeProvider(settings));

        Assert.True(vm.CanConnect);
        Assert.False(vm.ShowDisconnect);
        Assert.True(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.DisconnectCommand.CanExecute(null));
    }

    [Fact]
    public async Task Demo_connect_gates_and_disconnect_restores()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings);
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<DemoGrblService>(), settings, provider, dialogs: dialogs);

        var task = vm.ShowConnectDialogAsync();
        var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
        connectVm.SelectedIndex = (int)CNC.Core.ViewModels.ConnectMode.Demo;
        connectVm.ConnectCommand.Execute(null);
        await task;

        Assert.True(vm.IsConnected);
        Assert.False(vm.CanConnect);
        Assert.True(vm.ShowDisconnect);
        Assert.False(vm.ConnectCommand.CanExecute(null));
        Assert.True(vm.DisconnectCommand.CanExecute(null));

        vm.DisconnectCommand.Execute(null);
        await Task.Yield();

        Assert.False(vm.IsDemo);
        Assert.False(vm.IsConnected);
        Assert.True(vm.CanConnect);
        Assert.False(vm.ShowDisconnect);
    }

    [Fact]
    public async Task Connect_dialog_with_alternate_profile_activates_it()
    {
        var settings = MakeSettings();
        var foamId = settings.CreateProfile("Foam", MachineTypes.Foam).Id;
        var provider = MakeProvider(settings);
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<DemoGrblService>(), settings, provider, dialogs: dialogs);

        var task = vm.ShowConnectDialogAsync();
        var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
        connectVm.SelectedProfile = connectVm.Profiles.First(p => p.Id == foamId);
        connectVm.SelectedIndex = (int)CNC.Core.ViewModels.ConnectMode.Demo;
        connectVm.ConnectCommand.Execute(null);
        await task;

        var freshSettings = new SettingsService(settings.SettingsDir);
        Assert.Equal(foamId, freshSettings.Global.ActiveProfileId);
        Assert.True(vm.IsConnected);
    }

    [Fact]
    public async Task Connect_dialog_cancel_does_not_activate_selected_alternate_profile()
    {
        var settings = MakeSettings();
        var defaultId = settings.Global.ActiveProfileId;
        var foamId = settings.CreateProfile("Foam", MachineTypes.Foam).Id;
        var provider = MakeProvider(settings);
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<DemoGrblService>(), settings, provider, dialogs: dialogs);

        var task = vm.ShowConnectDialogAsync();
        var connectVm = Assert.IsType<CNC.Core.ViewModels.ConnectViewModel>(dialogs.LastVm);
        connectVm.SelectedProfile = connectVm.Profiles.First(p => p.Id == foamId);
        connectVm.CancelCommand.Execute(null);
        await task;

        var freshSettings = new SettingsService(settings.SettingsDir);
        Assert.Equal(defaultId, freshSettings.Global.ActiveProfileId);
        Assert.False(vm.IsConnected);
    }

    [Theory]
    [InlineData("grbl-settings", "GRBL Settings", "Настройки GRBL")]
    [InlineData("stepper-calibration", "Stepper Calibration", "Калибровка шаговых двигателей")]
    public async Task Menu_module_dialog_title_is_localized(
        string id, string englishName, string russianTitle)
    {
        var settings = MakeSettings();
        var localization = LocalizationService.LoadFromDirectory(
            Path.Combine(AppContext.BaseDirectory, "Locale"), "ru");
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(localization);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        var provider = services.BuildServiceProvider();
        var module = new MenuStubModule(id, englishName);
        var dialogs = new StubDialogService();
        using var vm = new MainViewModel(
            provider.GetRequiredService<DemoGrblService>(), settings, provider,
            modules: [module], dialogs: dialogs);

        vm.OpenMenuModuleCommand.Execute(module);

        Assert.Equal(russianTitle, dialogs.LastTitle);
        await Task.CompletedTask;
    }
}

public class MainViewModelLiveVisibilityTests
{
    private sealed class FlyoutStub(string id) : IModule
    {
        public string Id => id;
        public string Name => id;
        public int Order => 0;
        public PanelHint Panel => PanelHint.Flyout;
        public IReadOnlyList<HotKey> HotKeys { get; } = [];
        public void RegisterServices(IServiceCollection services) { }
        public object CreateViewModel(IServiceProvider serviceProvider) => new object();
        public object CreateView(object viewModel) => new object();
    }

    [Fact]
    public void Saving_hidden_module_removes_flyout_button_immediately()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-tests-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(dir);
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        var vm = new MainViewModel(
            new DemoGrblService(settings.Load()), settings, services.BuildServiceProvider(),
            modules: new IModule[] { new FlyoutStub("macro"), new FlyoutStub("dummy") });

        Assert.Contains(vm.FlyoutModules, m => m.Module.Id == "macro");

        // App Settings dialog does exactly this: write map + Save.
        settings.Load().Modules["macro"] = false;
        settings.Save(settings.Load());

        Assert.DoesNotContain(vm.FlyoutModules, m => m.Module.Id == "macro");
    }
}

public class MainViewModelCycleControlTests
{
    private sealed class RecordingRealtimeGrbl : IGrblService
    {
        public RecordingRealtimeGrbl(bool isGrblHal = false) =>
            Capabilities = new ControllerCapabilities { IsKnown = true, IsGrblHAL = isGrblHal };
        public ControllerCapabilities Capabilities { get; }
        public List<byte> Realtime { get; } = [];
        public bool IsConnected => false;
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Empty<MachineState>();
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) => Realtime.Add(code);
    }

    private static SettingsService MakeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-tests-" + Guid.NewGuid().ToString("N"));
        return new SettingsService(dir);
    }

    private static ServiceProvider MakeProvider(SettingsService settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Shortcut_mapping_covers_the_first_twelve_slots_only()
    {
        var settings = MakeSettings();
        var grbl = new DemoGrblService(settings.Load());
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(grbl);
        services.AddSingleton(_ => new MacroViewModel(settings, grbl));
        var provider = services.BuildServiceProvider();

        var vm = new MainViewModel(grbl, settings, provider);

        // No macro yet: the slot is not claimed, so the key is not consumed.
        Assert.False(vm.TryRunMacroShortcut(Avalonia.Input.Key.F1));

        // Empty code keeps the claim position-based (the count is what claims the
        // slot) without firing G-code into the demo service just to test mapping.
        vm.Macros!.Macros.Add(new MacroItem { Name = "Macro 1" });
        vm.Macros.Macros.Add(new MacroItem { Name = "Macro 2" });

        Assert.True(vm.TryRunMacroShortcut(Avalonia.Input.Key.F1));
        Assert.True(vm.TryRunMacroShortcut(Avalonia.Input.Key.F2));
        Assert.False(vm.TryRunMacroShortcut(Avalonia.Input.Key.F3));
        Assert.False(vm.TryRunMacroShortcut(Avalonia.Input.Key.F12));
    }

    [Fact]
    public void Macro_refusals_reach_the_main_status_bar()
    {
        var settings = MakeSettings();
        var grbl = new DemoGrblService(settings.Load());
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(grbl);
        services.AddSingleton(_ => new MacroViewModel(settings, grbl));
        var provider = services.BuildServiceProvider();

        var vm = new MainViewModel(grbl, settings, provider);
        vm.Macros!.Macros.Add(new MacroItem { Name = "Empty" });

        Assert.True(vm.TryRunMacroShortcut(Avalonia.Input.Key.F1));

        // The macro panel may be closed when the F-key is pressed: the refusal
        // must reach the always-visible status-bar message.
        Assert.Equal("This macro has no code", vm.Message);
    }

    [Fact]
    public void Cycle_controls_send_realtime_bytes()
    {
        var settings = MakeSettings();
        var grbl = new RecordingRealtimeGrbl();
        var vm = new MainViewModel(grbl, settings, MakeProvider(settings));

        vm.CycleStartCommand.Execute(null);
        vm.FeedHoldCommand.Execute(null);
        vm.StopCommand.Execute(null);

        Assert.Equal([GrblRealtime.CycleStart, GrblRealtime.FeedHold, GrblRealtime.Reset], grbl.Realtime);
    }

    [Fact]
    public void Stop_sends_controlled_stop_on_grblhal()
    {
        var settings = MakeSettings();
        var grbl = new RecordingRealtimeGrbl(isGrblHal: true);
        var vm = new MainViewModel(grbl, settings, MakeProvider(settings));

        vm.StopCommand.Execute(null);

        Assert.Equal([GrblRealtime.Stop], grbl.Realtime);
    }

    [Fact]
    public void Rewind_command_resets_loaded_program_rows()
    {
        var settings = MakeSettings();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        services.AddSingleton<SenderNG.Modules.Fixed.ProgramViewModel>();
        var provider = services.BuildServiceProvider();

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0\nG0 Y0\nM30");
        program.ProgramRows[0] = program.ProgramRows[0] with { Status = "\u2713" };

        var vm = new MainViewModel(new DemoGrblService(settings.Load()), settings, provider);
        vm.RewindCommand.Execute(null);

        Assert.All(program.ProgramRows, r => Assert.Equal("\u00b7", r.Status));
        Assert.Equal("Program rewound", vm.Status);
    }

    [Fact]
    public void Rewind_command_without_program_reports_status()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, MakeProvider(settings));

        vm.RewindCommand.Execute(null);

        Assert.Equal("Rewind: no program loaded", vm.Status);
    }
}

public class MainViewModelCycleEnablementTests
{
    private sealed class RecordingRealtimeGrbl : IGrblService
    {
        public bool IsConnected => false;
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Empty<MachineState>();
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    private static SettingsService MakeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-tests-" + Guid.NewGuid().ToString("N"));
        return new SettingsService(dir);
    }

    private static ServiceProvider MakeProvider(SettingsService settings, bool withProgram = false,
        IDialogService? dialogService = null, IViewFactory? viewFactory = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        if (withProgram)
            services.AddSingleton<SenderNG.Modules.Fixed.ProgramViewModel>();
        if (dialogService is not null)
            services.AddSingleton<IDialogService>(dialogService);
        if (viewFactory is not null)
            services.AddSingleton<IViewFactory>(viewFactory);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Start_and_Rewind_require_loaded_program()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, MakeProvider(settings));

        Assert.False(vm.CycleStartCommand.CanExecute(null));
        Assert.False(vm.RewindCommand.CanExecute(null));
    }

    [Fact]
    public async Task Start_and_Rewind_enabled_after_program_loads_when_connected()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var svc = new DemoGrblService(settings.Load());
        await svc.ConnectAsync("demo");
        var vm = new MainViewModel(svc, settings, provider);

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0" + "\nG0 Y0");

        Assert.True(vm.CycleStartCommand.CanExecute(null));
        Assert.True(vm.RewindCommand.CanExecute(null));
    }

    [Fact]
    public void Cycle_start_requires_a_connection()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider); // not connected

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0");

        Assert.False(vm.CycleStartCommand.CanExecute(null));
        Assert.True(vm.RewindCommand.CanExecute(null)); // Rewind is local-only
    }

    [Fact]
    public void Close_requires_a_loaded_program_and_unloads_it()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider);
        Assert.False(vm.CloseFileCommand.CanExecute(null));

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0" + "\nG0 Y0");
        Assert.True(vm.CloseFileCommand.CanExecute(null));

        vm.CloseFileCommand.Execute(null);

        Assert.Empty(program.ProgramRows);
        Assert.Empty(program.LimitRows);
        Assert.False(vm.CloseFileCommand.CanExecute(null)); // unload re-gates Close
        Assert.False(vm.RewindCommand.CanExecute(null));   // and the cycle bar
    }

    [Fact]
    public void Close_without_program_does_not_throw()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, MakeProvider(settings));
        var before = vm.Status;

        vm.CloseFileCommand.Execute(null); // gated off; Execute is a defensive no-op

        Assert.Equal(before, vm.Status); // nothing loaded → nothing closed, no message
    }

    /// <summary>Dialog double: hands back a scripted save path and records the
    /// suggested file name and the Open filter list the VM passes.</summary>
    private sealed class StubFileDialogs : IFileDialogService
    {
        public string? SavePath { get; set; }
        public string? OpenPath { get; set; }
        public string? LastSuggestedName { get; private set; }
        public string[] LastFilters { get; private set; } = [];
        public Task<string?> OpenFileAsync(string title, params string[] filters)
        {
            LastFilters = filters;
            return Task.FromResult(OpenPath);
        }
        public Task<string?> SaveFileAsync(string title, string suggestedFileName, params string[] filters)
        {
            LastSuggestedName = suggestedFileName;
            return Task.FromResult(SavePath);
        }
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
    }

    private static async Task LoadViaRecentAsync(MainViewModel vm, string file)
    {
        vm.SelectRecentCommand.Execute(file); // async load — wait for it to land
        // "Loaded …" is the load's last assignment, so it is the completion
        // signal (CanExecute flips earlier, mid-continuation — racy to poll).
        await WaitForPropertyAsync(vm, nameof(MainViewModel.Status),
            () => vm.Status.Contains("Loaded "), "the recent file to load");
        Assert.True(vm.Status.Contains("Loaded "), "program failed to load — status: " + vm.Status);
    }

    // The open/load flow parses off the UI thread (Task.Run) and the parallel suite
    // shares xUnit's limited worker threads, so on a loaded CI runner the flow's
    // continuation can be delayed past any fixed iteration count. Wait on the state
    // change itself (with a generous hang guard) rather than polling a budget: these
    // tests assert ordering, not speed.
    private static async Task WaitForPropertyAsync(MainViewModel vm, string propertyName,
        Func<bool> condition, string what, int timeoutSeconds = 60)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == propertyName && condition())
                changed.TrySetResult();
        }

        vm.PropertyChanged += OnPropertyChanged;
        try
        {
            if (!condition())
            {
                try { await changed.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)); }
                catch (TimeoutException) { /* reported by the assertion below */ }
            }
        }
        finally
        {
            vm.PropertyChanged -= OnPropertyChanged;
        }

        Assert.True(condition(), $"timed out waiting for {what}; status: '{vm.Status}'");
    }

    private static async Task WaitForAsync(Task task, string what, int timeoutSeconds = 60)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)); }
        catch (TimeoutException) { Assert.Fail($"timed out waiting for {what}"); }
    }

    [Fact]
    public async Task Save_prompts_with_current_file_name_and_writes_to_chosen_path()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider, fileDialogs: dialogs);
        Assert.False(vm.SaveFileCommand.CanExecute(null)); // no program yet

        var dir = Path.Combine(Path.GetTempPath(), "senderng-save-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(dir, "part.nc");
        var target = Path.Combine(dir, "copy.nc");
        const string original = "G21\r\n; heading\r\nG0 X10 Y10\r\nM2\r\n";
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(source, original);
        try
        {
            await LoadViaRecentAsync(vm, source);
            Assert.Contains("Loaded part.nc", vm.Status);

            // Save As is the default: the picker pre-fills the loaded name, and
            // the source file is never written implicitly.
            dialogs.SavePath = target;
            vm.SaveFileCommand.Execute(null); // fire-and-forget async command

            await WaitForPropertyAsync(vm, nameof(MainViewModel.Status),
                () => vm.Status.Contains("Saved copy.nc"), "the saved copy");
            Assert.Contains("Saved copy.nc", vm.Status);
            Assert.Equal("part.nc", dialogs.LastSuggestedName); // pre-filled current name
            Assert.Equal(original, await File.ReadAllTextAsync(target)); // written with loaded text
            Assert.Equal(original, await File.ReadAllTextAsync(source)); // source untouched
            Assert.Equal("copy.nc", vm.CurrentFileName); // picked path becomes the program's home
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Save_accepting_the_prefilled_name_overwrites_the_source()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider, fileDialogs: dialogs);

        var dir = Path.Combine(Path.GetTempPath(), "senderng-save-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "part.nc");
        const string original = "G21\r\n; heading\r\nG0 X10 Y10\r\nM2\r\n";
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(file, original);
        try
        {
            await LoadViaRecentAsync(vm, file);

            // External edit on disk; accepting the pre-filled name (same path)
            // is the one explicit click that overwrites — and it restores the
            // loaded text, line endings and all.
            await File.WriteAllTextAsync(file, "M2\n");
            dialogs.SavePath = file;
            vm.SaveFileCommand.Execute(null);

            await WaitForPropertyAsync(vm, nameof(MainViewModel.Status),
                () => vm.Status.Contains("Saved part.nc"), "the saved program");
            Assert.Contains("Saved part.nc", vm.Status);
            Assert.Equal(original, await File.ReadAllTextAsync(file));

            // Close unloads — Save re-disables (nothing left to save).
            vm.CloseFileCommand.Execute(null);
            Assert.False(vm.SaveFileCommand.CanExecute(null));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Stop_enabled_while_moving_and_Hold_only_in_run()
    {
        var settings = MakeSettings();
        var svc = new DemoGrblService(settings.Load());
        var vm = new MainViewModel(svc, settings, MakeProvider(settings));
        await svc.ConnectAsync("demo");

        // Idle: neither makes sense.
        Assert.False(vm.FeedHoldCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));

        svc.SendRealtime(GrblRealtime.FeedHold); // -> Hold
        Assert.True(vm.StopCommand.CanExecute(null));
        Assert.False(vm.FeedHoldCommand.CanExecute(null));

        svc.SendRealtime(GrblRealtime.CycleStart); // -> Run
        Assert.True(vm.FeedHoldCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null));

        svc.SendRealtime(GrblRealtime.Reset); // -> Idle
        Assert.False(vm.FeedHoldCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
    }

    [Fact]
    public async Task State_indicator_tracks_machine_state()
    {
        var settings = MakeSettings();
        var svc = new DemoGrblService(settings.Load());
        var vm = new MainViewModel(svc, settings, MakeProvider(settings));
        await svc.ConnectAsync("demo");

        Assert.Equal("Idle", vm.MachineState);

        svc.SendRealtime(GrblRealtime.FeedHold);
        Assert.Equal("Hold", vm.MachineState);

        svc.SendRealtime(GrblRealtime.CycleStart);
        Assert.Equal("Run", vm.MachineState);
    }

    [Fact]
    public void Transform_commands_require_a_loaded_program()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, MakeProvider(settings));

        Assert.False(vm.RotateProgramCommand.CanExecute(null));
        Assert.False(vm.ArcsToLinesProgramCommand.CanExecute(null));
        Assert.False(vm.CompressProgramCommand.CanExecute(null));
    }

    [Fact]
    public void Transform_commands_enabled_after_program_loads()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider);

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0" + "\nG0 Y0");

        Assert.True(vm.RotateProgramCommand.CanExecute(null));
        Assert.True(vm.ArcsToLinesProgramCommand.CanExecute(null));
        Assert.True(vm.CompressProgramCommand.CanExecute(null));

        vm.CloseFileCommand.Execute(null);

        Assert.False(vm.RotateProgramCommand.CanExecute(null)); // unload re-gates transforms too
        Assert.False(vm.ArcsToLinesProgramCommand.CanExecute(null));
        Assert.False(vm.CompressProgramCommand.CanExecute(null));
    }

    [Fact]
    public void Compress_applies_and_reports_before_after_line_counts()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider);

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("(header)\nG21\nG1 X0 Y0 F100\n; remark\nG1 X10 Y0\nM30\n");
        Assert.Equal(6, program.ProgramRows.Count);

        // StripAll mode comes from the profile's Program settings.
        var profile = settings.Load();
        var config = ProgramConfigStore.Load(profile);
        config.CompressCommentMode = CNC.GCode.GCodeCommentMode.StripAll;
        ProgramConfigStore.Save(profile, config);

        vm.CompressProgramCommand.Execute(null);

        // (header) and ; remark are gone — 6 → 4 rows; motion preserved.
        Assert.Contains("Compressed: 6 ", vm.Status);
        Assert.Equal(4, program.ProgramRows.Count);
        Assert.DoesNotContain(program.LoadedText!.Split('\n'), l => l.StartsWith("(", StringComparison.Ordinal));
        Assert.DoesNotContain(program.LoadedText.Split('\n'), l => l.StartsWith(";", StringComparison.Ordinal));
    }

    [Fact]
    public void Compress_without_program_does_not_throw()
    {
        var settings = MakeSettings();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, MakeProvider(settings));
        var before = vm.Status;

        vm.CompressProgramCommand.Execute(null); // gated off; defensive no-op

        Assert.Equal(before, vm.Status);
    }

    // ---- Converter open flow ----

    private sealed class StubDialogService : IDialogService
    {
        private readonly TaskCompletionSource _shown = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public object? LastVm { get; private set; }

        /// <summary>Completes once a dialog has been opened (LastVm is set).</summary>
        public Task Shown => _shown.Task;

        public string? LastTitle { get; private set; }

        public (double Width, double Height)? LastPreferredSize { get; private set; }

        public (double Width, double Height)? LastMinSize { get; private set; }

        public Task<bool?> ShowDialogAsync(string title, object viewModel,
            (double Width, double Height)? preferredSize = null,
            (double Width, double Height)? minSize = null)
        {
            LastVm = viewModel;
            LastTitle = title;
            LastPreferredSize = preferredSize;
            LastMinSize = minSize;
            var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (viewModel is IClosableDialog closable)
                closable.CloseRequested += (_, r) => tcs.TrySetResult(r);
            _shown.TrySetResult();
            return tcs.Task;
        }
    }

    private sealed class StubViewFactory : IViewFactory
    {
        public void Register<TViewModel, TView>() where TView : class { }
        public object Create(object viewModel) => new object();
    }

    /// <summary>Handler module under test (a real plugin, injected as the app
    /// would discover it via the Modules/ scan).</summary>
    private static readonly SenderNG.Modules.Excellon.ExcellonModule ExcellonModule = new();

    [Fact]
    public async Task Open_converter_file_shows_parameters_then_converts_and_loads()
    {
        var settings = MakeSettings();
        var dialogSvc = new StubDialogService();
        var provider = MakeProvider(settings, withProgram: true, dialogService: dialogSvc, viewFactory: new StubViewFactory());
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider,
            modules: [ExcellonModule], fileDialogs: dialogs, dialogs: dialogSvc);

        var dir = Path.Combine(Path.GetTempPath(), "senderng-convert-" + Guid.NewGuid().ToString("N"));
        var drl = Path.Combine(dir, "board.drl");
        const string drlText = "M48\nMETRIC\nT01C2.4\n%\nT01\nX1.5Y1.5\nM95\n";
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(drl, drlText);
        try
        {
            dialogs.OpenPath = drl;
            vm.OpenFileCommand.Execute(null);

            // Open → extension dispatch → module's parameters dialog, pre-filled
            // from the profile's stored values.
            await WaitForAsync(dialogSvc.Shown, "the converter parameters dialog");
            var paramsVm = Assert.IsType<SenderNG.Modules.Shared.ConverterParametersViewModel>(dialogSvc.LastVm);
            Assert.Equal(1, paramsVm.ZRapids); // stored defaults

            paramsVm.OkCommand.Execute(null); // accept → convert → load

            // The converted Excellon text carries one tool change (M6), so the load
            // gate asks what to do with it — answer "convert", as an operator would.
            await WaitForPropertyAsync(vm, nameof(MainViewModel.IsLoadPromptVisible),
                () => vm.IsLoadPromptVisible, "the tool-change question");
            Assert.True(vm.IsLoadPromptVisible, "the tool-change question should be shown");
            vm.LoadPromptConvertCommand.Execute(null);

            await WaitForPropertyAsync(vm, nameof(MainViewModel.Status),
                () => vm.Status.Contains("Converted board.drl"), "the converted program to load");
            Assert.Contains("Converted board.drl", vm.Status);
            Assert.Equal("board.drl", vm.CurrentFileName);

            // The loaded program is the converted text (it passed the engine gate) and
            // its M6 became the program pause the machine can actually do.
            var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
            Assert.Contains("G81X1.5Y1.5Z-1.8R1", program.LoadedText);
            Assert.Contains("M30", program.LoadedText);
            Assert.DoesNotContain("M6 ", program.LoadedText);
            Assert.Contains("M0 ", program.LoadedText);

            // Accepted parameters persisted per module in the profile.
            Assert.Equal(1, SenderNG.Modules.Shared.ConverterSettingsStore.Load(settings.Load(), "excellon").ZRapids);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Open_converter_file_cancel_loads_nothing()
    {
        var settings = MakeSettings();
        var dialogSvc = new StubDialogService();
        var provider = MakeProvider(settings, withProgram: true, dialogService: dialogSvc, viewFactory: new StubViewFactory());
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider,
            modules: [ExcellonModule], fileDialogs: dialogs, dialogs: dialogSvc);

        var dir = Path.Combine(Path.GetTempPath(), "senderng-convert-" + Guid.NewGuid().ToString("N"));
        var drl = Path.Combine(dir, "board.drl");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(drl, "M48\nMETRIC\nT01C2.4\n%\nT01\nX1.5Y1.5\nM95\n");
        try
        {
            dialogs.OpenPath = drl;
            vm.OpenFileCommand.Execute(null);

            await WaitForAsync(dialogSvc.Shown, "the converter parameters dialog");
            var paramsVm = Assert.IsType<SenderNG.Modules.Shared.ConverterParametersViewModel>(dialogSvc.LastVm);

            paramsVm.CancelCommand.Execute(null);
            await Task.Delay(100);

            Assert.Null(vm.CurrentFileName); // nothing loaded
            Assert.DoesNotContain("Converted", vm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Open_dialog_filter_resolves_handler_label_through_locale()
    {
        var settings = MakeSettings();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(new SenderNG.Core.Localization.LocalizationService(
            JsonStream("""{ "strings": { "module.excellon.fileType": "Excellon files" } }"""),
            "xx",
            JsonStream("""{ "strings": { "module.excellon.fileType": "Файлы Excellon" } }""")));
        var provider = services.BuildServiceProvider();
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider,
            modules: [ExcellonModule], fileDialogs: dialogs);

        // The filter list is handed to the file dialog before the file is read,
        // so a nonexistent path still exercises the label resolution.
        dialogs.OpenPath = "C:\\no-such-dir\\board.drl";
        vm.OpenFileCommand.Execute(null);

        Assert.Contains(dialogs.LastFilters,
            f => f.StartsWith("Файлы Excellon (", StringComparison.Ordinal));
    }

    private static Stream JsonStream(string json) => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

    /// <summary>
    /// A file that already pauses at its tool changes (converted here, or produced by a
    /// CAM that emits T + M0) has nothing to convert: opening it must not ask the
    /// operator anything. The blocks still feed the run card.
    /// </summary>
    [Fact]
    public async Task Open_pause_only_file_does_not_ask_about_tool_changes()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider,
            modules: [ExcellonModule], fileDialogs: dialogs);

        var dir = Path.Combine(Path.GetTempPath(), "senderng-pauseonly-" + Guid.NewGuid().ToString("N"));
        var nc = Path.Combine(dir, "converted.nc");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(nc,
            "G21\nT1\n(MSG, 3.2 mm drill)\nM0\nG0 X10 Y10\nT2\n(MSG, 1.3 mm drill)\nM0\nM2\n");
        try
        {
            dialogs.OpenPath = nc;
            vm.OpenFileCommand.Execute(null);

            await WaitForPropertyAsync(vm, nameof(MainViewModel.Status),
                () => vm.Status.Contains("Loaded converted.nc"), "the pause-only program to load");

            Assert.False(vm.IsLoadPromptVisible, "a file without M6 must not ask about tool changes");
            Assert.Contains("Loaded converted.nc", vm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Open_gcode_file_ignores_handler_modules()
    {
        var settings = MakeSettings();
        var provider = MakeProvider(settings, withProgram: true);
        var dialogs = new StubFileDialogs();
        var vm = new MainViewModel(new RecordingRealtimeGrbl(), settings, provider,
            modules: [ExcellonModule], fileDialogs: dialogs);

        var dir = Path.Combine(Path.GetTempPath(), "senderng-open-" + Guid.NewGuid().ToString("N"));
        var nc = Path.Combine(dir, "part.nc");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(nc, "G21\nG0 X10 Y10\nM2\n");
        try
        {
            dialogs.OpenPath = nc;
            vm.OpenFileCommand.Execute(null);

            await WaitForPropertyAsync(vm, nameof(MainViewModel.Status),
                () => vm.Status.Contains("Loaded part.nc"), "the g-code program to load");
            Assert.Contains("Loaded part.nc", vm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>The dialog service is the only seam that sees a module's declared
    /// window sizing, so this pins the wiring: preferred size AND the minimum floor
    /// the module declares must reach ShowDialogAsync from the machine-settings menu,
    /// not just from a direct service call.</summary>
    [Fact]
    public async Task Machine_settings_dialog_gets_the_modules_preferred_and_minimum_sizes()
    {
        var settings = MakeSettings();
        var module = new SenderNG.Modules.Fixed.AppSettingsModule();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        var localization = LocalizationService.LoadFromDirectory(
            Path.Combine(AppContext.BaseDirectory, "Locale"), "ru");
        services.AddSingleton(localization);
        services.AddSingleton<IModule>(module);
        module.RegisterServices(services);
        var provider = services.BuildServiceProvider();
        var dialogs = new StubDialogService();
        var vm = new MainViewModel(provider.GetRequiredService<DemoGrblService>(), settings, provider,
            modules: [module], dialogs: dialogs);

        vm.MachineSettingsCommand.Execute(null);
        for (var i = 0; i < 200 && dialogs.LastVm is null; i++)
            await Task.Delay(5);

        Assert.NotNull(dialogs.LastVm);
        Assert.Equal("Настройки приложения", dialogs.LastTitle);
        Assert.Equal<(double, double)?>((960.0, 600.0), dialogs.LastPreferredSize);
        Assert.Equal<(double, double)?>((800.0, 480.0), dialogs.LastMinSize);
    }

    [Fact]
    public void Console_poll_intervals_apply_to_the_real_service_and_follow_settings_changes()
    {
        var settings = MakeSettings();
        var global = settings.Global;
        var options = ConsoleSettingsStore.Load(global);
        options.ReportPollIntervalMs = 120;
        options.IdleReportIntervalMs = 450;
        ConsoleSettingsStore.Save(global, options);
        settings.SaveGlobal(global);

        using var real = new RealGrblService(new FakeGrblTransport());
        using var vm = new MainViewModel(real, settings, MakeProvider(settings));

        Assert.Equal(120, real.PollIntervalMs);
        Assert.Equal(450, real.IdlePollIntervalMs);

        // App Settings (or the console) saves the global Console section: the
        // active transport picks the new intervals up live.
        var changed = ConsoleSettingsStore.Load(global);
        changed.ReportPollIntervalMs = 80;
        changed.IdleReportIntervalMs = 300;
        ConsoleSettingsStore.Save(global, changed);
        settings.SaveGlobal(global);

        Assert.Equal(80, real.PollIntervalMs);
        Assert.Equal(300, real.IdlePollIntervalMs);
    }
}

public class MainViewModelStatusButtonsTests
{
    private sealed class RecordingGrbl : IGrblService
    {
        public List<string> Lines { get; } = [];
        public List<byte> Realtime { get; } = [];
        public bool IsConnected => true;
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Empty<MachineState>();
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) { Lines.Add(line); return Task.CompletedTask; }
        public void SendRealtime(byte code) => Realtime.Add(code);
    }

    private static SettingsService MakeSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "senderng-tests-" + Guid.NewGuid().ToString("N"));
        return new SettingsService(dir);
    }

    private static ServiceProvider MakeProvider(SettingsService settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        services.AddSingleton<SenderNG.Modules.Fixed.ProgramViewModel>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Home_unlock_reset_send_expected_commands()
    {
        var settings = MakeSettings();
        var grbl = new RecordingGrbl();
        var vm = new MainViewModel(grbl, settings, MakeProvider(settings));

        vm.HomeCommand.Execute(null);
        vm.UnlockCommand.Execute(null);
        vm.ResetCommand.Execute(null);

        Assert.Equal(["$H", "$X"], grbl.Lines);
        Assert.Equal([GrblRealtime.Reset], grbl.Realtime);
    }

    [Fact]
    public void Check_command_sends_dollar_C()
    {
        var settings = MakeSettings();
        var grbl = new RecordingGrbl();
        var vm = new MainViewModel(grbl, settings, MakeProvider(settings));

        vm.CheckCommand.Execute(null);

        Assert.Equal(["$C"], grbl.Lines);
    }

    [Fact]
    public void Signal_strip_gates_optional_signals_on_controller_report()
    {
        // A controller that reports NO optional signals (classic grbl, $I without
        // [SIGNALS:]/[OPT:]+) shows only axis limits + the always-on H/S/R/P set —
        // mirroring ioSender, which hides door/e-stop/motor LEDs it can't drive.
        var settings = MakeSettings();
        var loaded = settings.Load();
        loaded.DemoAxes = 3;
        settings.Save(loaded);
        var grbl = new RecordingGrbl(); // Capabilities = Unknown -> OptionalSignals = Off
        var vm = new MainViewModel(grbl, settings, MakeProvider(settings));

        // 3 axis/limit LEDs + always-on H/S/R/P; no optional LEDs.
        Assert.Equal(["X", "Y", "Z", "H", "S", "R", "P"],
            vm.SignalIndicators.Select(s => s.Letter));
        Assert.DoesNotContain(vm.SignalIndicators, s => s.Flag == CNC.Core.Signals.SafetyDoor);
        Assert.DoesNotContain(vm.SignalIndicators, s => s.Flag == CNC.Core.Signals.EStop);
        Assert.DoesNotContain(vm.SignalIndicators, s => s.Flag == CNC.Core.Signals.MotorFault);

        // The grouped collections split axes (left) from controls (right).
        Assert.Equal(["X", "Y", "Z"], vm.AxisSignalIndicators.Select(s => s.Letter));
        Assert.Equal(["H", "S", "R", "P"], vm.ControlSignalIndicators.Select(s => s.Letter));
    }

    [Fact]
    public void Signal_strip_shows_optional_signals_the_controller_reports()
    {
        // A grblHAL board reporting door + e-stop in $I gains those LEDs.
        var settings = MakeSettings();
        var subject = new System.Reactive.Subjects.BehaviorSubject<MachineState>(
            new MachineState(3));
        var grbl = new BehaviorGrbl(subject);
        var vm = new MainViewModel(grbl, settings, MakeProvider(settings));

        subject.OnNext(new MachineState(3)
        {
            OptionalSignals = CNC.Core.Signals.SafetyDoor | CNC.Core.Signals.EStop,
            Signals = CNC.Core.Signals.SafetyDoor | CNC.Core.Signals.Probe,
        });

        var door = vm.SignalIndicators.Single(s => s.Flag == CNC.Core.Signals.SafetyDoor);
        var estop = vm.SignalIndicators.Single(s => s.Flag == CNC.Core.Signals.EStop);
        var probe = vm.SignalIndicators.Single(s => s.Flag == CNC.Core.Signals.Probe);
        var motorFault = vm.SignalIndicators.SingleOrDefault(s => s.Flag == CNC.Core.Signals.MotorFault);
        Assert.True(door.IsActive);
        Assert.True(probe.IsActive);
        Assert.False(estop.IsActive); // present (reported) but not tripped
        Assert.Null(motorFault);      // never reported -> LED not rendered

        // Reported optional signals land in the control group, not the axis group.
        Assert.All(vm.AxisSignalIndicators, s => Assert.Contains(s.Flag, new[]
            { CNC.Core.Signals.LimitX, CNC.Core.Signals.LimitY, CNC.Core.Signals.LimitZ }));
        Assert.Contains(vm.ControlSignalIndicators, s => s.Flag == CNC.Core.Signals.SafetyDoor);
    }

    [Fact]
    public void Signal_strip_in_demo_shows_axes_and_HSRPDE_only()
    {
        // Demo reports only the signals it can simulate (door + e-stop), so the
        // strip is axis LEDs + always-on H/S/R/P + D/E — motor warning/fault,
        // block delete and optional stop never appear as dead lamps.
        var settings = MakeSettings();
        var loaded = settings.Load();
        loaded.DemoAxes = 4;
        settings.Save(loaded);
        var vm = new MainViewModel(new DemoGrblService(loaded), settings, MakeProvider(settings));

        Assert.Equal(["X", "Y", "Z", "A", "H", "S", "R", "P", "D", "E"],
            vm.SignalIndicators.Select(s => s.Letter));
        Assert.Equal(["X", "Y", "Z", "A"], vm.AxisSignalIndicators.Select(s => s.Letter));
        Assert.Equal(["H", "S", "R", "P", "D", "E"], vm.ControlSignalIndicators.Select(s => s.Letter));
        Assert.DoesNotContain(vm.SignalIndicators, s => s.Flag == CNC.Core.Signals.MotorFault);
        Assert.DoesNotContain(vm.SignalIndicators, s => s.Flag == CNC.Core.Signals.BlockDelete);
    }

    [Fact]
    public void Alarm_state_shows_the_code_and_human_description()
    {
        var settings = MakeSettings();
        var subject = new System.Reactive.Subjects.BehaviorSubject<MachineState>(
            new MachineState(3) { Status = "Idle" });
        var vm = new MainViewModel(new AlarmGrbl(subject), settings, MakeProvider(settings));

        subject.OnNext(new MachineState(3) { Status = "Alarm:12", AlarmCode = 12 });

        Assert.Equal("ALARM:12", vm.MachineStateDisplay);
        Assert.Contains("Limit switch engaged", vm.MachineStateTooltip);
        Assert.Contains("ALARM:12", vm.Status);
        Assert.Contains("Limit switch engaged", vm.Status);
    }

    private sealed class AlarmGrbl(BehaviorSubject<MachineState> state) : IGrblService
    {
        public bool IsConnected => true;
        public IObservable<MachineState> State => state;
        public ControllerCapabilities Capabilities => ControllerCapabilities.Full;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    private sealed class BehaviorGrbl(BehaviorSubject<MachineState> state) : IGrblService
    {
        public bool IsConnected => true;
        public IObservable<MachineState> State => state;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    private sealed class SessionGrbl(BehaviorSubject<MachineState> state) : IGrblService
    {
        public bool IsConnected => true;
        public IObservable<MachineState> State => state;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        // Never completes: the streaming session stays open (SendProgramLineAsync's
        // default awaits this task) so the test can inspect the cycle bar mid-run.
        public Task SendAsync(string line) =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        public void SendRealtime(byte code) { }
    }

    /// <summary>A session that can be ended: program lines wait on <see cref="Release"/>.</summary>
    private sealed class ReleasableSessionGrbl(BehaviorSubject<MachineState> state, List<string> sent) : IGrblService
    {
        private readonly TaskCompletionSource<string> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsConnected => true;
        public IObservable<MachineState> State => state;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) { sent.Add(line); return Task.CompletedTask; }
        public void SendRealtime(byte code) { }
        public Task<string> SendProgramLineAsync(string line, CancellationToken ct = default)
        {
            sent.Add(line);
            return _reply.Task;
        }
        public void Release() => _reply.TrySetResult("ok");
    }

    [Fact]
    public async Task Mdi_is_disabled_while_a_program_runs_and_re_enabled_when_it_ends()
    {
        // ioSender's MDIControl is IsEnabled = !IsJobRunning: G-code typed into MDI
        // during a run would be queued between program blocks.
        var settings = MakeSettings();
        var subject = new BehaviorSubject<MachineState>(new MachineState());
        var grbl = new ReleasableSessionGrbl(subject, []);
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<SenderNG.Modules.Fixed.ProgramViewModel>();
        var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);

        vm.MdiInput = "G0 X1";
        Assert.True(vm.CanSendMdi);
        Assert.True(vm.SendMdiCommand.CanExecute(null));

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0");
        vm.CycleStartCommand.Execute(null);
        Assert.True(program.IsRunning);

        Assert.False(vm.CanSendMdi);
        Assert.False(vm.SendMdiCommand.CanExecute(null));

        // Execute() bypasses CanExecute: the guard must refuse without consuming the text.
        vm.SendMdiCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal("MDI is disabled while a program is running", vm.Status);
        Assert.Equal("G0 X1", vm.MdiInput);

        grbl.Release();
        await WaitUntil(() => !program.IsRunning);

        Assert.True(vm.CanSendMdi);
        Assert.True(vm.SendMdiCommand.CanExecute(null));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !condition())
            await Task.Delay(20);
    }

    [Fact]
    public void Cycle_bar_gates_follow_the_session_state()
    {
        var settings = MakeSettings();
        var subject = new BehaviorSubject<MachineState>(new MachineState());
        var grbl = new SessionGrbl(subject);
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<SenderNG.Modules.Fixed.ProgramViewModel>();
        var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);

        var program = provider.GetRequiredService<SenderNG.Modules.Fixed.ProgramViewModel>();
        program.LoadGCode("G0 X0");

        // Rewind is a local row reset: without an active session the machine
        // state never blocks it (Hold/Run from MDI are unrelated to the program).
        subject.OnNext(new MachineState { Status = "Hold" });
        Assert.True(vm.RewindCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null)); // machine Held regardless of session
        Assert.False(vm.FeedHoldCommand.CanExecute(null)); // no session to pause
        subject.OnNext(new MachineState { Status = "Run" });
        Assert.True(vm.RewindCommand.CanExecute(null));
        Assert.True(vm.FeedHoldCommand.CanExecute(null)); // raw byte fallback for MDI runs
        subject.OnNext(new MachineState { Status = "Idle" });

        // Start: session opens and stays active (the stub never answers).
        Assert.True(vm.CycleStartCommand.CanExecute(null));
        vm.CycleStartCommand.Execute(null);

        Assert.False(vm.RewindCommand.CanExecute(null));     // session running
        Assert.False(vm.CycleStartCommand.CanExecute(null)); // already running
        Assert.True(vm.FeedHoldCommand.CanExecute(null));    // running -> Hold available
        Assert.True(vm.StopCommand.CanExecute(null));        // running session -> controlled Stop

        subject.OnNext(new MachineState { Status = "Hold" }); // feed-held => session paused
        Assert.True(vm.CycleStartCommand.CanExecute(null)); // resume
        Assert.True(vm.StopCommand.CanExecute(null));       // Stop while Held (ends the session)
        Assert.False(vm.FeedHoldCommand.CanExecute(null));  // already paused

        subject.OnNext(new MachineState { Status = "Run" }); // resumed, moving
        Assert.False(vm.CycleStartCommand.CanExecute(null));
        Assert.True(vm.FeedHoldCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null));       // run active -> controlled Stop
    }
}
