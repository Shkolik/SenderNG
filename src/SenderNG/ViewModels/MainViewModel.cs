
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

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using CNC.GCode;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Localization;
using SenderNG.Modules.Fixed;
using SenderNG.Services;
using SenderNG.Services.Updates;
using SenderNG.Core.Updates;
using SenderNG.ViewModels;
using SenderNG.Core.Commands;
using SenderNG.Core.Modules;
using SenderNG.Core.Services;

namespace SenderNG.ViewModels;

/// <summary>
/// One LED in the signals strip: a colored dot above a letter, lit when the
/// controller's current status report raises the tracked <see cref="Flag"/>.
/// Mirrors ioSender's SignalControl (axis/limit LEDs on the left, machine
/// control signals — probe, safety door, e-stop, hold, cycle start, reset —
/// to the right). <see cref="ToolTip"/> names the signal for mouseover.
/// </summary>
public sealed class SignalIndicator : ViewModelBase
{
    private bool _isActive;
    public SignalIndicator(string letter, CNC.Core.Signals flag, string toolTip)
    {
        Letter = letter;
        Flag = flag;
        ToolTip = toolTip;
    }

    public string Letter { get; }
    public CNC.Core.Signals Flag { get; }
    public string ToolTip { get; }
    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }
}

public sealed record CenterTab(IModule Module, object? View, string Name);

public sealed record ModuleView(IModule Module, object? View, string Name);

public sealed record NamedModule(IModule Module, string Name);

public sealed record MenuEntry(string Header, ICommand Command, object? Parameter);

public class MainViewModel : ViewModelBase, IDisposable, IProgramHost
{
    private readonly IServiceProvider _services;
    private readonly SettingsService _settingsService;
    private readonly IComPortService? _comPorts;
    private readonly IFileDialogService? _fileDialogs;
    private readonly IDialogService? _dialogs;
    private readonly List<IGCodeFileHandler> _fileHandlers;
    private readonly Func<IModule, object>? _viewFactory;
    private readonly Dictionary<IModule, object> _moduleViews = new();
    /// <summary>Last sequence <see cref="CenterTabs"/> handed out. The getter
    /// rebuilds every read and returns this instance while the result still
    /// value-equals it (module ref, cached view ref, localized name), so a
    /// settings-save or locale-change notification with no visible effect does
    /// not give the TabControl a new sequence to rebind containers for — that
    /// re-parenting tore the plotter's GL scene down and rebuilt it against
    /// grid-default bounds (checkpoint-3 "zoom jump to default").</summary>
    private CenterTab[]? _centerTabsCache;
    private bool _isDemo;
    private IGrblService _grbl;
    private readonly CNC.Core.GrblInfoState _info;
    private string _status = string.Empty;
    /// <summary>error:&lt;n&gt; currently shown in the status bar, and when it
    /// arrived. Cleared once the controller reports Idle after a short grace
    /// period so a transient command rejection doesn't linger for the session.</summary>
    private string? _transientError;
    private DateTime _transientErrorAt;
    /// <summary>Pending auto-clear for an informational status ("Home sent",
    /// "MDI: …", "Saved …"); restarted on every new Status value.</summary>
    private CancellationTokenSource? _statusClearCts;
    private bool _isConnected;
    private RealGrblService? _networkService;
    private EventHandler? _connectionChangedHandler;
    private IModule? _selectedModule;
    private object? _currentModuleView;
    private string _mdiInput = string.Empty;
    private int _mdiHistoryIndex;
    private string _machineState = "Idle";
    private bool _isMpgLocked;

    // Controller-driven file job (grblHAL SD plugin): the file and percent the
    // controller reports while it streams from its own storage. Non-null means the
    // sender is an OBSERVER — see IsControllerJobActive.
    private string? _controllerJobFile;
    private double? _controllerJobProgress;
    private int? _alarmCode;
    private string? _currentFileName;
    private IBrush _stateBrush = new SolidColorBrush(Color.Parse("#ffe8a0"));
    private IBrush _stateForeground = Brushes.Black;
    private IDisposable? _stateSubscription;
    private IDisposable? _linesSubscription;
    private IDisposable? _workParametersSubscription;
    private WorkParameters? _latestWorkParameters;
    private int _signalAxisCount = -1;
    private CNC.Core.Signals _signalOptionalSignals = CNC.Core.Signals.Off;
    private readonly ProgramViewModel? _program;
    private readonly Modules.Plugins.MacroViewModel? _macros;
    private readonly SenderNG.Core.Localization.LocalizationService? _localization;
    private readonly System.Diagnostics.Stopwatch _runStopwatch = new();
    private bool _isRunning;
    private bool _disposed;
    private readonly Func<WorkParameters?>? _workParametersProvider;
    private readonly IUpdateService? _updates;
    private readonly IUpdateInstaller? _installer;
    private readonly Action? _shutdownForUpdate;
    private readonly IUpdateLog? _updateLog;
    private bool _checkingForUpdates;
    private bool _installingUpdate;
    private UpdateInfo? _startupUpdate;
    private readonly StatusSink? _statusSink;
    private readonly Action<string>? _statusSinkHandler;
    /// <summary>The machine-kinematics seam (registered by <c>HostSetup</c>). Null in
    /// minimal test hosts, where <see cref="CurrentKinematics"/> resolves the active
    /// profile directly.</summary>
    private readonly IMachineKinematicsProvider? _kinematics;

    // Load-time tool-change question: the shell card is the UI, this is its answer.
    private TaskCompletionSource<CNC.Core.Services.ToolChangeLoadChoice?>? _toolChangeAnswer;
    // One load at a time: two overlapping gates would overwrite the single
    // tool-change prompt slot and leave one caller waiting forever.
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _isLoadPromptVisible;
    private string _loadPromptFileName = string.Empty;
    private int _loadPromptCount;
    private bool _rememberToolChangeChoice;

    public MainViewModel(
        IGrblService grbl,
        SettingsService settings,
        IServiceProvider services,
        IEnumerable<IModule>? modules = null,
        IComPortService? comPorts = null,
        Func<IModule, object>? viewFactory = null,
        IFileDialogService? fileDialogs = null,
        IDialogService? dialogs = null,
        StatusSink? statusSink = null,
        CNC.Core.GrblInfoState? info = null,
        IUpdateService? updates = null,
        IUpdateInstaller? installer = null,
        Action? shutdownForUpdate = null,
        IUpdateLog? updateLog = null)
    {
        ArgumentNullException.ThrowIfNull(grbl);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(services);

        _info = info ?? CNC.Core.GrblInfo.Current;
        _grbl = grbl;
        _settingsService = settings;
        SettingsService = settings;
        _services = services;
        _kinematics = services.GetService<IMachineKinematicsProvider>();
        _comPorts = comPorts;
        _fileDialogs = fileDialogs;
        _dialogs = dialogs;
        _updates = updates;
        _installer = installer;
        _shutdownForUpdate = shutdownForUpdate;
        _updateLog = updateLog;
        _viewFactory = viewFactory;
        // IErrorReporter.Status(text) → status bar (plugins report, the host
        // surfaces — see ModuleErrorReporter).
        if (statusSink is not null)
        {
            _statusSink = statusSink;
            _statusSinkHandler = message => UiThread.Post(() => Status = message);
            statusSink.Sink = _statusSinkHandler;
        }
        _localization = services.GetService<SenderNG.Core.Localization.LocalizationService>();
        if (_localization is not null)
            _localization.Changed += OnLocaleChanged;
        _isDemo = ResolveInner(grbl) is DemoGrblService;
        _isConnected = grbl.IsConnected;
        // Console's status-poll preferences (global.json) apply to the real
        // transport as soon as the shell is built; re-applied on connect and
        // when App Settings saves (SettingsService.Changed).
        ApplyPollIntervals();

        // Tolerant resolve: unit tests construct MainViewModel with a minimal provider.
        var droVm = _services.GetService<Modules.Fixed.DroViewModel>();
        DroContent = new DroView { DataContext = droVm };
        _macros = _services.GetService<Modules.Plugins.MacroViewModel>();
        // A macro refusal usually happens with the macro panel closed (F-key), so
        // mirror it to the always-visible status bar instead of only that panel.
        if (_macros is not null)
            _macros.PropertyChanged += OnMacrosPropertyChanged;

        foreach (var module in modules ?? Enumerable.Empty<IModule>())
            Modules.Add(module);
        // File-format handlers are modules implementing IGCodeFileHandler — the
        // app knows only the contract; no handler module, no extra filters.
        _fileHandlers = Modules.OfType<IGCodeFileHandler>().ToList();

        Modules.CollectionChanged += OnModulesChanged;

        // Seed dynamic signals from initial state (DemoAxes) so UI shows X0 Y0 without connecting
        // Use settings DemoAxes as fallback; live State subscription will correct it immediately if BehaviourSubject replays
        var seedAxes = _settingsService.Load().DemoAxes;
        seedAxes = Math.Clamp(seedAxes, 1, _info.AxisLetters.Length);
        RebuildSignalStrip(seedAxes, _grbl.Capabilities.OptionalSignals);

        // Recent files persist across sessions via global.json.
        foreach (var f in _settingsService.Global.RecentFiles)
            if (!string.IsNullOrWhiteSpace(f))
                RecentFiles.Add(f);

        ConnectCommand = new DelegateCommand(_ => _ = ShowConnectDialogAsync(), _ => !IsConnected && !IsDemo);
        DisconnectCommand = new DelegateCommand(_ => Disconnect(), _ => IsConnected || IsDemo);
        SelectModuleCommand = new DelegateCommand(p =>
        {
            if (p is IModule m && SelectedModule == m)
                SelectedModule = null; // clicking the open flyout button toggles it closed
            else
                SelectedModule = p as IModule;
        });
        SendMdiCommand = new DelegateCommand(_ => _ = SendMdiAsync(), _ => !string.IsNullOrWhiteSpace(MdiInput) && CanSendMdi);
        OpenFileCommand = new DelegateCommand(_ => _ = OpenFileAsync());
        SaveFileCommand = new DelegateCommand(_ => _ = SaveFileAsync(), _ => HasProgram && !SessionActive);
        CloseFileCommand = new DelegateCommand(_ => CloseFile(), _ => HasProgram && !SessionActive);
        RotateProgramCommand = new DelegateCommand(_ => _ = RotateProgramAsync(), _ => HasProgram && !SessionActive);
        ArcsToLinesProgramCommand = new DelegateCommand(_ => _ = ArcsToLinesProgramAsync(), _ => HasProgram && !SessionActive);
        CompressProgramCommand = new DelegateCommand(_ => _ = CompressProgramAsync(), _ => HasProgram && !SessionActive);
        WrapProgramCommand = new DelegateCommand(_ => _ = WrapProgramAsync(CNC.Core.ViewModels.WrapDirection.Wrap), _ => HasProgram && !SessionActive);
        UnwrapProgramCommand = new DelegateCommand(_ => _ = WrapProgramAsync(CNC.Core.ViewModels.WrapDirection.Unwrap), _ => HasProgram && !SessionActive);
        SelectRecentCommand = new DelegateCommand(p => _ = LoadGCodeFileAsync(p as string));
        // Cycle bar — the only run controls (the program pane shows no transport
        // bar). The machine runs at most one streaming session at a time, so the
        // buttons are gated on the session state, not a parallel machine-level
        // state machine: Start = run (idle program) / resume (paused session),
        // Hold = pause the session, Stop = controlled stop while a run is active
        // (Run or Hold) — grblHAL 0x19, classic reset 0x18 — ending the session so
        // it never resumes. Rewind = local rewind. Without a loaded program they fall back to raw realtime bytes
        // (classic 0x7E/0x21/0x18, grblHAL compatible) for MDI runs; the remaining
        // machine-state checks only cover that no-program fallback. Buttons stay
        // visible — enablement (CanExecute) is what changes.
        CycleStartCommand = new DelegateCommand(_ => _ = CycleStartAsync(),
            _ => !IsMpgLocked && IsConnected && (IsControllerJobActive
                ? IsMachineState("Hold") // observed handler job: resume only
                : SessionPaused || (HasProgram && !SessionActive)
                    || (!HasProgram && (IsMachineState("Run") || IsMachineState("Hold")))));
        // A file job reports Idle between blocks, so the cycle bar keys off the
        // job indicator (SdStreamFile), not the status word: hold applies until
        // the controller reports Hold, stop applies for the whole job.
        FeedHoldCommand = new DelegateCommand(_ => FeedHold(),
            _ => !IsMpgLocked && ((SessionActive && !SessionPaused)
                || (_program?.IsRunning != true && IsMachineState("Run"))
                || (IsControllerJobActive && !IsMachineState("Hold"))));
        StopCommand = new DelegateCommand(_ => StopMachine(),
            _ => !IsMpgLocked && (IsMachineState("Hold") || IsMachineState("Run") || SessionActive
                || IsControllerJobActive));
        RewindCommand = new DelegateCommand(_ => Rewind(),
            _ => !IsMpgLocked && HasProgram && !SessionActive && !IsControllerJobActive);

        // Load-time tool-change question (the shell card). Answering completes the
        // await in the open-file flow; Cancel is null so the file stays closed.
        LoadPromptProceedCommand = new DelegateCommand(_ => AnswerToolChangeLoad(CNC.Core.Services.ToolChangeLoadChoice.Proceed), _ => !IsMpgLocked);
        LoadPromptConvertCommand = new DelegateCommand(_ => AnswerToolChangeLoad(CNC.Core.Services.ToolChangeLoadChoice.Convert), _ => !IsMpgLocked);
        LoadPromptCancelCommand = new DelegateCommand(_ => AnswerToolChangeLoad(null), _ => !IsMpgLocked);
        // Card Stop: a soft stop — end the run and release the pause hold, leaving the
        // machine where it stands (no reset, no position loss).
        PromptStopCommand = new DelegateCommand(_ => _ = PromptStopAsync(),
            _ => !IsMpgLocked && _program is { IsToolChangePromptVisible: true });
        // Status bar buttons (ioSender semantics): Home -> $H, Unlock -> $X, Reset -> realtime 0x18.
        HomeCommand = new DelegateCommand(_ => _ = SendLineAsync("$H", "Home"),
            _ => !IsMpgLocked && !IsControllerJobActive);
        UnlockCommand = new DelegateCommand(_ => _ = SendLineAsync("$X", "Unlock"),
            _ => !IsMpgLocked && !IsControllerJobActive);
        // Check toggles grbl check mode ($C): a dry run that verifies g-code and
        // simulates motion without moving the machine. Enabled only when connected.
        CheckCommand = new DelegateCommand(_ => _ = SendLineAsync("$C", "Check mode toggle"),
            _ => !IsMpgLocked && IsConnected && !IsControllerJobActive);
        ResetCommand = new DelegateCommand(_ => SendRealtime(GrblRealtime.Reset, "Reset"), _ => !IsMpgLocked);
        MdiHistoryPrevCommand = new DelegateCommand(_ => MdiHistoryPrev());
        MdiHistoryNextCommand = new DelegateCommand(_ => MdiHistoryNext());
        // The Machine settings menu entry opens App Settings on the Profiles leaf.
        MachineSettingsCommand = new DelegateCommand(_ => _ = ShowAppSettingsAsync(profiles: true));
        OpenMenuModuleCommand = new DelegateCommand(p => _ = OpenMenuModuleAsync(p as IModule));
        AboutCommand = new DelegateCommand(_ => _ = ShowAboutAsync());
        CheckForUpdatesCommand = new DelegateCommand(_ => _ = CheckForUpdatesAsync(),
            _ => _updates is not null && _settingsService.Global.UpdatesEnabled &&
                 !_checkingForUpdates && !_installingUpdate);
        InstallAvailableUpdateCommand = new DelegateCommand(_ => _ = InstallUpdateAsync(_startupUpdate),
            _ => _startupUpdate is not null && _installer is not null &&
                 _settingsService.Global.UpdatesEnabled && !_installingUpdate);
        _mdiHistoryIndex = MdiHistory.Count;

        // Cycle bar Start/Rewind enablement follows the loaded program rows; the
        // status bar block counter follows live row statuses, and run messages
        // surface on the status bar.
        _program = _services.GetService<ProgramViewModel>();
        if (_program is not null)
        {
            _program.ProgramRows.CollectionChanged += OnProgramRowsCollectionChanged;
            _program.RowsChanged += OnProgramRowsChanged;
            _program.PropertyChanged += OnProgramPropertyChanged;
        }

        // State indicator: subscribe to grbl State and expose MachineState + StateBrush (RUN green #c8e8c8, IDLE yellow #ffe8a0, ALARM red #e04545, Height 28)
        // Also drives dynamic Signals panel (AxisSignals + ProbeActive) from MachineState.NumAxes / Signals
        _stateSubscription = _grbl.State.Subscribe(s => UiThread.Post(() => ApplyState(s)));

        // Command replies: surface a bare "error:<n>" line (which also shows in the
        // console) as an actionable status-bar message, e.g. error:79 on grblHAL
        // means a critical alarm (e-stop/hard limit) is blocking unlock/motion.
        _linesSubscription = _grbl.ReceivedLines.Subscribe(line =>
        {
            if (TryDescribeError(line, out var message))
                UiThread.Post(() => Status = message);
        });

        // Keep the latest work-parameters snapshot and feed it to the emulator
        // (Machine.WorkParametersProvider): G-code limits / bounding-box math then
        // starts from the controller's real coordinate systems, G28/G30, tools and
        // probe data instead of an empty table. The snapshot is immutable by
        // convention, so the closure always sees a consistent value.
        _workParametersSubscription = _grbl.WorkParametersChanges.Subscribe(wp => UiThread.Post(() => _latestWorkParameters = wp));
        _workParametersProvider = () => _latestWorkParameters;
        CNC.Core.Machine.WorkParametersProvider = _workParametersProvider;

        // Connection state drives the "NOT CONNECTED" indicator and status bar.
        _connectionChangedHandler = OnConnectionChanged;
        _grbl.ConnectionChanged += _connectionChangedHandler;

        // Seeded defaults: the app starts disconnected and makes that obvious.
        Status = LocText.Resolve("app.msg.chooseController", "Not connected — choose a controller via Connect (Serial, Network or Demo)");

        // Status-bar values track live settings (jog step) and program state changes;
        // live-apply visibility/mode changes, since the AppSettings dialog saves and
        // then raises Changed. Subscribed once, here: Dispose removes exactly one.
        _settingsService.Changed += OnSettingsChanged;
        // A machine swap invalidates the loaded program (different geometry ⇒
        // limits/jog semantics differ), so MainViewModel clears it on switch.
        _settingsService.ProfileSwitched += OnProfileSwitched;
        // A restore rewrites every settings file while this instance keeps the
        // pre-restore graph and stops writing, so the restored files only take
        // effect on restart — the operator needs to be told that.
        _settingsService.RestorePendingChanged += OnRestorePendingChanged;
        OnPropertyChanged(nameof(StatusBarJogStep));
        Hotkeys = _services.GetService<HotkeyService>();
        RegisterHotkeys();
    }

    /// <summary>Registers built-in run/MDI actions, then every module-provided
    /// <see cref="IHotkeyActionProvider"/>, linking each action's default gesture
    /// from its module's <see cref="IModule.HotKeys"/> declaration by ActionId.</summary>
    private void RegisterHotkeys()
    {
        var hotkeys = Hotkeys;
        if (hotkeys is null)
            return;

        void Builtin(string id, string label, ICommand command, string gesture)
            => hotkeys.RegisterAction(new CommandHotkeyAction(
                id,
                Resolve($"app.hotkeys.{id}", label),
                $"app.hotkeys.{id}",
                () => command.Execute(null),
                () => command.CanExecute(null)), gesture);

        Builtin("cycle.start", "Cycle start", CycleStartCommand, "Alt+R");
        Builtin("cycle.hold", "Feed hold", FeedHoldCommand, "Space");
        Builtin("cycle.stop", "Stop", StopCommand, "Alt+S");
        Builtin("cycle.rewind", "Rewind", RewindCommand, "");
        Builtin("home", "Home", HomeCommand, "Ctrl+H");
        Builtin("unlock", "Unlock", UnlockCommand, "Ctrl+U");
        Builtin("reset", "Reset", ResetCommand, "Ctrl+Shift+R");
        Builtin("check", "Check mode", CheckCommand, "");

        hotkeys.RegisterAction(new CommandHotkeyAction(
            "mdi.focus",
            Resolve("app.hotkeys.mdi.focus", "MDI focus"),
            "app.hotkeys.mdi.focus",
            () => FocusMdiRequested?.Invoke(this, EventArgs.Empty)), "Ctrl+M");

        foreach (var module in Modules)
        {
            if (module is not IHotkeyActionProvider provider)
                continue;
            try
            {
                foreach (var action in provider.CreateHotkeyActions(_services))
                {
                    var defaultGesture = module.HotKeys
                        .FirstOrDefault(h => h.ActionId == action.ActionId)?.Gesture ?? string.Empty;
                    hotkeys.RegisterAction(action, defaultGesture);
                }
            }
            catch (Exception ex)
            {
                Status = LocText.Format("app.msg.hotkeyModuleFailed", "{0} hotkeys failed: {1}", module.Name, ex.Message);
            }
        }
    }

    private void OnProfileSwitched(string profileId)
    {
        UiThread.Post(() =>
        {
            UnloadProgram();
            Status = LocText.Format("app.msg.profileSwitched", "Profile switched: {0}", profileId);
            OnSettingsChanged();
        });
    }

    /// <summary>Raised once by the settings service after an app-settings restore
    /// wrote the archive over the live files: the restored settings can only be
    /// applied by restarting, so say so instead of leaving frozen saves unexplained.</summary>
    private void OnRestorePendingChanged()
    {
        Status = LocText.Resolve("appSettings.backup.restartRequired",
            "Settings were restored — restart SenderNG to apply them.");
    }

    /// <summary>
    /// Saves the loaded program's text (File → Save / toolbar Save, Ctrl+S).
    /// Save As is the default action: with no editor there is no dirty document
    /// to persist, so overwriting the source file is never implied — a
    /// converter or transform must not silently rewrite the `.drl`/.nc it came
    /// from. The picker pre-fills the current file name, so overwriting in
    /// place is one accept-click away; a new name/location is an explicit
    /// choice. A successfully picked path becomes the program's home (window
    /// title, next prefill). When an editor lands (dirty flag), quick Save —
    /// direct overwrite of the home file — can return.
    /// </summary>
    private async Task SaveFileAsync()
    {
        if (!HasProgram || SessionActive)
            return;
        if (_fileDialogs is null)
        {
            Status = LocText.Resolve("app.msg.saveNoDialog", "Save: no dialog service available");
            return;
        }

        var text = _program?.LoadedText;
        if (text is null)
            return;

        var path = await _fileDialogs.SaveFileAsync(
            "Save G-code file",
            CurrentFileName ?? "program.nc",
            "G-code (*.nc;*.ngc;*.gcode;*.gco;*.tap)|*.nc;*.ngc;*.gcode;*.gco;*.tap",
            "All files|*.*");
        if (string.IsNullOrWhiteSpace(path))
            return; // cancelled

        try
        {
            await File.WriteAllTextAsync(path, text);
            CurrentFileName = Path.GetFileName(path);
            Status = LocText.Format("app.msg.saved", "Saved {0}", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.saveFailed", "Save failed: {0}", ex.Message);
            if (_fileDialogs is not null)
                await _fileDialogs.ShowErrorAsync("Save failed", ex.Message);
        }
    }

    /// <summary>Unloads the loaded program (rows, limits panel, title suffix) —
    /// shared by File → Close and the machine-profile switch (a different
    /// geometry invalidates the loaded program's limits and jog semantics).</summary>
    private void UnloadProgram()
    {
        _program?.ClearProgram();
        HasProgramLimits = false;
        CurrentFileName = null;
    }

    private void CloseFile()
    {
        if (!HasProgram || SessionActive)
            return;
        var fileName = CurrentFileName;
        UnloadProgram();
        Status = LocText.Format("app.msg.closed", "Closed {0}", fileName ?? string.Empty);
    }

    /// <summary>
    /// Applies a token-level transform to the loaded program — the shared
    /// File → Transform path: parse the loaded text, run the transform, re-parse
    /// the result through the SAME engine gate that refuses bad files on Open
    /// (a transformed program that would fail while sending is never loaded),
    /// then swap it in. Limits and the status-bar counters rebuild from the new
    /// program. The source file on disk is never touched — the Save picker is
    /// the only write path (see <see cref="SaveFileAsync"/>).
    /// </summary>
    /// <param name="transform">Token transform (see <see cref="CNC.GCode.GCodeTransformers"/>).</param>
    /// <param name="successMessage">Status text; receives the result program and
    /// the pre-transform row count (for before/after summaries).</param>
    private async Task<bool> ApplyTransformAsync(
        Func<GCodeProgram, List<string>> transform,
        Func<GCodeProgram, int, string> successMessage)
    {
        var program = _program;
        var text = program?.LoadedText;
        if (program is null || string.IsNullOrEmpty(text))
            return false;

        var before = program.ProgramRows.Count;
        try
        {
            var parsed = GCodeProgram.Parse(text);
            if (parsed.HasErrors)
                throw new InvalidOperationException(string.Join(Environment.NewLine, parsed.Errors));

            var resultText = string.Join("\n", transform(parsed));
            var result = GCodeProgram.Parse(resultText);
            if (result.HasErrors)
                throw new InvalidOperationException(string.Join(Environment.NewLine, result.Errors));

            program.LoadProgram(result, resultText);
            HasProgramLimits = program.HasLimits;
            Status = successMessage(result, before);
            return true;
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.transformFailed", "Transform failed: {0}", ex.Message);
            if (_fileDialogs is not null)
                await _fileDialogs.ShowErrorAsync(
                    Resolve("app.transform.failedTitle", "Transform failed"), ex.Message);
            return false;
        }
    }

    /// <summary>File → Transform → Rotate…: angle in degrees (CCW-positive) +
    /// rotation origin. The origin defaults to the current DRO (work) position
    /// when connected — rotate about where the tool actually is.</summary>
    private async Task RotateProgramAsync()
    {
        if (!HasProgram || SessionActive)
            return;
        if (_dialogs is null)
        {
            Status = LocText.Resolve("app.msg.transformNoDialog", "Transform: no dialog service available");
            return;
        }

        var originX = 0d;
        var originY = 0d;
        var dro = _services.GetService<Modules.Fixed.DroViewModel>();
        if (dro is not null)
        {
            var x = dro.Axes.FirstOrDefault(a => a.Letter == "X");
            var y = dro.Axes.FirstOrDefault(a => a.Letter == "Y");
            originX = x?.Position ?? 0d;
            originY = y?.Position ?? 0d;
        }

        var vm = new CNC.Core.ViewModels.RotateProgramViewModel(originX, originY);
        var result = await _dialogs.ShowDialogAsync(
            Resolve("app.transform.rotate.title", "Rotate program"), vm);
        if (result != true)
            return;

        var angle = vm.Angle;
        var angleText = angle.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        await ApplyTransformAsync(
            p => GCodeTransformers.Rotate(p.Tokens, angle * Math.PI / 180d, vm.OriginX, vm.OriginY, p.Decimals),
            (_, _) => LocText.Format("app.msg.rotated", "Rotated by {0}°", angleText));
    }

    /// <summary>File → Transform → Arcs to lines…: chord tolerance for the
    /// G1 polyline approximation of arcs and splines.</summary>
    private async Task ArcsToLinesProgramAsync()
    {
        if (!HasProgram || SessionActive)
            return;
        if (_dialogs is null)
        {
            Status = LocText.Resolve("app.msg.transformNoDialog", "Transform: no dialog service available");
            return;
        }

        var vm = new CNC.Core.ViewModels.ArcsToLinesProgramViewModel();
        var result = await _dialogs.ShowDialogAsync(
            Resolve("app.transform.arcsToLines.title", "Arcs to lines"), vm);
        if (result != true)
            return;

        var tolerance = vm.Tolerance;
        await ApplyTransformAsync(
            p => GCodeTransformers.ArcsToLines(p.Tokens, tolerance, p.Decimals),
            (r, before) => LocText.Format("app.msg.arcsToLines", "Arcs to lines: {0} → {1} lines", before, r.Entries.Count));
    }

    /// <summary>File → Transform → Compress: canonical re-serialization. Comment
    /// handling comes from the active profile's Program settings (keep all /
    /// strip ';' remarks / strip all); modal motion words merge per the
    /// serializer's compress mode.</summary>
    private async Task CompressProgramAsync()
    {
        if (!HasProgram || SessionActive)
            return;
        var mode = ProgramConfigStore.Load(_settingsService.Load()).CompressCommentMode;
        await ApplyTransformAsync(
            p => GCodeTransformers.Compress(p.Tokens, mode),
            (r, before) => LocText.Format("app.msg.compressed", "Compressed: {0} → {1} lines", before, r.Entries.Count));
    }

    /// <summary>
    /// File → Transform → Wrap / Unwrap. Wrap remaps a linear axis (X/Y) onto a
    /// rotary one (A/B); Unwrap does the reverse. Both go through the shared
    /// <see cref="ApplyTransformAsync"/> gate; a localized precondition rejects
    /// programs with arcs/splines/drills before the engine throws, and a G95
    /// (units/rev) program is reported through the gate's own error path.
    /// </summary>
    private async Task WrapProgramAsync(CNC.Core.ViewModels.WrapDirection direction)
    {
        if (!HasProgram || SessionActive)
            return;
        if (_dialogs is null)
        {
            Status = LocText.Resolve("app.msg.transformNoDialog", "Transform: no dialog service available");
            return;
        }
        var kinematics = CurrentKinematics();
        if (kinematics.RotaryAxes.Count == 0)
        {
            var message = LocText.Resolve("app.transform.wrap.noRotaryAxis",
                "Wrap/unwrap needs a rotary axis (A/B) declared in the machine profile.");
            Status = message;
            if (_fileDialogs is not null)
                await _fileDialogs.ShowErrorAsync(Resolve("app.transform.failedTitle", "Transform failed"), message);
            return;
        }

        var vm = new CNC.Core.ViewModels.WrapProgramViewModel(direction, kinematics,
            letter => LocText.Format("app.transform.wrap.axisLabel", "{0}-axis", letter));
        var title = Resolve(
            direction == CNC.Core.ViewModels.WrapDirection.Wrap ? "app.transform.wrap.title" : "app.transform.unwrap.title",
            "Wrap / Unwrap");
        if (await _dialogs.ShowDialogAsync(title, vm) != true)
            return;
        // Defensive: the dialog disables OK for a non-positive diameter and only
        // offers axes that exist, so the guards below only fire on a forced close.
        if (vm.SourceAxis is null || vm.TargetAxis is null || vm.Diameter <= 0d)
            return;

        var program = _program;
        if (program is not null)
        {
            var parsed = GCodeProgram.Parse(program.LoadedText ?? string.Empty);
            if (!parsed.HasErrors && parsed.Tokens.Any(UnsupportedByWrap))
            {
                var message = LocText.Resolve("app.transform.wrap.arcsUnsupported",
                    "Wrap/unwrap does not support arcs, splines or canned cycles. Run Arcs to lines first.");
                Status = message;
                if (_fileDialogs is not null)
                    await _fileDialogs.ShowErrorAsync(Resolve("app.transform.failedTitle", "Transform failed"), message);
                return;
            }
        }

        var diameter = vm.Diameter;
        var mmPerDegree = diameter * Math.PI / 360d;
        var fromAxis = vm.SourceAxis.Index;
        var toAxis = vm.TargetAxis.Index;
        var wrap = direction == CNC.Core.ViewModels.WrapDirection.Wrap;
        var zShift = vm.Z0AtCenter ? (wrap ? diameter / 2d : -diameter / 2d) : 0d;
        var diameterText = diameter.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var header = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0} applied, diameter: {1}, {2}-axis to {3}-axis",
            wrap ? "Wrap" : "Unwrap",
            diameterText,
            kinematics.LetterFor(fromAxis),
            kinematics.LetterFor(toAxis));

        await ApplyTransformAsync(
            p => GCodeTransformers.AxisRemap(p.Tokens, fromAxis, toAxis, mmPerDegree, wrap, p.Decimals, zShift, header),
            (r, before) => wrap
                ? LocText.Format("app.msg.wrapped", "Wrapped: {0} → {1} lines", before, r.Entries.Count)
                : LocText.Format("app.msg.unwrapped", "Unwrapped: {0} → {1} lines", before, r.Entries.Count));
    }

    private static bool UnsupportedByWrap(GCodeToken token) =>
        token.Command is Commands.G2 or Commands.G3 or Commands.G5 or Commands.G5_1
            or Commands.G73 or Commands.G81 or Commands.G82 or Commands.G83
            or Commands.G85 or Commands.G86 or Commands.G89;

    /// <summary>The resolved machine for the wrap gate: the shared provider's snapshot
    /// when one is registered, else a direct resolve of the active profile (minimal
    /// test hosts). Either way "which axis is rotary" is an axis-kind fact, so a
    /// 4-axis foam profile with no rotary axis is correctly refused.</summary>
    private MachineKinematics CurrentKinematics() =>
        _kinematics?.Current
        ?? MachineKinematicsResolver.Resolve(_settingsService.Load(), _info.AxisLetters, _info.NumAxes);

    public SettingsService SettingsService { get; }

    /// <summary>Hosted DRO module view (per-axis position rows + zero buttons).</summary>
    public object DroContent { get; }

    public string DroHeader => Resolve("module.dro.name", "DRO");

    private string LocalizedModuleName(IModule m) =>
        _localization is null ? m.Name : ModuleNames.Localized(m, _localization);

    private string Resolve(string key, string fallback) =>
        _localization is null ? fallback : _localization.Resolve(key, fallback);

    private string LocalizedFormat(string key, string fallback, params object?[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, Resolve(key, fallback), args);

    public IGrblService Grbl
    {
        get => _grbl;
        private set
        {
            var previous = _grbl;
            if (SetField(ref _grbl, value))
            {
                _stateSubscription?.Dispose();
                _stateSubscription = _grbl.State.Subscribe(s => UiThread.Post(() => ApplyState(s)));

                _linesSubscription?.Dispose();
                _linesSubscription = _grbl.ReceivedLines.Subscribe(line =>
                {
                    if (TryDescribeError(line, out var message))
                        UiThread.Post(() => ShowTransientError(message));
                });

                _workParametersSubscription?.Dispose();
                _workParametersSubscription = _grbl.WorkParametersChanges.Subscribe(wp => UiThread.Post(() => _latestWorkParameters = wp));

                if (_connectionChangedHandler is not null)
                {
                    previous.ConnectionChanged -= _connectionChangedHandler;
                    _grbl.ConnectionChanged += _connectionChangedHandler;
                }
            }
        }
    }

    public bool IsDemo
    {
        get => _isDemo;
        private set
        {
            if (SetField(ref _isDemo, value))
            {
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(ShowDisconnect));
                (ConnectCommand as DelegateCommand)?.RaiseCanExecuteChanged();
                (DisconnectCommand as DelegateCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Whether the active controller connection is live (drives the state indicator).</summary>
    public bool IsConnected => _isConnected;

    /// <summary>Connect is available only when no controller is live: the toolbar plug disabled while running/demo.</summary>
    public bool CanConnect => !IsConnected && !IsDemo;

    /// <summary>Disconnect shows exactly when there is a live controller (or demo) to tear down.</summary>
    public bool ShowDisconnect => IsConnected || IsDemo;

    /// <summary>Status-bar block progress: executed/total sendable blocks of the
    /// loaded program (comments are not blocks — they stay in the grid but never
    /// enter the run counter, so a finished run reads N/N).</summary>
    public string StatusBarBlocks
    {
        get
        {
            if (_program is null || _program.SendableCount == 0)
                return LocText.Format("app.status.block", "Block: {0}/{1}", "--", "--");
            var exec = _program.ProgramRows.Count(r => r.Status == "\u2713");
            return LocText.Format("app.status.block", "Block: {0}/{1}", exec, _program.SendableCount);
        }
    }

    /// <summary>Status-bar run time — time elapsed since the current Run started.</summary>
    public string RunTime =>
        LocText.Format("app.status.runTime", "Run time: {0}", FormatElapsed(_runStopwatch.Elapsed));

    private static string FormatElapsed(TimeSpan t)
    {
        var s = (long)t.TotalSeconds;
        var h = s / 3600;
        var m = (s % 3600) / 60;
        var sec = s % 60;
        return h > 0 ? $"{h}:{m:D2}:{sec:D2}" : $"{m}:{sec:D2}";
    }

    /// <summary>Status-bar jog step — the active jog distance from the Jog module settings.</summary>
    public string StatusBarJogStep
    {
        get
        {
            var cfg = CNC.Core.Services.JogConfigStore.Load(_settingsService.Load());
            var step = cfg.Distances.Length == 0 ? 0.0
                : cfg.Distances[Math.Clamp(cfg.DistanceIndex, 0, cfg.Distances.Length - 1)];
            return LocText.Format("app.status.jogStep", "Jog step: {0}",
                step.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Window title: <c>SenderNG (&lt;connection status and target&gt;) - &lt;loaded program&gt;</c>.
    /// The target is the serial port, network endpoint or demo; the program suffix
    /// is omitted when no file is loaded.</summary>
    public string Title
    {
        get
        {
            var status = !IsConnected
                ? Resolve("app.state.notConnected", "NOT CONNECTED")
                : IsDemo
                    ? Resolve("app.title.demo", "DEMO mode")
                    : LocalizedFormat("app.title.connected", "connected {0}", Grbl.ConnectionId);
            return $"SenderNG ({status}){FileTitleSuffix}";
        }
    }

    // ---- tool-change cards: the run pause and the load-time question ----

    /// <summary>True while grblHAL reports that the pendant owns controller input.
    /// Drives the blocking overlay and the command/input gates; never sends anything.</summary>
    public bool IsMpgLocked => _isMpgLocked;

    /// <summary>True while any full-window interaction lock is in front of the normal UI.
    /// Only the pendant lock suppresses the tool-change cards; an ordinary prompt keeps
    /// its own visibility and actions.</summary>
    public bool IsBlockingOverlayVisible => IsMpgLocked || IsRunPromptVisible || IsLoadPromptVisible;

    /// <summary>True while the run is parked at a tool change: the controller is in Hold
    /// and the line the streamer waits on is a program pause. Drives the shell card.
    /// MPG mode takes precedence without clearing the pending pause.</summary>
    public bool IsRunPromptVisible => IsConnected && !IsMpgLocked
        && _program is { IsToolChangePromptVisible: true };

    /// <summary>True when the card's pause is a tool change (a bare M0 pause has no tool).</summary>
    public bool RunPromptHasTool => _program?.PendingToolChange is { HasTool: true };

    /// <summary>"T2" for the card; empty when the CAM wrote no tool number (a plain pause).</summary>
    public string RunPromptTitle =>
        RunPromptHasTool ? $"T{_program!.PendingToolChange!.Tool}" : string.Empty;

    /// <summary>The CAM's own message for this change; a plain pause says so.</summary>
    public string RunPromptMessage =>
        _program?.PendingToolChange?.Message is { Length: > 0 } message
            ? message
            : LocText.Resolve("app.toolChange.pause", "Program pause");

    /// <summary>"2 of 5" — which change this is and how many the file has (empty for a plain pause).</summary>
    public string RunPromptProgress =>
        _program?.PendingToolChange is { Count: > 0 } prompt
            ? LocText.Format("app.toolChange.progress", "{0} of {1}", prompt.Index, prompt.Count)
            : string.Empty;

    /// <summary>
    /// The cycle bar's Start label, shared with the card's Resume button so the two can
    /// never disagree: "Resume" while the run is paused, "Cycle start" otherwise.
    /// </summary>
    public string CycleStartText => _program is { IsPaused: true } ||
                                    (IsControllerJobActive && IsMachineState("Hold"))
        ? LocText.Resolve("app.cycle.resume", "Resume")
        : LocText.Resolve("app.cycle.start", "Cycle start");

    /// <summary>True when the card must say that a routine follows the change.</summary>
    public bool HasRunPromptNote => IsRunPromptVisible && RunPromptHasTool && ToolSetterArmed;

    /// <summary>The card's third line: what happens automatically on resume.</summary>
    public string RunPromptNote => HasRunPromptNote
        ? LocText.Resolve("app.toolChange.tloNote", "Tool-length routine will run on resume")
        : string.Empty;

    /// <summary>Profile says the setter routine will run for this machine: enabled,
    /// usable numbers, and not an ATC (where the controller owns the change).</summary>
    private bool ToolSetterArmed
    {
        get
        {
            var profile = _settingsService.Load();
            if (profile.ToolChangeMode == CNC.Core.Services.ToolChangeMode.Native)
                return false;
            var config = CNC.Core.Services.ProgramConfigStore.Load(profile).ToToolSetter();
            return config.Enabled && config.IsValid;
        }
    }

    /// <summary>True while the load-time tool-change question is on screen. The awaiting
    /// question itself is kept while MPG mode is in front and returns when it releases.</summary>
    public bool IsLoadPromptVisible => !IsMpgLocked && _isLoadPromptVisible;

    public string LoadPromptHeadline => LocText.Format("app.toolChange.loadHeadline",
        "{0} tool change(s) in {1}", _loadPromptCount, _loadPromptFileName);

    public string LoadPromptBody => LocText.Resolve("app.toolChange.loadBody",
        "This controller may not support M6. Convert them to program pauses: the same job, paused at each tool for a manual change, valid on any grbl.");

    public string LoadPromptCheckHint => LocText.Resolve("app.toolChange.checkHint",
        "Proceeding sends M6 to the controller. Check ($C) first validates the file without moving the machine.");

    /// <summary>Remember the load answer in the machine profile (no question next time).</summary>
    public bool RememberToolChangeChoice
    {
        get => _rememberToolChangeChoice;
        set => SetField(ref _rememberToolChangeChoice, value);
    }

    private string FileTitleSuffix => string.IsNullOrEmpty(CurrentFileName) ? "" : $" - {CurrentFileName}";

    public string? CurrentFileName
    {
        get => _currentFileName;
        private set
        {
            if (SetField(ref _currentFileName, value))
                OnPropertyChanged(nameof(Title));
        }
    }

    public string Status
    {
        get => _status;
        private set
        {
            if (!SetField(ref _status, value))
                return;
            OnPropertyChanged(nameof(Message));
            ScheduleStatusClear(value);
        }
    }

    /// <summary>Informational statuses ("Home sent", "MDI: …", "Saved …") are
    /// transient: clear them a few seconds after they stop being the newest
    /// message. Persistent guidance ("Not connected", ALARM) is left alone; the
    /// error path has its own faster clear once the controller is Idle again.</summary>
    private void ScheduleStatusClear(string value)
    {
        _statusClearCts?.Cancel();
        _statusClearCts = null;

        if (string.IsNullOrEmpty(value) || !IsConnected)
            return;
        if (value.StartsWith("ALARM", StringComparison.OrdinalIgnoreCase))
            return;

        var cts = new CancellationTokenSource();
        _statusClearCts = cts;
        _ = Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ContinueWith(
            _ =>
            {
                UiThread.Post(() =>
                {
                    if (!ReferenceEquals(_statusClearCts, cts))
                        return;
                    _statusClearCts = null;
                    if (string.Equals(Status, value, StringComparison.Ordinal))
                        Status = string.Empty;
                });
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    /// <summary>Status-bar message — the live transient status/alarm line.</summary>
    public string Message => Status;

    public string MachineState
    {
        get => _machineState;
    }

    /// <summary>State indicator text: localized machine state (with the alarm/hold substate), or NOT CONNECTED.</summary>
    public string MachineStateDisplay
    {
        get
        {
            if (!IsConnected)
                return Resolve("app.state.notConnected", "NOT CONNECTED");

            var text = _machineState;
            var colon = text.IndexOf(':');
            var state = colon >= 0 ? text[..colon] : text;
            var suffix = colon >= 0 ? text[colon..] : string.Empty;
            var key = state.ToLowerInvariant() switch
            {
                "idle" => "app.state.name.idle",
                "run" => "app.state.name.run",
                "hold" => "app.state.name.hold",
                "alarm" => "app.state.name.alarm",
                "home" => "app.state.name.home",
                "jog" => "app.state.name.jog",
                "door" => "app.state.name.door",
                "check" => "app.state.name.check",
                "sleep" => "app.state.name.sleep",
                "tool" => "app.state.name.tool",
                _ => "app.state.name.unknown",
            };
            var label = Resolve(key, state.ToUpperInvariant());

            if (_alarmCode is > 0 && state.Equals("Alarm", StringComparison.OrdinalIgnoreCase)
                && suffix.Length == 0)
            {
                suffix = $":{_alarmCode}";
            }

            return label + suffix;
        }
    }

    /// <summary>Plain-language explanation shown when hovering the state label; null for normal states.</summary>
    public string? MachineStateTooltip
    {
        get
        {
            if (!IsConnected)
                return null;
            if (_alarmCode is > 0)
            {
                return LocalizedFormat(
                    "app.state.alarmTooltip", "ALARM:{0} — {1}",
                    _alarmCode.Value, DescribeAlarm(_alarmCode.Value));
            }
            return _machineState.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase)
                ? Resolve("app.msg.alarmNoCode",
                    "ALARM — controller needs attention; check the status, then unlock or home.")
                : null;
        }
    }

    public IBrush StateBrush => IsConnected ? _stateBrush : DisconnectedBrush;
    public IBrush StateForeground => IsConnected ? _stateForeground : Brushes.Black;

    private static readonly IBrush DisconnectedBrush = new SolidColorBrush(Color.Parse("#d8d8d8"));

    public ObservableCollection<IModule> Modules { get; } = new();

    public bool IsModuleVisible(IModule m) =>
        m.CanHide
            ? _settingsService.Load().Modules.TryGetValue(m.Id, out var v) ? v : m.IsVisibleByDefault
            : m.IsVisibleByDefault;

    public IEnumerable<NamedModule> LeftModules =>
        Modules.Where(IsModuleVisible).Where(m => m.Panel == PanelHint.Left).OrderBy(m => m.Order)
            .Select(m => new NamedModule(m, LocalizedModuleName(m)));

    public IEnumerable<IModule> CenterModules =>
        Modules.Where(IsModuleVisible).Where(m => m.Panel == PanelHint.Center).OrderBy(m => m.Order);

    public IEnumerable<IModule> RightModules =>
        Modules.Where(IsModuleVisible).Where(m => m.Panel == PanelHint.Right).OrderBy(m => m.Order);

    /// <summary>Right-panel modules paired with their built views (Expander content).</summary>
    private object? ViewFor(IModule m)
    {
        if (_moduleViews.TryGetValue(m, out var v))
            return v;
        v = _viewFactory?.Invoke(m);
        _moduleViews[m] = v!;
        return v;
    }

    public IEnumerable<ModuleView> RightModuleViews =>
        RightModules.Select(m => new ModuleView(m, ViewFor(m), LocalizedModuleName(m)));

    public IEnumerable<NamedModule> FlyoutModules =>
        Modules.Where(IsModuleVisible).Where(m => m.Panel == PanelHint.Flyout).OrderBy(m => m.Order)
            .Select(m => new NamedModule(m, LocalizedModuleName(m)));

    public IEnumerable<IModule> MenuModules =>
        Modules.Where(IsModuleVisible).Where(m => m.Panel == PanelHint.Menu).OrderBy(m => m.Order);

    /// <summary>Settings menu entries: fixed items plus one per Menu-claiming module.</summary>
    public IReadOnlyList<MenuEntry> SettingsMenu =>
        [
            ..MenuModules.Select(m => new MenuEntry(LocalizedModuleName(m), OpenMenuModuleCommand, m)),
        ];

    private bool _hasProgramLimits;

    /// <summary>Program limits panel is only shown when a program with motion is loaded.</summary>
    public bool HasProgramLimits
    {
        get => _hasProgramLimits;
        private set
        {
            if (SetField(ref _hasProgramLimits, value))
                OnPropertyChanged(nameof(ProgramLimitRows));
        }
    }

    public IEnumerable<ProgramLimitRow>? ProgramLimitRows =>
        _services.GetService<ProgramViewModel>()?.LimitRows;

    /// <summary>Signal LEDs shown in the left panel — axis limits first, then the
    /// machine control signals. Axis entries follow the controller's axis count;
    /// H/S/R/P (feed hold, cycle start, reset, probe) are always shown like
    /// ioSender, and the rest are gated on <see cref="MachineState.OptionalSignals"/>
    /// — the signals the controller actually reports in $I — so a board without a
    /// safety door / e-stop / motor fault wiring doesn't show LEDs it can't drive.</summary>
    /// <remarks>All three collections hold the same <see cref="SignalIndicator"/>
    /// instances; <see cref="SignalIndicators"/> is the flattened render order
    /// (used for state updates and tests), while the two grouped collections feed
    /// the axis-left / control-right layout mirroring ioSender's SignalsControl
    /// (DockPanel Left axis limits, Right machine controls).</remarks>
    public ObservableCollection<SignalIndicator> SignalIndicators { get; } = new();

    /// <summary>Axis/limit LEDs only (ioSender left panel).</summary>
    public ObservableCollection<SignalIndicator> AxisSignalIndicators { get; } = new();

    /// <summary>Machine control LEDs only — always-on H/S/R/P plus reported optional
    /// signals (ioSender right panel).</summary>
    public ObservableCollection<SignalIndicator> ControlSignalIndicators { get; } = new();

    /// <summary>Always-visible machine control signals (ioSender ungated set).</summary>
    private static readonly (CNC.Core.Signals Flag, string Label, string Tip)[] AlwaysControlSignals =
    [
        (CNC.Core.Signals.Hold, "H", "Feed hold"),
        (CNC.Core.Signals.CycleStart, "S", "Cycle start"),
        (CNC.Core.Signals.Reset, "R", "Reset"),
        (CNC.Core.Signals.Probe, "P", "Probe"),
    ];

    /// <summary>Optional signals, shown only when the controller reports them
    /// (ioSender gates these on OptionalSignals in SignalsControl.xaml).</summary>
    private static readonly (CNC.Core.Signals Flag, string Label, string Tip)[] OptionalControlSignals =
    [
        (CNC.Core.Signals.MotorWarning, "W", "Motor warning"),
        (CNC.Core.Signals.MotorFault, "F", "Motor fault"),
        (CNC.Core.Signals.BlockDelete, "B", "Block delete"),
        (CNC.Core.Signals.OptionalStop, "O", "Optional stop"),
        (CNC.Core.Signals.SafetyDoor, "D", "Safety door"),
        (CNC.Core.Signals.EStop, "E", "E-stop"),
    ];


    /// <summary>Center-module tabs. Rebuilding, but returning the cached
    /// sequence when nothing visible changed (see <see cref="_centerTabsCache"/>).</summary>
    public IEnumerable<CenterTab> CenterTabs
    {
        get
        {
            var built = CenterModules
                .Select(m => new CenterTab(m, ViewFor(m), LocalizedModuleName(m)))
                .ToArray();
            var cached = _centerTabsCache;
            if (cached is not null && cached.SequenceEqual(built))
                return cached;
            _centerTabsCache = built;
            return built;
        }
    }

    public string SelectedModuleName =>
        SelectedModule is null ? string.Empty : LocalizedModuleName(SelectedModule);

    public IModule? SelectedModule
    {
        get => _selectedModule;
        set
        {
            if (SetField(ref _selectedModule, value))
            {
                CurrentModuleView = value is not null ? ViewFor(value) : null;
                OnPropertyChanged(nameof(SelectedModuleName));
            }
        }
    }

    /// <summary>View (control) for the selected module, built by the Avalonia view factory.</summary>
    public object? CurrentModuleView
    {
        get => _currentModuleView;
        private set => SetField(ref _currentModuleView, value);
    }

    public ObservableCollection<string> MdiHistory { get; } = new();

    public ObservableCollection<string> RecentFiles { get; } = new();

    public string MdiInput
    {
        get => _mdiInput;
        set
        {
            if (SetField(ref _mdiInput, value))
                (SendMdiCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// MDI is G-code input: closed while a program session streams or is paused, so a
    /// typed motion line cannot be queued between program blocks (ioSender's MDIControl
    /// is <c>IsEnabled = !IsJobRunning</c>). It stays available in Alarm on purpose —
    /// that is where the operator types <c>$X</c>/<c>$H</c> to recover.
    /// </summary>
    public bool CanSendMdi => !IsMpgLocked && !SessionActive && !IsControllerJobActive;

    /// <summary>
    /// True while the controller streams a file from its own storage — a job started
    /// from the machine's own screen, or by an <c>$F=&lt;file&gt;</c> typed into MDI
    /// or a macro. While grblHAL streams, it silently drops every non-realtime host
    /// byte, so the sender turns into an observer: normal sends are refused locally
    /// (they would hang until the silence timeout), and the cycle bar's hold /
    /// resume / stop become plain realtime bytes. The app never starts such a job
    /// itself: with the sender connected, the sender owns the cycle.
    /// </summary>
    public bool IsControllerJobActive => _controllerJobFile is not null;

    /// <summary>"job.nc · 42.3%" for the cycle-bar indicator; empty when no
    /// controller-driven job is running.</summary>
    public string ControllerJobText => _controllerJobFile is null
        ? string.Empty
        : _controllerJobProgress is { } percent
            ? $"{_controllerJobFile} · {percent:0.0}%"
            : _controllerJobFile;

    /// <summary>The file the controller is running (empty when none).</summary>
    public string ControllerJobFile => _controllerJobFile ?? string.Empty;

    /// <summary>Reported progress 0-100 (0 when the controller has not reported it).</summary>
    public double ControllerJobProgress => _controllerJobProgress ?? 0;

    /// <summary>False while a full status report omits the progress field mid-job.</summary>
    public bool IsControllerJobProgressKnown => _controllerJobProgress is not null;

    /// <summary>Progress bar indeterminate flag (the inverse of
    /// <see cref="IsControllerJobProgressKnown"/>, bound directly by the view).</summary>
    public bool IsControllerJobProgressUnknown => _controllerJobProgress is null;

    /// <summary>Indicator tooltip.</summary>
    public string ControllerJobHint => LocText.Resolve("app.msg.controllerJobHint",
        "Running on the controller — only hold, resume and stop are available.");

    public ICommand ConnectCommand { get; }

    public ICommand DisconnectCommand { get; }

    public ICommand SendMdiCommand { get; }

    public ICommand OpenFileCommand { get; }

    /// <summary>Saves the loaded program's text via the save picker, pre-filled
    /// with the current file name (Save As semantics — the source is never
    /// overwritten implicitly; see <see cref="SaveFileAsync"/>).</summary>
    public ICommand SaveFileCommand { get; }

    /// <summary>Unloads the loaded program (File → Close / toolbar Close). Run
    /// control lives on the cycle bar, so there is no toolbar Run — ioSender's
    /// Load/Save/Run/Close strip is deliberately scoped to Open + Save + Close
    /// (Save always goes through the picker — see <see cref="SaveFileAsync"/>).</summary>
    public ICommand CloseFileCommand { get; }

    /// <summary>File → Transform → Rotate…: angle + origin, defaulting to the
    /// current DRO (work) position when connected. Gated like Save/Close — a
    /// loaded program, no active session.</summary>
    public ICommand RotateProgramCommand { get; }

    /// <summary>File → Transform → Arcs to lines…: arcs and splines become G1
    /// chains at a chord tolerance.</summary>
    public ICommand ArcsToLinesProgramCommand { get; }

    /// <summary>File → Transform → Compress: canonical re-serialization (modal
    /// motion words merge; comments per the profile's Program setting).</summary>
    public ICommand CompressProgramCommand { get; }

    /// <summary>File → Transform → Wrap to rotary…: linear X/Y toolpaths wrapped
    /// onto a rotary A/B axis around a cylinder.</summary>
    public ICommand WrapProgramCommand { get; }

    /// <summary>File → Transform → Unwrap from rotary…: rotary A/B toolpaths
    /// flattened back onto a linear X/Y axis.</summary>
    public ICommand UnwrapProgramCommand { get; }

    public ICommand CycleStartCommand { get; }

    public ICommand FeedHoldCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand RewindCommand { get; }

    /// <summary>Load-time tool-change question: send the program as written.</summary>
    public ICommand LoadPromptProceedCommand { get; }

    /// <summary>Load-time tool-change question: load an in-memory pause-only copy.</summary>
    public ICommand LoadPromptConvertCommand { get; }

    /// <summary>Load-time tool-change question: do not load the file.</summary>
    public ICommand LoadPromptCancelCommand { get; }

    /// <summary>Tool-change card: soft stop (end the run, release the pause hold).</summary>
    public ICommand PromptStopCommand { get; }

    public ICommand HomeCommand { get; }

    public ICommand UnlockCommand { get; }

    public ICommand CheckCommand { get; }

    public ICommand ResetCommand { get; }

    /// <summary>True while grbl check mode is active (controller state "Check").
    /// Drives the [x] Check checkbox next to the state indicator.</summary>
    public bool IsCheckMode =>
        _machineState.Contains("check", StringComparison.OrdinalIgnoreCase);

    public ICommand MdiHistoryPrevCommand { get; }

    public ICommand MdiHistoryNextCommand { get; }

    public ICommand MachineSettingsCommand { get; }

    public DelegateCommand OpenMenuModuleCommand { get; }

    public ICommand AboutCommand { get; }

    public DelegateCommand CheckForUpdatesCommand { get; }

    internal UpdateCheckViewModel? LastUpdateCheck { get; private set; }

    public DelegateCommand InstallAvailableUpdateCommand { get; }

    /// <summary>Startup-check result shown in the shell's top-right button; null when there is no offer.</summary>
    internal UpdateInfo? StartupUpdate => _startupUpdate;

    public bool IsUpdateButtonVisible =>
        _startupUpdate is not null && _settingsService.Global.UpdatesEnabled;

    public string UpdateButtonText => _installingUpdate
        ? LocText.Resolve("update.button.installing", "Downloading update…")
        : LocText.Resolve("update.button.available", "Update available");

    public string UpdateButtonToolTip => _startupUpdate is null
        ? string.Empty
        : LocText.Format("update.button.tooltip", "Install SenderNG {0}", _startupUpdate.Version);

    public DelegateCommand SelectModuleCommand { get; }

    public ICommand SelectRecentCommand { get; }

    /// <summary>The shared hotkey catalog (null when the host did not register one, e.g. minimal tests).</summary>
    public HotkeyService? Hotkeys { get; }

    /// <summary>The macro set behind F1–F12 and the toolbar block (null in minimal test hosts).</summary>
    public Modules.Plugins.MacroViewModel? Macros => _macros;

    /// <summary>Raised by the <c>mdi.focus</c> hotkey; MainWindow focuses the MDI box.</summary>
    public event EventHandler? FocusMdiRequested;

    /// <summary>Maps a realized module view (or a focused descendant) to its module id,
    /// for hotkey scope resolution.</summary>
    public string? ModuleIdForView(object? view)
    {
        if (view is null)
            return null;
        foreach (var kv in _moduleViews)
            if (ReferenceEquals(kv.Value, view))
                return kv.Key.Id;
        return null;
    }

    /// <summary>Runs the macro that owns the F-key's slot, or returns <c>false</c> when
    /// no macro owns that slot (an unowned key is not consumed). A claimed key is
    /// consumed even when the run is refused (moving machine, empty macro) — the
    /// F-row is a macro surface, not a hotkey.</summary>
    public bool TryRunMacroShortcut(Avalonia.Input.Key key)
    {
        if (_macros is null)
            return false;
        var slot = MacroShortcutKeys.IndexOf(key);
        if (slot < 0 || !_macros.Macros.Any(macro => macro.Slot == slot))
            return false;
        _ = _macros.RunFromShortcutAsync(slot);
        return true;
    }

    /// <summary>Opens the App Settings dialog, optionally on the Profiles leaf
    /// (Machine settings menu entry). Profile switching is gated while the
    /// controller is connected or a session is running.</summary>
    private async Task ShowAppSettingsAsync(bool profiles)
    {
        if (_dialogs is null)
        {
            Status = LocText.Resolve("app.msg.settingsNoDialog", "App settings: no dialog service available");
            return;
        }
        var module = Modules.FirstOrDefault(m => m.Id == "app-settings");
        if (module is null)
        {
            Status = LocText.Resolve("app.msg.settingsMissing", "App settings module not found");
            return;
        }
        var viewModel = module.CreateViewModel(_services);
        ApplySettingsDialogGuards(viewModel);
        if (viewModel is CNC.Core.ViewModels.AppSettingsViewModel settingsVm)
            settingsVm.PreselectProfiles = profiles;
        try
        {
            await _dialogs.ShowDialogAsync(LocalizedModuleName(module), viewModel,
                module.DialogPreferredSize, module.DialogMinimumSize);
        }
        finally
        {
            (viewModel as IDisposable)?.Dispose();
        }
    }

    /// <summary>Sessions run on a machine's geometry, so the switch is refused while a
    /// program is streaming; being connected is no longer a block (see
    /// <see cref="ApplySettingsDialogGuards"/> — the host reconnects on the new profile).
    /// A switch that fails is reported as a pop-up: the pane cannot express a connection
    /// problem, and an inline caption would shove the profile list around.</summary>
    private void ApplySettingsDialogGuards(object viewModel)
    {
        if (viewModel is not CNC.Core.ViewModels.AppSettingsViewModel settingsVm)
            return;
        settingsVm.ProfileSwitchAllowed = () => !SessionActive;
        settingsVm.ProfileSwitchPipeline = SwitchProfileWithTransportAsync;
        settingsVm.ReportSwitchProblem = (title, message) =>
        {
            if (_fileDialogs is not null)
                _ = _fileDialogs.ShowErrorAsync(title, message);
        };
    }

    /// <summary>
    /// The transport-aware profile switch the settings dialog invokes instead of a bare
    /// activation: take the current connection down, activate the target profile and
    /// bring the transport back up on that profile's own last-good endpoint.
    /// <para>
    /// The disconnect is unavoidable, not defensive: the axis layout, jog semantics and
    /// limits all follow the active profile, while the controller is still configured for
    /// the machine that was active when it was opened. Leaving the link up would show one
    /// machine's layout over another machine's firmware. A failed switch leaves the app
    /// disconnected rather than half-switched, and the two failure shapes are reported
    /// separately because they leave the app in different places (see
    /// <see cref="CNC.Core.ViewModels.ProfileSwitchResult"/>).
    /// </para>
    /// </summary>
    private async Task<CNC.Core.ViewModels.ProfileSwitchResult> SwitchProfileWithTransportAsync(
        MachineProfile target)
    {
        var wasConnected = IsConnected || IsDemo;
        // Captured before the switch: a profile with no endpoint of its own falls back to
        // the link the operator was just using.
        var previous = CurrentEndpoint();
        Disconnect();

        try
        {
            _settingsService.Activate(target.Id);
        }
        catch (Exception ex)
        {
            // The activation was refused outright, so nothing moved and the app stays
            // disconnected — exactly where the operator can pick a controller.
            return CNC.Core.ViewModels.ProfileSwitchResult.ActivationFailed(
                LocText.Format("appSettings.profiles.switchFailed",
                    "Could not switch to profile \"{0}\": {1}", target.Name, ex.Message));
        }

        if (!wasConnected)
            return CNC.Core.ViewModels.ProfileSwitchResult.Success;

        var destination = EndpointFor(target) ?? previous;
        if (await TryReconnectAsync(destination))
            return CNC.Core.ViewModels.ProfileSwitchResult.Success;

        return CNC.Core.ViewModels.ProfileSwitchResult.ReconnectFailed(
            LocText.Resolve("appSettings.profiles.reconnectTitle", "Unable to reconnect"),
            LocText.Format("appSettings.profiles.reconnectAdvice",
                "The profile \"{0}\" is now active, but SenderNG could not reconnect to {1}. " +
                "Use the connect dialog to pick a controller.",
                target.Name, destination?.Address ?? "?"));
    }
    /// <summary>Where the app is connected right now: the endpoint plus its mode, read
    /// from whichever service is active and the profile it is talking to.</summary>
    private TransportEndpoint? CurrentEndpoint()
    {
        var inner = ResolveInner(Grbl);
        var profile = _settingsService.Load();
        if (inner is DemoGrblService || IsDemo)
            return new TransportEndpoint(CNC.Core.ViewModels.ConnectMode.Demo, string.Empty,
                null, profile.DemoAxes, ConnectResetMode.None, profile.Id);
        var connection = profile.Connection;
        if (ReferenceEquals(inner, _networkService))
            return new TransportEndpoint(CNC.Core.ViewModels.ConnectMode.Network,
                connection.LastNetworkEndpoint, null, profile.DemoAxes,
                ConnectResetMode.None, profile.Id);
        return new TransportEndpoint(CNC.Core.ViewModels.ConnectMode.Serial,
            connection.LastSerialPort,
            connection.LastSerialBaudRate > 0 ? connection.LastSerialBaudRate : null,
            profile.DemoAxes, connection.SerialResetMode, profile.Id);
    }

    /// <summary>The endpoint carried by a profile, or null when it names none.</summary>
    private static TransportEndpoint? EndpointFor(MachineProfile profile)
    {
        var connection = profile.Connection;
        if (!string.IsNullOrWhiteSpace(connection.LastNetworkEndpoint))
            return new TransportEndpoint(CNC.Core.ViewModels.ConnectMode.Network,
                connection.LastNetworkEndpoint, null, profile.DemoAxes,
                ConnectResetMode.None, profile.Id);
        // A port the operator picked is the only thing worth reopening; "auto" means the
        // profile never opened one, so falling back to the previous link is better.
        if (!string.IsNullOrWhiteSpace(connection.LastSerialPort)
            && !string.Equals(connection.LastSerialPort, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return new TransportEndpoint(CNC.Core.ViewModels.ConnectMode.Serial,
                connection.LastSerialPort,
                connection.LastSerialBaudRate > 0 ? connection.LastSerialBaudRate : null,
                profile.DemoAxes, connection.SerialResetMode, profile.Id);
        }
        return null;
    }

    /// <summary>Reopens the transport at <paramref name="target"/>; false means the app was
    /// left disconnected and the caller should say so.</summary>
    private async Task<bool> TryReconnectAsync(TransportEndpoint? target)
    {
        if (target is null)
            return false;

        if (target.Mode == CNC.Core.ViewModels.ConnectMode.Demo)
        {
            await ActivateDemoAsync();
            return true;
        }

        Status = LocText.Format("app.msg.connectingTo", "Connecting to {0}...", target.Address);
        try
        {
            // Network targets carry their transport in the address scheme; the
            // endpoint must go in the Endpoint slot, not Port.
            var choice = target.Mode == CNC.Core.ViewModels.ConnectMode.Network
                ? new CNC.Core.ViewModels.ConnectResult(
                    CNC.Core.ViewModels.ConnectMode.Network, null, 0, target.Address,
                    ProfileId: target.ProfileId)
                : new CNC.Core.ViewModels.ConnectResult(
                    CNC.Core.ViewModels.ConnectMode.Serial, target.Address, target.BaudRate ?? 0, null,
                    target.ResetMode, ProfileId: target.ProfileId);
            await ApplyConnectionAsync(choice);
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.connectFailed", "Connection failed: {0}", ex.Message);
            return false;
        }

        return ResolveInner(Grbl).IsConnected;
    }

    /// <summary>One connect attempt's target, plain data so the pipeline can carry it
    /// across profiles.</summary>
    private sealed record TransportEndpoint(
        CNC.Core.ViewModels.ConnectMode Mode,
        string Address,
        int? BaudRate,
        int DemoAxes,
        ConnectResetMode ResetMode,
        string? ProfileId = null);

    private async Task ShowAboutAsync()
    {
        var window = new Views.AboutView { DataContext = new AboutViewModel(Modules) };
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null)
            window.Show();
        else
            await window.ShowDialog(owner);
    }

    /// <summary>Manual Help check. Startup discovery uses the same service but never opens this dialog.</summary>
    internal async Task CheckForUpdatesAsync()
    {
        if (_updates is null || !_settingsService.Global.UpdatesEnabled || _checkingForUpdates)
            return;
        _checkingForUpdates = true;
        CheckForUpdatesCommand.RaiseCanExecuteChanged();
        try
        {
            var channel = UpdateChannels.Parse(_settingsService.Global.UpdateChannel);
            var result = await _updates.CheckAsync(channel);
            if (result.Status == UpdateCheckStatus.Failed)
                LogUpdateFailure("Manual", channel, result.Error);
            if (_disposed)
                return;
            LastUpdateCheck = new UpdateCheckViewModel(
                result, AppVersion.Current, update => _ = InstallUpdateAsync(update));
            if (_dialogs is not null)
                await _dialogs.ShowDialogAsync(LastUpdateCheck.Title, LastUpdateCheck,
                    preferredSize: (300, 110), minSize: (280, 100));
        }
        finally
        {
            _checkingForUpdates = false;
            if (!_disposed)
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>Opt-in startup check. It never opens a dialog or interrupts work;
    /// a found release only surfaces the top-right update button.</summary>
    internal async Task CheckForUpdatesOnStartupAsync()
    {
        if (_updates is null || !_settingsService.Global.UpdatesEnabled ||
            !_settingsService.Global.CheckForUpdatesOnStartup ||
            _checkingForUpdates || _installingUpdate)
            return;
        _checkingForUpdates = true;
        CheckForUpdatesCommand.RaiseCanExecuteChanged();
        try
        {
            var channel = UpdateChannels.Parse(_settingsService.Global.UpdateChannel);
            var result = await _updates.CheckAsync(channel);
            if (result.Status == UpdateCheckStatus.Failed)
                LogUpdateFailure("Startup", channel, result.Error);
            if (_disposed || !_settingsService.Global.UpdatesEnabled ||
                result.Status != UpdateCheckStatus.UpdateAvailable || result.Update is null)
                return;
            _startupUpdate = result.Update;
            NotifyUpdateUi();
        }
        catch (Exception)
        {
            // A background check is best-effort; Help -> Check reports failures on request.
        }
        finally
        {
            _checkingForUpdates = false;
            if (!_disposed)
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>Downloads and stages on a worker, then hands off to the staged new
    /// version and closes this instance. Machine activity always blocks a restart.</summary>
    internal async Task InstallUpdateAsync(UpdateInfo? update)
    {
        if (update is null || _installer is null || _installingUpdate ||
            !_settingsService.Global.UpdatesEnabled)
            return;
        if (IsConnected || IsControllerJobActive || _program is { IsRunning: true })
        {
            Status = LocText.Resolve("update.install.blocked",
                "Disconnect from the controller and finish any active job before installing the update.");
            return;
        }

        _installingUpdate = true;
        NotifyUpdateUi();
        try
        {
            var staged = await _installer.PrepareAsync(update);
            if (_disposed)
                return;
            _installer.StartInstall(staged, Environment.ProcessId);
            _startupUpdate = null;
            NotifyUpdateUi();
            if (_shutdownForUpdate is not null)
            {
                _shutdownForUpdate();
                return;
            }
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _installingUpdate = false;
            _updateLog?.Write(
                $"Update installation failed (target {update.Version}, current {AppVersion.Current}): {ex}");
            Status = LocText.Resolve("update.install.failed", "Could not install the update.");
            NotifyUpdateUi();
        }
    }

    private void LogUpdateFailure(string trigger, UpdateChannel channel, string? error) =>
        _updateLog?.Write(
            $"{trigger} update check failed (channel {channel}, current {AppVersion.Current}): {error ?? "unknown error"}");

    private void NotifyUpdateUi()
    {
        OnPropertyChanged(nameof(IsUpdateButtonVisible));
        OnPropertyChanged(nameof(UpdateButtonText));
        OnPropertyChanged(nameof(UpdateButtonToolTip));
        InstallAvailableUpdateCommand.RaiseCanExecuteChanged();
        CheckForUpdatesCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Swap the active service (through the proxy when present) so subscribers
    /// keep working across demo/real/network transitions. A service replaced by
    /// this call is disconnected/disposed so its reader and poller never leak.
    /// </summary>
    private void SwapInner(IGrblService target)
    {
        var previous = ResolveInner(Grbl);
        if (Grbl is GrblServiceProxy proxy)
            proxy.Inner = target;
        else
            Grbl = target;

        if (ReferenceEquals(previous, _networkService))
            _networkService.Dispose();
        if (!ReferenceEquals(target, _networkService))
            _networkService = null;
    }

    /// <summary>Make the DI singleton serial service the active one (no-op when already active).</summary>
    private void SwitchToSerial()
    {
        var inner = ResolveInner(Grbl);
        if (inner is RealGrblService && !ReferenceEquals(inner, _networkService))
            return;
        SwapInner(_services.GetRequiredService<RealGrblService>());
        IsDemo = false;
    }

    /// <summary>Switch the app into demo mode: simulated controller, no port needed.</summary>
    private async Task ActivateDemoAsync()
    {
        var demo = _services.GetRequiredService<DemoGrblService>();
        // The demo singleton captured the profile at construction; re-read the
        // axes of the now-active profile on every activation (a machine swap
        // must not leave the demo simulating the old one).
        demo.SetNumAxes(_settingsService.Load().DemoAxes);
        SwapInner(demo);
        IsDemo = true;
        if (!demo.IsConnected)
            await Grbl.ConnectAsync("demo");
        Status = LocText.Resolve("app.msg.demoMode", "Demo mode — controller simulated in software");
    }

    private void MdiHistoryPrev()
    {
        if (MdiHistory.Count == 0) return;
        if (_mdiHistoryIndex == MdiHistory.Count)
            _mdiHistoryIndex = MdiHistory.Count - 1;
        else if (_mdiHistoryIndex > 0)
            _mdiHistoryIndex--;
        // else stay at 0
        MdiInput = MdiHistory[_mdiHistoryIndex];
    }

    private void MdiHistoryNext()
    {
        if (MdiHistory.Count == 0) return;
        if (_mdiHistoryIndex < MdiHistory.Count - 1)
        {
            _mdiHistoryIndex++;
            MdiInput = MdiHistory[_mdiHistoryIndex];
        }
        else if (_mdiHistoryIndex == MdiHistory.Count - 1)
        {
            _mdiHistoryIndex = MdiHistory.Count;
            MdiInput = string.Empty;
        }
    }

    private async Task SendMdiAsync()
    {
        if (IsMpgLocked)
            return;
        var line = MdiInput?.Trim();
        if (string.IsNullOrWhiteSpace(line)) return;
        // Guard before the history/clear side effects so a refused line keeps the
        // operator's text (the ComboBox is disabled during a run; this covers the
        // command being invoked programmatically).
        if (!CanSendMdi)
        {
            Status = LocText.Resolve("app.msg.mdiBlocked", "MDI is disabled while a program is running");
            return;
        }
        // push to session history first (dedup tail), even if send fails or not connected
        if (MdiHistory.Count == 0 || MdiHistory[^1] != line)
            MdiHistory.Add(line);
        _mdiHistoryIndex = MdiHistory.Count;
        MdiInput = string.Empty;
        try
        {
            await Grbl.SendAsync(line);
            Status = LocText.Format("app.msg.mdi", "MDI: {0}", line);
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.mdiFailed", "MDI failed: {0}", ex.Message);
        }
    }

    private async Task OpenFileAsync()
    {
        if (_fileDialogs is null)
        {
            Status = LocText.Resolve("app.msg.openFileNoDialog", "Open file: no dialog service available");
            return;
        }
        var path = await _fileDialogs.OpenFileAsync("Open G-code file", OpenFileFilters());
        if (string.IsNullOrWhiteSpace(path))
            return;

        await LoadGCodeFileAsync(path);
    }

    /// <summary>Open dialog filter: g-code + one entry per file-format handler
    /// module (no separate File menu entry — conversion IS the native open,
    /// dispatched by extension in <see cref="LoadGCodeFileAsync"/>). The app
    /// knows only the handler contract: no handler modules, no extra filters.</summary>
    private string[] OpenFileFilters()
    {
        var filters = new List<string>
        {
            "G-code (*.nc;*.ngc;*.gcode;*.gco;*.tap)|*.nc;*.ngc;*.gcode;*.gco;*.tap",
        };
        foreach (var handler in _fileHandlers)
        {
            var ext = string.Join(";", handler.FileExtensions.Split(',').Select(e => "*." + e.Trim()));
            // Filter label resolves through the locale when the handler opts in
            // (FileTypeKey); handlers without a key keep their literal label.
            var label = string.IsNullOrEmpty(handler.FileTypeKey)
                ? handler.FileType
                : Resolve(handler.FileTypeKey, handler.FileType);
            filters.Add($"{label} ({ext})|{ext}");
        }
        filters.Add("All files|*.*");
        return [.. filters];
    }

    private async Task LoadGCodeFileAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var text = await File.ReadAllTextAsync(path);

            // Open file → check if a handler module owns the extension → the
            // module converts (its own parameters dialog + per-profile settings)
            // and hands back g-code, loaded through the same engine gate as
            // plain g-code. Everything else takes the plain g-code path.
            var handler = FindFileHandler(Path.GetExtension(path));
            if (handler is not null)
            {
                var converted = await handler.ConvertAsync(_services, Path.GetFileName(path), text);
                if (converted is null)
                {
                    Status = LocText.Format("app.msg.convertFailed", "Conversion failed: {0}", Path.GetFileName(path));
                    return;
                }
                await LoadParsedProgramAsync(path, converted);
                return;
            }

            await LoadParsedProgramAsync(path, text);
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.openFailed", "Open failed: {0}", ex.Message);
            if (_fileDialogs is not null)
                await _fileDialogs.ShowErrorAsync("Open failed", ex.Message);
        }
    }

    /// <summary>Finds the handler module that owns an extension (case-insensitive,
    /// no leading dot). Null when no module claims it.</summary>
    private IGCodeFileHandler? FindFileHandler(string extension)
    {
        var ext = (extension ?? string.Empty).TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0)
            return null;

        return _fileHandlers.FirstOrDefault(h =>
            h.FileExtensions.Split(',', StringSplitOptions.TrimEntries)
                .Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Resolves how this machine wants a program's tool changes handled. A profile that
    /// already says (Native/Pause) answers without a question; <see cref="ToolChangeMode.Ask"/>
    /// shows the card and the answer may be remembered into the profile. Null = the
    /// operator cancelled, and the file is not loaded.
    /// </summary>
    private async Task<CNC.Core.Services.ToolChangeMode?> ResolveToolChangeModeAsync(
        string fileName, int toolChanges, CancellationToken cancellationToken = default)
    {
        var profile = _settingsService.Load();
        if (profile.ToolChangeMode != CNC.Core.Services.ToolChangeMode.Ask)
            return profile.ToolChangeMode;

        _loadPromptFileName = fileName;
        _loadPromptCount = toolChanges;
        _rememberToolChangeChoice = false;
        _toolChangeAnswer = new TaskCompletionSource<CNC.Core.Services.ToolChangeLoadChoice?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        SetLoadPromptVisible(true);
        OnPropertyChanged(nameof(LoadPromptHeadline));
        OnPropertyChanged(nameof(LoadPromptBody));
        OnPropertyChanged(nameof(LoadPromptCheckHint));

        // A cancelled load (e.g. the SD module button) must not leave the prompt
        // open and the caller waiting forever.
        using var registration = cancellationToken.Register(
            () => _toolChangeAnswer?.TrySetResult(null));
        var answer = await _toolChangeAnswer.Task.ConfigureAwait(true);
        _toolChangeAnswer = null;
        SetLoadPromptVisible(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (answer is null)
            return null;

        var mode = answer == CNC.Core.Services.ToolChangeLoadChoice.Convert
            ? CNC.Core.Services.ToolChangeMode.Pause
            : CNC.Core.Services.ToolChangeMode.Native;

        if (_rememberToolChangeChoice)
        {
            profile.ToolChangeMode = mode;
            try
            {
                _settingsService.Save(profile);
            }
            catch
            {
                // Best-effort persistence, like the recent list: the choice still applies.
            }
        }

        return mode;
    }

    /// <summary>Card button → the pending load question (null = cancel).</summary>
    private void AnswerToolChangeLoad(CNC.Core.Services.ToolChangeLoadChoice? choice)
    {
        if (IsMpgLocked)
            return;
        _toolChangeAnswer?.TrySetResult(choice);
    }

    private void SetLoadPromptVisible(bool visible)
    {
        if (_isLoadPromptVisible == visible)
            return;
        _isLoadPromptVisible = visible;
        OnPropertyChanged(nameof(IsLoadPromptVisible));
        OnPropertyChanged(nameof(IsBlockingOverlayVisible));
    }

    /// <summary>Tool-change card Stop: the session's soft stop, not a reset.</summary>
    private async Task PromptStopAsync()
    {
        if (IsMpgLocked)
            return;
        if (_program is not null)
            await _program.StopAsync();
    }

    /// <summary>
    /// The load gate IS the engine: GCodeProgram parses the file once with
    /// the same GCodeParser the streamer consumes, so a file (or converted
    /// output) that would fail while sending can never be loaded. Errors
    /// carry file line numbers and refuse the load outright (no skip-and-load
    /// — a partial program is a different program than the user opened).
    /// </summary>
    private Task LoadParsedProgramAsync(string path, string text) =>
        LoadProgramCoreAsync(
            Path.GetFileName(path), text, recentPath: path,
            convertedByHandler: FindFileHandler(Path.GetExtension(path)) is not null);

    /// <summary>
    /// Module-facing load path ("download to run"): in-memory g-code goes through
    /// the exact same gate as File → Open, and never enters the recent-files list
    /// (there is no local path). Loading does not start the run.
    /// </summary>
    public Task<bool> LoadTextAsync(string text, string displayName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Task.FromResult(false);
        cancellationToken.ThrowIfCancellationRequested();

        // Module callers ("download to run") arrive on a thread-pool thread, while
        // the gate below touches bound state and may ask the operator a question.
        // Run it on the UI thread so the Program view updates immediately and the
        // tool-change card can be shown.
        return SenderNG.UiThread.InvokeAsync(() => LoadTextCoreAsync(text, displayName, cancellationToken));
    }

    private async Task<bool> LoadTextCoreAsync(string text, string displayName,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SessionActive)
            {
                // A module dump must never replace the program a running session
                // is streaming; the operator has to stop the run first.
                Status = LocText.Format("app.msg.loadCancelled", "Load cancelled: {0}", displayName);
                return false;
            }
            return await LoadProgramCoreAsync(displayName, text, recentPath: null,
                convertedByHandler: false, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.openFailed", "Open failed: {0}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Shared load gate for on-disk opens and module-supplied text.
    /// <paramref name="recentPath"/> is the real path for a disk open, or null for
    /// in-memory text. Returns true when the program was loaded.
    /// </summary>
    private async Task<bool> LoadProgramCoreAsync(string displayName, string text,
        string? recentPath, bool convertedByHandler, CancellationToken cancellationToken = default)
    {
        var program = _services.GetRequiredService<ProgramViewModel>();
        // Parse and the limits emulator pass run off the UI thread: on big
        // files both take seconds, and the app must stay responsive (the
        // program view shows a loading overlay while IsBusy). The load gate
        // still refuses bad files — just not by freezing the UI to decide.
        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        program.SetBusy(true);
        try
        {
        Status = LocText.Format("app.msg.loading", "Loading {0}…", displayName);
        cancellationToken.ThrowIfCancellationRequested();
        var parsed = await Task.Run(() => GCodeProgram.Parse(text), cancellationToken);
        if (parsed.HasErrors)
        {
            Status = LocText.Format("app.msg.validationFailed", "Validation failed: {0} ({1} error(s))", displayName, parsed.Errors.Count);
            if (_fileDialogs is not null)
                await _fileDialogs.ShowErrorAsync("G-code validation failed", string.Join(Environment.NewLine, parsed.Errors));
            return false;
        }

        // A CAM file that actually sends M6 has to be resolved before it loads: the
        // machine profile answers (native ATC / pause), or the operator does. "Pause"
        // rewrites the in-memory text only — the source file is never touched. A
        // pause-only file (already converted) has nothing to convert and must not ask.
        var toolChangesConverted = 0;
        if (parsed.HasToolChangeCommands)
        {
            var mode = await ResolveToolChangeModeAsync(displayName, parsed.ToolChanges.Count, cancellationToken);
            if (mode is null)
            {
                Status = LocText.Format("app.msg.loadCancelled", "Load cancelled: {0}", displayName);
                return false;
            }

            if (mode == CNC.Core.Services.ToolChangeMode.Pause)
            {
                var pauseText = CNC.Core.Services.ToolChangeScan.ToPauseProgram(parsed, text, out toolChangesConverted);
                if (toolChangesConverted > 0)
                {
                    text = pauseText;
                    cancellationToken.ThrowIfCancellationRequested();
                    parsed = await Task.Run(() => GCodeProgram.Parse(text), cancellationToken);
                    if (parsed.HasErrors)
                    {
                        Status = LocText.Format("app.msg.validationFailed", "Validation failed: {0} ({1} error(s))", displayName, parsed.Errors.Count);
                        return false;
                    }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var limits = await Task.Run(() => GCodeLimitsCalculator.Compute(parsed.Tokens), cancellationToken);
        program.SetBusy(false);
        program.LoadProgram(parsed, text, limits);
        HasProgramLimits = program.HasLimits;
        CurrentFileName = displayName;

        if (recentPath is not null)
        {
            RecentFiles.Remove(recentPath);
            RecentFiles.Insert(0, recentPath);
            var maxRecent = Math.Max(1, _settingsService.Global.MaxRecentFiles);
            while (RecentFiles.Count > maxRecent)
                RecentFiles.RemoveAt(RecentFiles.Count - 1);
            var global = _settingsService.Global;
            global.RecentFiles = [.. RecentFiles];
            try
            {
                _settingsService.SaveGlobal(global);
            }
            catch
            {
                // Best-effort persistence; the recent list still shows for the session.
            }
        }

        // A letter neither the board's letters nor the profile's aliases resolve means
        // the program is for another machine: its value landed on the axis's
        // conventional index, so one axis would move wrongly. That is worth saying at
        // load time on the status line (the app's load-diagnostic channel), because the
        // failure would otherwise only show up as a wrong axis mid-run.
        Status = parsed.UnknownAxisLetters.Count > 0
            ? LocText.Format("app.msg.unknownAxisLetters",
                "Loaded {0} ({1} lines), but it uses axis letters this machine does not know: {2}",
                displayName, program.ProgramRows.Count,
                string.Join(", ", parsed.UnknownAxisLetters))
            : convertedByHandler
                ? LocText.Format("app.msg.converted", "Converted {0}: {1} lines", displayName, program.ProgramRows.Count)
                : toolChangesConverted > 0
                    ? LocText.Format("app.msg.toolChangesPaused",
                        "Loaded {0} with {1} tool change(s) as pauses — Save As keeps the converted copy",
                        displayName, toolChangesConverted)
                    : LocText.Format("app.msg.loaded", "Loaded {0} ({1} lines)", displayName, program.ProgramRows.Count);
        return true;
        }
        finally
        {
            program.SetBusy(false);
            _loadGate.Release();
        }
    }

    // Menu-claiming modules (PanelHint.Menu) open as modal dialogs.
    private async Task OpenMenuModuleAsync(IModule? module)
    {
        if (module is null)
            return;
        if (_dialogs is null)
        {
            Status = LocText.Format("app.msg.moduleNoDialog", "{0}: no dialog service available", module.Name);
            return;
        }
        object? viewModel = null;
        try
        {
            viewModel = module.CreateViewModel(_services);
            ApplySettingsDialogGuards(viewModel);
            await _dialogs.ShowDialogAsync(LocalizedModuleName(module), viewModel,
                module.DialogPreferredSize, module.DialogMinimumSize);
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.moduleFailed", "{0} failed: {1}", module.Name, ex.Message);
        }
        finally
        {
            // The wizard may have left modal G-code on the controller; allow the
            // module to undo dialog-only side effects now that it is closing.
            if (viewModel is IAsyncDialogClosing closing)
            {
                try { await closing.OnDialogClosedAsync(); }
                catch { /* window is gone — nothing meaningful to report */ }
            }
            // Modal loops can swallow change-driven layout updates; re-raise
            // everything once the dialog closes so visibility applies immediately.
            OnSettingsChanged();
        }
    }

    private void Disconnect()
    {
        try
        {
            if (IsDemo) SwitchToSerial();
            Grbl.Disconnect();
            ApplyMpgLock(false);
            Status = LocText.Resolve("app.msg.disconnected", "Disconnected");
        }
        catch (Exception ex) { Status = LocText.Format("app.msg.disconnectFailed", "Disconnect failed: {0}", ex.Message); }
    }

    private void SendRealtime(byte code, string label)
    {
        if (IsMpgLocked)
            return;
        try { Grbl.SendRealtime(code); Status = LocText.Format("app.msg.sent", "{0} sent", label); }
        catch (Exception ex) { Status = LocText.Format("app.msg.failed", "{0} failed: {1}", label, ex.Message); }
    }

    private async Task SendLineAsync(string line, string label)
    {
        if (IsMpgLocked)
            return;
        try
        {
            await Grbl.SendAsync(line);
            Status = LocText.Format("app.msg.sent", "{0} sent", label);
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.failed", "{0} failed: {1}", label, ex.Message);
        }
    }

    /// <summary>
    /// Interpret an <c>error:&lt;n&gt;</c> controller reply into a status-bar message
    /// (the raw line still reaches the console). The explanation resolves through the
    /// active locale when available (fallback: the built-in English dictionary).
    /// Returns false for any other line.
    /// </summary>
    private bool TryDescribeError(string line, out string message)
    {
        message = string.Empty;
        const string prefix = "error:";
        if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!int.TryParse(line[prefix.Length..], out var code))
            return false;
        var description = _localization?.TError(code) ?? CNC.Core.Services.GrblErrorCodes.Describe(code);
        if (description is null)
            return false;
        var hint = _localization?.TErrorHint(code) ?? CNC.Core.Services.GrblErrorCodes.Hint(code);
        message = hint is null
            ? $"error:{code} — {description}"
            : $"error:{code} — {description} {hint}";
        return true;
    }

    /// <summary>
    /// Cycle-bar Start: with a loaded program it starts the streaming run (or
    /// resumes a paused one); without, it falls back to the raw cycle-start byte.
    /// </summary>
    private async Task CycleStartAsync()
    {
        if (IsMpgLocked)
            return;
        if (IsControllerJobActive)
        {
            // Observed handler job: Start is resume only (a hold), never a host run —
            // the controller owns the plan and would ignore the stream anyway.
            SendRealtime(GrblRealtime.CycleStart, "Cycle Start");
            return;
        }
        if (_program is { IsRunning: true })
        {
            // A paused run resumes on cycle start; a running machine ignores it.
            if (IsMachineState("Hold"))
                _program.Resume();
            else
                SendRealtime(GrblRealtime.CycleStart, "Cycle Start");
            return;
        }
        if (_program is null || !HasProgram)
        {
            // Raw passthrough without a loaded program (harmless no-op byte).
            SendRealtime(GrblRealtime.CycleStart, "Cycle Start");
            return;
        }
        // Streaming start; RunAsync itself no-ops when not connected.
        await _program.RunAsync();
    }

    /// <summary>Cycle-bar Feed Hold: pauses the streaming run if one is active, else sends the raw byte.</summary>
    private void FeedHold()
    {
        if (IsMpgLocked)
            return;
        if (_program is { IsRunning: true })
            _program.Pause();
        else
            SendRealtime(GrblRealtime.FeedHold, "Feed Hold");
    }

    /// <summary>Cycle-bar Stop: controlled stop byte (grblHAL 0x19 / classic 0x18),
    /// ending the streaming session so it never resumes.</summary>
    private void StopMachine()
    {
        if (IsMpgLocked)
            return;
        if (IsControllerJobActive)
        {
            // A controlled stop (0x19) aborts the stream and closes the file: the
            // controller lands in Idle with the job over and no reset — position,
            // settings and the connection survive. Verified on SDCARD v1.30 over
            // the network (bench T1); a reset is no longer needed here.
            SendRealtime(GrblRealtime.Stop, "Stop controller job");
            return;
        }
        // Parked at a tool change the card owns the stop: a soft stop ends the run and
        // releases the pause hold, leaving the machine where it stands. The hard byte
        // below would reset a classic board and lose its position for no reason.
        if (_program is { IsToolChangePromptVisible: true })
        {
            _ = _program.StopAsync();
            return;
        }

        _program?.OnHardReset();
        var hal = Grbl.Capabilities.IsGrblHAL;
        SendRealtime(GrblRealtime.StopByte(hal), "Stop");
    }

    /// <summary>Rewind the loaded program to the start (local reset, no byte sent - mirrors ioSender RewindFile).</summary>
    private void Rewind()
    {
        if (IsMpgLocked)
            return;
        var program = _services.GetService<ProgramViewModel>();
        if (program is null || program.ProgramRows.Count == 0)
        {
            Status = LocText.Resolve("app.msg.rewindNoProgram", "Rewind: no program loaded");
            return;
        }

        program.Rewind();
        Status = LocText.Resolve("app.msg.programRewound", "Program rewound");
    }

    private void OnLocaleChanged(object? sender, EventArgs e) =>
        UiThread.Post(() =>
        {
            OnPropertyChanged(nameof(CenterTabs));
            OnPropertyChanged(nameof(RightModuleViews));
            OnPropertyChanged(nameof(SettingsMenu));
            OnPropertyChanged(nameof(LeftModules));
            OnPropertyChanged(nameof(FlyoutModules));
            OnPropertyChanged(nameof(SelectedModuleName));
            OnPropertyChanged(nameof(DroHeader));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(MachineStateDisplay));
            OnPropertyChanged(nameof(MachineStateTooltip));
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(UpdateButtonText));
            OnPropertyChanged(nameof(UpdateButtonToolTip));
            OnPropertyChanged(nameof(ControllerJobHint));
            OnPropertyChanged(nameof(ControllerJobText));
            // Re-render the alarm text in the new language without waiting for
            // the next controller report.
            if (_machineState.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase))
            {
                Status = _alarmCode is > 0
                    ? LocalizedFormat("app.msg.alarm", "ALARM:{0} — {1}",
                        _alarmCode.Value, DescribeAlarm(_alarmCode.Value))
                    : Resolve("app.msg.alarmNoCode",
                        "ALARM — controller needs attention; check the status, then unlock or home.");
            }
            OnPropertyChanged(nameof(RunTime));
            OnPropertyChanged(nameof(StatusBarJogStep));
            OnPropertyChanged(nameof(StatusBarBlocks));
        });

    public void Dispose()
    {
        // Idempotent: the app may tear down twice, and every step below is only
        // safe to skip after the first pass has run.
        if (_disposed)
            return;
        _disposed = true;

        if (_localization is not null)
            _localization.Changed -= OnLocaleChanged;
        _settingsService.Changed -= OnSettingsChanged;
        _settingsService.ProfileSwitched -= OnProfileSwitched;
        _settingsService.RestorePendingChanged -= OnRestorePendingChanged;
        Modules.CollectionChanged -= OnModulesChanged;
        // Nulling the field stops the Grbl setter re-homing the handler onto the
        // next controller: without it a swap after teardown re-subscribes.
        if (_connectionChangedHandler is not null)
        {
            _grbl.ConnectionChanged -= _connectionChangedHandler;
            _connectionChangedHandler = null;
        }

        if (_program is not null)
        {
            _program.ProgramRows.CollectionChanged -= OnProgramRowsCollectionChanged;
            _program.RowsChanged -= OnProgramRowsChanged;
            _program.PropertyChanged -= OnProgramPropertyChanged;
        }

        if (_macros is not null)
            _macros.PropertyChanged -= OnMacrosPropertyChanged;

        _stateSubscription?.Dispose();
        _stateSubscription = null;
        _linesSubscription?.Dispose();
        _linesSubscription = null;
        _workParametersSubscription?.Dispose();
        _workParametersSubscription = null;

        // Only release the static if this instance still owns it; a newer view
        // model must keep its provider.
        if (CNC.Core.Machine.WorkParametersProvider == _workParametersProvider)
            CNC.Core.Machine.WorkParametersProvider = null;

        // Same ownership rule for the status sink. ReferenceEquals, not the
        // delegate == the provider uses: lambdas are never equal to each other,
        // so the identity of the instance we installed is the only reliable test.
        if (_statusSink is not null && ReferenceEquals(_statusSink.Sink, _statusSinkHandler))
            _statusSink.Sink = null;
    }

    private void OnModulesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(LeftModules));
        OnPropertyChanged(nameof(CenterModules));
        OnPropertyChanged(nameof(RightModules));
        OnPropertyChanged(nameof(RightModuleViews));
        OnPropertyChanged(nameof(FlyoutModules));
        OnPropertyChanged(nameof(MenuModules));
        OnPropertyChanged(nameof(SettingsMenu));
        OnPropertyChanged(nameof(CenterTabs));
    }

    // Raised when any consumer saves settings: visibility toggles and mode
    // switches from the App Settings dialog apply live.
    private void OnSettingsChanged()
    {
        ApplyPollIntervals();
        OnPropertyChanged(nameof(LeftModules));
        OnPropertyChanged(nameof(RightModules));
        OnPropertyChanged(nameof(RightModuleViews));
        OnPropertyChanged(nameof(FlyoutModules));
        OnPropertyChanged(nameof(MenuModules));
        OnPropertyChanged(nameof(SettingsMenu));
        OnPropertyChanged(nameof(CenterTabs));
        OnPropertyChanged(nameof(StatusBarJogStep));
        OnPropertyChanged(nameof(StatusBarBlocks));
        NotifyUpdateUi();
    }

    /// <summary>
    /// Applies the Console module's status-poll intervals to the active real
    /// service (serial singleton or current network instance). Called on shell
    /// build, before a connect opens the port, and live when App Settings or the
    /// console options save (SettingsService.Changed → OnSettingsChanged).
    /// </summary>
    private void ApplyPollIntervals(RealGrblService? service = null)
    {
        service ??= ResolveInner(Grbl) as RealGrblService;
        if (service is null)
            return;
        try
        {
            var options = SenderNG.Modules.Fixed.ConsoleSettingsStore.Load(_settingsService.Global);
            service.PollIntervalMs = options.ReportPollIntervalMs;
            service.IdlePollIntervalMs = options.IdleReportIntervalMs;
        }
        catch
        {
            // Best-effort: keep whatever intervals the service already has.
        }
    }

    /// <summary>Cycle bar Start/Rewind only make sense once a program is loaded.</summary>
    private bool HasProgram => _program is { ProgramRows.Count: > 0 };

    /// <summary>A streaming session is active — its state is the machine run
    /// (the machine runs at most one session at a time).</summary>
    private bool SessionActive => _program is { IsRunning: true };

    /// <summary>The active session is feed-held (paused).</summary>
    private bool SessionPaused => _program?.IsPaused == true;

    private bool IsMachineState(string value) =>
        _machineState.Contains(value, StringComparison.OrdinalIgnoreCase);

    private void OnProgramRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RaiseProgramCommands();

    private void OnProgramRowsChanged()
        => OnPropertyChanged(nameof(StatusBarBlocks));

    /// <summary>
    /// Surfaces macro refusals ("This macro has no code", "Wait for the machine to
    /// stop") on the status bar: an F-key press normally happens while the macro
    /// panel is closed, so its own status line would not be visible. Empty status
    /// means "the last refusal was cleared by a run" — leave the bar alone then,
    /// because other messages may be showing.
    /// </summary>
    private void OnMacrosPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(global::SenderNG.Modules.Plugins.MacroViewModel.Status))
            return;

        var message = _macros?.Status;
        if (string.IsNullOrWhiteSpace(message))
            return;

        UiThread.Post(() => Status = message);
    }

    private void OnProgramPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProgramViewModel.RunMessage) && _program?.RunMessage is { } m)
            Status = m;
        // Session transitions (start / pause / finish) re-gate the cycle bar.
        if (e.PropertyName is nameof(ProgramViewModel.IsRunning) or nameof(ProgramViewModel.IsPaused))
            RaiseProgramCommands();
        // The tool-change card is a view of the program's pending pause.
        if (e.PropertyName is nameof(ProgramViewModel.IsToolChangePromptVisible)
            or nameof(ProgramViewModel.PendingToolChange))
        {
            OnPropertyChanged(nameof(IsRunPromptVisible));
            OnPropertyChanged(nameof(RunPromptHasTool));
            OnPropertyChanged(nameof(RunPromptTitle));
            OnPropertyChanged(nameof(RunPromptMessage));
            OnPropertyChanged(nameof(RunPromptProgress));
            OnPropertyChanged(nameof(RunPromptNote));
            OnPropertyChanged(nameof(HasRunPromptNote));
            OnPropertyChanged(nameof(IsBlockingOverlayVisible));
            (PromptStopCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        }
        // Pause / resume flips the cycle bar label between Start and Resume.
        if (e.PropertyName is nameof(ProgramViewModel.IsPaused))
            OnPropertyChanged(nameof(CycleStartText));
    }

    // Session/program state transitions re-gate the whole cycle bar; the
    // machine-state fallback for the no-program path re-raises from
    // ApplyMachineState.
    private void RaiseProgramCommands()
    {
        (CycleStartCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (FeedHoldCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (StopCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (RewindCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (SaveFileCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CloseFileCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (RotateProgramCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (ArcsToLinesProgramCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CompressProgramCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (WrapProgramCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (UnwrapProgramCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (SendMdiCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanSendMdi));
        OnPropertyChanged(nameof(StatusBarBlocks));
        OnPropertyChanged(nameof(CycleStartText));
    }

    private string DescribeAlarm(int code) =>
        _localization?.TAlarm(code, Grbl.Capabilities.IsGrblHAL)
        ?? GrblAlarmCodes.Describe(code, Grbl.Capabilities.IsGrblHAL)
        ?? Resolve("app.state.alarmUnknown", "Unknown alarm code.");

    private void ApplyState(MachineState state)
    {
        if (state is null) return;
        ApplyMachineState(state.Status, state.AlarmCode);
        UpdateSignals(state);
        ApplyControllerJob(state.SdStreamFile, state.SdStreamProgress);
        ApplyMpgLock(state.IsMpgActive && Grbl.IsConnected);
        ClearTransientErrorOnIdle(state.Status);
    }

    /// <summary>
    /// Apply the pendant-owned input state. This only gates the local UI: controller
    /// telemetry and the console keep running, and releasing MPG sends nothing.
    /// </summary>
    private void ApplyMpgLock(bool locked)
    {
        if (_isMpgLocked == locked)
            return;

        _isMpgLocked = locked;
        OnPropertyChanged(nameof(IsMpgLocked));
        OnPropertyChanged(nameof(IsBlockingOverlayVisible));
        OnPropertyChanged(nameof(IsRunPromptVisible));
        OnPropertyChanged(nameof(RunPromptHasTool));
        OnPropertyChanged(nameof(RunPromptTitle));
        OnPropertyChanged(nameof(RunPromptMessage));
        OnPropertyChanged(nameof(RunPromptProgress));
        OnPropertyChanged(nameof(RunPromptNote));
        OnPropertyChanged(nameof(HasRunPromptNote));
        OnPropertyChanged(nameof(IsLoadPromptVisible));
        RaiseProgramCommands();
        (PromptStopCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (LoadPromptProceedCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (LoadPromptConvertCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (LoadPromptCancelCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (HomeCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (UnlockCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CheckCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (ResetCommand as DelegateCommand)?.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Tracks the controller's own file streaming (grblHAL <c>|SD:pct,file</c>).
    /// Entering the state is announced once and re-gates the whole cycle bar; the
    /// progress text follows every report (the percent changes while the file
    /// streams). A full (0x87) report omits the field mid-job, and the parser keeps
    /// the last value across it, so this only sees null when the job really ended.
    /// </summary>
    private void ApplyControllerJob(string? file, double? progress)
    {
        var wasActive = IsControllerJobActive;
        var isActive = file is not null;
        var progressChanged = _controllerJobProgress != progress;
        var fileChanged = !string.Equals(_controllerJobFile, file, StringComparison.Ordinal);
        if (!wasActive && !isActive && !progressChanged && !fileChanged)
            return;
        _controllerJobFile = file;
        _controllerJobProgress = progress;

        if (isActive != wasActive)
        {
            // An alarm shown with the same status must keep the alarm text: the job
            // message would replace it and never be rewritten until the alarm changes.
            if (!IsMachineState("Alarm"))
                Status = isActive
                    ? LocText.Format("app.msg.controllerJobStarted",
                        "Controller is running {0} from its storage — only hold, resume and stop are available.", file)
                    : LocText.Resolve("app.msg.controllerJobFinished", "Controller file job finished");
            RaiseProgramCommands();
            (HomeCommand as DelegateCommand)?.RaiseCanExecuteChanged();
            (UnlockCommand as DelegateCommand)?.RaiseCanExecuteChanged();
            (CheckCommand as DelegateCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsControllerJobActive));
            OnPropertyChanged(nameof(ControllerJobHint));
        }

        if (fileChanged || progressChanged)
            OnPropertyChanged(nameof(ControllerJobText));
        if (fileChanged)
            OnPropertyChanged(nameof(ControllerJobFile));
        if (progressChanged)
        {
            OnPropertyChanged(nameof(ControllerJobProgress));
            OnPropertyChanged(nameof(IsControllerJobProgressKnown));
            OnPropertyChanged(nameof(IsControllerJobProgressUnknown));
        }
    }

    /// <summary>Shows a controller error line in the status bar and remembers it so
    /// it can be cleared once the machine is usable again.</summary>
    private void ShowTransientError(string message)
    {
        _transientError = message;
        _transientErrorAt = DateTime.UtcNow;
        Status = message;
    }

    /// <summary>A command rejection is a transient condition: once the controller
    /// has been Idle for a moment, remove the message — but only while it is still
    /// the message on screen (an alarm/program/status update wins). The one-second
    /// grace keeps a genuine error visible long enough to read instead of clearing
    /// it on the next 200 ms poll.</summary>
    private void ClearTransientErrorOnIdle(string status)
    {
        if (_transientError is null)
            return;
        if (!status.StartsWith("Idle", StringComparison.OrdinalIgnoreCase))
            return;
        if (DateTime.UtcNow - _transientErrorAt < TimeSpan.FromSeconds(1))
            return;
        if (!string.Equals(Status, _transientError, StringComparison.Ordinal))
        {
            _transientError = null;
            return;
        }
        _transientError = null;
        Status = string.Empty;
    }

    private void UpdateSignals(MachineState state)
    {
        var letters = _info.AxisLetters;
        var num = state.NumAxes;
        num = Math.Clamp(num, 0, letters.Length);
        var optional = state.OptionalSignals;

        if (_signalAxisCount != num || _signalOptionalSignals != optional)
            RebuildSignalStrip(num, optional);

        var sig = state.Signals;
        for (var i = 0; i < SignalIndicators.Count; i++)
            SignalIndicators[i].IsActive = (sig & SignalIndicators[i].Flag) != 0;
    }

    /// <summary>Rebuild the signal strip for a given axis count and optional-signal
    /// set — axis/limit LEDs first, then the always-on machine controls (H/S/R/P),
    /// then the optional signals the controller reports (ioSender's gating). Called
    /// on connect (axis count / $I signals known) and on startup seeding; kept
    /// idempotent so it only runs when the count or the signal set changes.</summary>
    private void RebuildSignalStrip(int numAxes, CNC.Core.Signals optionalSignals)
    {
        SignalIndicators.Clear();
        AxisSignalIndicators.Clear();
        ControlSignalIndicators.Clear();
        var letters = _info.AxisLetters;
        for (var i = 0; i < numAxes; i++)
        {
            var letter = letters[i].ToString();
            var indicator = new SignalIndicator(
                letter, (CNC.Core.Signals)(1 << i), $"Limit {letter}");
            SignalIndicators.Add(indicator);
            AxisSignalIndicators.Add(indicator);
        }
        foreach (var (flag, label, tip) in AlwaysControlSignals)
        {
            var indicator = new SignalIndicator(label, flag, tip);
            SignalIndicators.Add(indicator);
            ControlSignalIndicators.Add(indicator);
        }
        foreach (var (flag, label, tip) in OptionalControlSignals)
        {
            if ((optionalSignals & flag) == 0)
                continue;
            var indicator = new SignalIndicator(label, flag, tip);
            SignalIndicators.Add(indicator);
            ControlSignalIndicators.Add(indicator);
        }
        _signalAxisCount = numAxes;
        _signalOptionalSignals = optionalSignals;
    }

    private void ApplyMachineState(string status, int? alarmCode = null)
    {
        // Re-entering Run from Hold/Door is a RESUME, not a new cycle: the
        // run-time clock continues from where it froze instead of restarting.
        var wasAlarm = _machineState.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase);
        var previousAlarmCode = _alarmCode;
        var wasPaused = _machineState.StartsWith("Hold", StringComparison.OrdinalIgnoreCase) ||
                        _machineState.StartsWith("Door", StringComparison.OrdinalIgnoreCase);
        _machineState = string.IsNullOrWhiteSpace(status) ? "Idle" : status;
        _alarmCode = alarmCode;
        _stateBrush = ResolveStateBrush(_machineState);
        _stateForeground = _machineState.Contains("alarm", StringComparison.OrdinalIgnoreCase)
            ? Brushes.White : Brushes.Black;
        OnPropertyChanged(nameof(MachineState));

        // Surface the alarm once per alarm/code change, in the same "code — human
        // text" shape errors use. Repeated status reports must not spam the bar.
        if (_alarmCode is > 0 && (!wasAlarm || _alarmCode != previousAlarmCode))
        {
            Status = LocalizedFormat(
                "app.msg.alarm", "ALARM:{0} — {1}", _alarmCode.Value, DescribeAlarm(_alarmCode.Value));
        }
        else if (_alarmCode is null && !wasAlarm && _machineState.StartsWith("Alarm", StringComparison.OrdinalIgnoreCase))
        {
            Status = Resolve("app.msg.alarmNoCode",
                "ALARM — controller needs attention; check the status, then unlock or home.");
        }

        // Status-bar run-time field: start the clock on the Run transition and
        // freeze it when the cycle leaves Run (Hold/Idle/Alarm). The periodic
        // status reports refresh the displayed value while running.
        if (_machineState.Equals("run", StringComparison.OrdinalIgnoreCase))
        {
            if (!_isRunning)
            {
                if (wasPaused)
                    _runStopwatch.Start();   // resume from hold: keep counting
                else
                    _runStopwatch.Restart(); // fresh cycle: start from zero
                _isRunning = true;
            }
            OnPropertyChanged(nameof(RunTime));
        }
        else if (_isRunning)
        {
            // Freeze (Hold/Door/Alarm/Idle). Only a fresh Run entry (above)
            // resets the clock; a resume after a pause just starts it again.
            _runStopwatch.Stop();
            _isRunning = false;
            OnPropertyChanged(nameof(RunTime));
        }
        OnPropertyChanged(nameof(MachineStateDisplay));
        OnPropertyChanged(nameof(MachineStateTooltip));
        OnPropertyChanged(nameof(IsCheckMode));
        OnPropertyChanged(nameof(StateBrush));
        OnPropertyChanged(nameof(StateForeground));

        // Cycle bar enablement: the session state gates run controls (Start/Hold/
        // Rewind), and Stop still requires machine Hold (the only state a hard
        // reset makes sense from). The no-program fallback also re-gates here.
        RaiseProgramCommands();
    }

    private static readonly IBrush RunBrush = new SolidColorBrush(Color.Parse("#c8e8c8"));
    private static readonly IBrush AlarmBrush = new SolidColorBrush(Color.Parse("#e04545"));
    private static readonly IBrush IdleBrush = new SolidColorBrush(Color.Parse("#ffe8a0"));
    private static readonly IBrush DefaultBrush = new SolidColorBrush(Color.Parse("#e0e0e0"));

    internal static IBrush ResolveStateBrush(string status)
    {
        if (status.Contains("run", StringComparison.OrdinalIgnoreCase)) return RunBrush;
        if (status.Contains("alarm", StringComparison.OrdinalIgnoreCase)) return AlarmBrush;
        if (status.Contains("idle", StringComparison.OrdinalIgnoreCase)) return IdleBrush;
        if (status.Contains("hold", StringComparison.OrdinalIgnoreCase)) return IdleBrush;
        if (status.Contains("check", StringComparison.OrdinalIgnoreCase)) return IdleBrush;
        return DefaultBrush;
    }

    private static IGrblService ResolveInner(IGrblService service) =>
        service is GrblServiceProxy proxy ? proxy.Inner : service;

    /// <summary>Opens the connect dialog. Public so the app can show it right after startup.</summary>
    public async Task ShowConnectDialogAsync()
    {
        try
        {
            await ConnectWithDialogAsync();
        }
        catch (Exception ex)
        {
            Status = LocText.Format("app.msg.connectFailed", "Connection failed: {0}", ex.Message);
        }
    }

    /// <summary>
    /// Opens the connect dialog (Serial / Network / Demo tabs) and, on confirm,
    /// switches the app to the chosen controller mode. The attempt runs inside the
    /// dialog: it closes only after a controller actually answered, and stays open
    /// with the error visible when it did not. When dialog infra is unavailable
    /// (unit tests) it falls back to the persisted port directly.
    /// </summary>
    private async Task ConnectWithDialogAsync()
    {
        // Unit tests build MainViewModel without a dialog service: connect straight
        // to the persisted port (no auto/first-port magic - that moved into ConnectViewModel).
        if (_dialogs is null)
        {
            var persisted = _settingsService.Load();
            var port = persisted.Connection.SerialPort;
            await ConnectToAsync(port);
            if (Grbl.IsConnected)
            {
                PersistLastConnection(new CNC.Core.ViewModels.ConnectResult(
                    CNC.Core.ViewModels.ConnectMode.Serial, port, 0, null,
                    persisted.Connection.SerialResetMode));
            }
            return;
        }

        var profile = _settingsService.Load();
        var vm = new CNC.Core.ViewModels.ConnectViewModel(profile, _settingsService.Global, _comPorts, UiThread.Post,
            localization: _localization, profiles: _settingsService.AllProfiles(),
            connect: TryConnectFromDialogAsync);
        // No fixed size: the dialog grows/shrinks with its tab content.
        var result = await _dialogs.ShowDialogAsync(vm.Title, vm);
        if (result != true)
        {
            Status = LocText.Resolve("app.msg.connectCancelled", "Connect cancelled");
            return;
        }
        // Success was handled inside TryConnectFromDialogAsync: the profile was
        // activated, the status set, and the working endpoint persisted.
    }

    /// <summary>
    /// One connect attempt for the dialog. Returns a user-facing error when the
    /// attempt failed — the dialog then stays open so the operator can see why and
    /// correct the port/address. Null means the controller answered and the app is
    /// connected. A transport that opens without a controller behind it (wrong TCP
    /// address, controller in DHCP mode, wrong baud) is a failure: otherwise the
    /// dialog would report success and close on a dead link.
    /// </summary>
    private async Task<string?> TryConnectFromDialogAsync(CNC.Core.ViewModels.ConnectResult choice)
    {
        try
        {
            if (choice.ProfileId is { Length: > 0 } pid && pid != _settingsService.Load().Id)
                _settingsService.Activate(pid);

            await ApplyConnectionAsync(choice);

            if (!Grbl.IsConnected)
                return LocText.Resolve("app.msg.connectFailedNoLink",
                    "The connection was not established.");

            if (choice.Mode != CNC.Core.ViewModels.ConnectMode.Demo && !Grbl.Capabilities.IsKnown)
            {
                Grbl.Disconnect();
                return choice.Mode == CNC.Core.ViewModels.ConnectMode.Network
                    ? LocText.Format("app.msg.connectNoResponseNetwork",
                        "No controller answered at {0}. Check the address and port, and whether the controller is configured for Static IP.",
                        choice.Endpoint ?? string.Empty)
                    : LocText.Format("app.msg.connectNoResponseSerial",
                        "The port {0} opened, but no controller answered. Check the baud rate and that the board is running grbl.",
                        choice.Port ?? string.Empty);
            }

            PersistLastConnection(choice);
            return null;
        }
        catch (Exception ex)
        {
            // A half-open session must not outlive a reported failure; the dialog
            // stays open so the next attempt starts from a clean state.
            if (Grbl.IsConnected)
                Grbl.Disconnect();
            return LocText.Format("app.msg.connectFailed", "Connection failed: {0}", ex.Message);
        }
    }

    /// <summary>
    /// Remember the endpoint of a connection that actually worked, so the next
    /// dialog opens pre-filled with values known to reach a controller.
    /// Best-effort: a failed settings write never fails the connection.
    /// </summary>
    private void PersistLastConnection(CNC.Core.ViewModels.ConnectResult choice)
    {
        try
        {
            var profile = _settingsService.Load();
            switch (choice.Mode)
            {
                case CNC.Core.ViewModels.ConnectMode.Network:
                    if (!string.IsNullOrWhiteSpace(choice.Endpoint))
                        profile.Connection.LastNetworkEndpoint = choice.Endpoint!;
                    break;
                case CNC.Core.ViewModels.ConnectMode.Serial:
                    if (!string.IsNullOrWhiteSpace(choice.Port))
                        profile.Connection.LastSerialPort = choice.Port!;
                    if (choice.BaudRate > 0)
                        profile.Connection.LastSerialBaudRate = choice.BaudRate;
                    profile.Connection.SerialResetMode = choice.SerialResetMode;
                    break;
                default:
                    return; // demo carries no endpoint
            }
            _settingsService.Save(profile);
        }
        catch
        {
            // Best-effort persistence; the connection itself already succeeded.
        }
    }

    /// <summary>
    /// Switches the app onto the controller described by <paramref name="choice"/>: the
    /// network transport, the demo service, or the profile's serial port. Shared by the
    /// connect dialog's confirm and the profile-switch pipeline's reconnect, so both take
    /// exactly the same route.
    /// </summary>
    private async Task ApplyConnectionAsync(CNC.Core.ViewModels.ConnectResult choice)
    {
        switch (choice.Mode)
        {
            case CNC.Core.ViewModels.ConnectMode.Network:
                await ConnectNetworkAsync(choice.Endpoint);
                break;
            case CNC.Core.ViewModels.ConnectMode.Demo:
                var active = _settingsService.Load();
                if (active.DemoAxes != choice.DemoAxes)
                {
                    active.DemoAxes = choice.DemoAxes;
                    try
                    {
                        _settingsService.Save(active);
                    }
                    catch
                    {
                        // Best-effort persistence; the demo choice still applies for the session.
                    }
                }
                await ActivateDemoAsync();
                break;
            default:
                // Serial: make sure the DI serial service is active (a previous
                // demo/network session may have swapped the proxy inner).
                SwitchToSerial();
                await ConnectToAsync(choice.Port ?? string.Empty, choice.BaudRate, choice.SerialResetMode);
                break;
        }
    }

    /// <summary>
    /// Connect the network service to a grblHAL endpoint. The scheme selects the
    /// transport: <c>ws://</c>/<c>wss://</c> is WebSocket, a bare host:port is
    /// raw TCP (grblHAL boards may be flashed with only one of the two).
    /// </summary>
    private async Task ConnectNetworkAsync(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)
            || !CNC.Core.Services.NetworkEndpoint.TryParse(endpoint, out var transport, out _, out _, out _))
        {
            Status = LocText.Resolve("app.msg.invalidEndpoint", "Invalid network endpoint");
            return;
        }

        Status = LocText.Format("app.msg.connectingTo", "Connecting to {0}...", endpoint);
        CNC.Core.Abstractions.IGrblTransport networkTransport =
            transport == CNC.Core.Services.NetworkTransport.WebSocket
                ? new CNC.Core.Services.WebSocketGrblTransport()
                : new CNC.Core.Services.TcpGrblTransport();
        var network = new RealGrblService(networkTransport);
        _networkService = network;
        SwapInner(network);
        await ConnectToAsync(endpoint, null);
    }

    private async Task ConnectToAsync(string port, int? baud = null, ConnectResetMode resetMode = ConnectResetMode.None)
    {
        if (string.IsNullOrWhiteSpace(port))
        {
            Status = LocText.Resolve("app.msg.noPortSelected", "No port selected");
            return;
        }

        Status = LocText.Format("app.msg.connectingTo", "Connecting to {0}...", port);
        // Apply the chosen (or profile default) serial baud and the On-connect reset
        // action to the real service before it opens the port (network ignores reset).
        if (ResolveInner(Grbl) is RealGrblService real)
        {
            if (baud is not null)
                real.BaudRate = baud.Value;
            real.SerialResetMode = resetMode;
            ApplyPollIntervals(real);
        }
        await Grbl.ConnectAsync(port);
        IsDemo = ResolveInner(Grbl) is DemoGrblService;
        Status = LocText.Format("app.msg.connectedToPort", "Connected: {0}", port);
    }

    /// <summary>Connection events (connect / disconnect / inner swap) refresh the UI state.</summary>
    private void OnConnectionChanged(object? sender, EventArgs e) =>
        UiThread.Post(UpdateConnectionState);

    /// <summary>Drops the observed controller-job state without a status message
    /// (disconnect, or a reconnect that starts from a clean slate).</summary>
    private void ClearControllerJob()
    {
        if (_controllerJobFile is null && _controllerJobProgress is null)
            return;
        _controllerJobFile = null;
        _controllerJobProgress = null;
        RaiseProgramCommands();
        (HomeCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (UnlockCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CheckCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(IsControllerJobActive));
        OnPropertyChanged(nameof(ControllerJobText));
        OnPropertyChanged(nameof(ControllerJobFile));
        OnPropertyChanged(nameof(ControllerJobProgress));
        OnPropertyChanged(nameof(IsControllerJobProgressKnown));
        OnPropertyChanged(nameof(IsControllerJobProgressUnknown));
        OnPropertyChanged(nameof(CycleStartText));
    }

    private void UpdateConnectionState()
    {
        var connected = Grbl.IsConnected;
        var changed = SetField(ref _isConnected, connected);
        if (!connected)
        {
            ApplyMpgLock(false);
            ClearControllerJob();
        }
        // The target can change without the boolean (a proxy inner swap), so
        // refresh the title on every connection event, not only on state flips.
        OnPropertyChanged(nameof(Title));
        if (!changed)
            return;

        OnPropertyChanged(nameof(MachineStateDisplay));
        OnPropertyChanged(nameof(IsCheckMode));
        OnPropertyChanged(nameof(StateBrush));
        OnPropertyChanged(nameof(StateForeground));
        OnPropertyChanged(nameof(IsRunPromptVisible));
        OnPropertyChanged(nameof(IsBlockingOverlayVisible));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(ShowDisconnect));
        (ConnectCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (DisconnectCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CheckCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        RaiseProgramCommands(); // Start is gated on IsConnected
        if (!connected)
            Status = LocText.Resolve("app.msg.connectionLost", "Controller disconnected — check the cable and reconnect");
    }
}
