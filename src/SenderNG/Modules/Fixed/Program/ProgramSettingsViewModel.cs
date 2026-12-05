/*
 * ProgramSettingsViewModel.cs - Program module settings (App Settings leaf)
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

using System;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using CNC.GCode;
using SenderNG.Core.Commands;
using SenderNG.ViewModels;

namespace SenderNG.Modules.Fixed;

/// <summary>A compress comment-mode choice, with a locale-aware display name.
/// INPC so a locale switch can rename the item in place without touching the
/// selection (a rebuilt list would re-push SelectedIndex through the ComboBox).</summary>
public sealed class CommentModeOption : ViewModelBase
{
    public CommentModeOption(GCodeCommentMode mode, string localeKey, string localeFallback)
    {
        Mode = mode;
        LocaleKey = localeKey;
        LocaleFallback = localeFallback;
    }

    public GCodeCommentMode Mode { get; }

    internal string LocaleKey { get; }
    internal string LocaleFallback { get; }

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }
}

/// <summary>A "files with tool changes" choice, with a locale-aware display name.</summary>
public sealed class ToolChangeModeOption : ViewModelBase
{
    public ToolChangeModeOption(ToolChangeMode mode, string localeKey, string localeFallback)
    {
        Mode = mode;
        LocaleKey = localeKey;
        LocaleFallback = localeFallback;
    }

    public ToolChangeMode Mode { get; }

    internal string LocaleKey { get; }
    internal string LocaleFallback { get; }

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }
}

/// <summary>
/// Program settings leaf: how the Compress transform treats comment tokens.
/// Profile-scoped (ProgramConfigStore section), persisted on selection and
/// re-synced when the profile changes while the dialog is open. Option names
/// re-resolve when the active locale changes, so the dropdown stays live.
/// </summary>
public class ProgramSettingsViewModel : ViewModelBase, IDisposable
{
    private readonly SettingsService _settings;
    private readonly MachineProfile _profile;
    private readonly SenderNG.Core.Localization.LocalizationService? _loc;
    private readonly IGrblService? _grbl;
    private int _selectedIndex;

    private bool _useToolSetter;
    private double _setterX;
    private double _setterY;
    private double _setterZ;
    private double _setterApproachZ;
    private int _selectedToolChangeMode;
    private string _testResult = string.Empty;

    public ProgramSettingsViewModel(SettingsService settings, SenderNG.Core.Localization.LocalizationService? loc = null,
        IGrblService? grbl = null)
    {
        _settings = settings;
        _profile = settings.Load();
        _loc = loc;
        _grbl = grbl;
        TestRoutineCommand = new DelegateCommand(_ => _ = TestRoutineAsync(),
            _ => _grbl is { IsConnected: true } && IsRoutineValid);

        var toolSetter = ProgramConfigStore.Load(_profile);
        _useToolSetter = toolSetter.UseToolSetter;
        _setterX = toolSetter.SetterX;
        _setterY = toolSetter.SetterY;
        _setterZ = toolSetter.SetterZ;
        _setterApproachZ = toolSetter.SetterApproachZ;

        // "Files with tool changes" — the same profile switch the load card writes.
        ToolChangeModeOptions =
        [
            new ToolChangeModeOption(ToolChangeMode.Ask, "module.program.toolChange.ask",
                "Ask on open"),
            new ToolChangeModeOption(ToolChangeMode.Native, "module.program.toolChange.proceed",
                "Proceed (send M6)"),
            new ToolChangeModeOption(ToolChangeMode.Pause, "module.program.toolChange.convert",
                "Convert to pauses"),
        ];
        _selectedToolChangeMode = IndexOfMode(_profile.ToolChangeMode);

        // Two meaningful modes: ';' remark lines never tokenize, so they are
        // dropped by ANY token-level transform regardless — the choice is only
        // whether (...) CAM comments survive.
        Options =
        [
            new CommentModeOption(GCodeCommentMode.Keep,
                "module.program.compressComments.keep", "Keep comments"),
            new CommentModeOption(GCodeCommentMode.StripAll,
                "module.program.compressComments.stripAll", "Strip all comments"),
        ];
        Relocalize();

        var saved = ProgramConfigStore.Load(_profile).CompressCommentMode;
        var index = IndexOf(saved);
        _selectedIndex = index >= 0 ? index : 0;

        _settings.Changed += OnSettingsChanged;
        if (loc is not null)
            loc.Changed += OnLocalizationChanged;
    }

    public IReadOnlyList<CommentModeOption> Options { get; }

    /// <summary>"Files with tool changes": Ask (default), Proceed (send M6), Convert to pauses.
    /// The same profile setting the load card's "remember" writes.</summary>
    public IReadOnlyList<ToolChangeModeOption> ToolChangeModeOptions { get; }

    public int SelectedToolChangeMode
    {
        get => _selectedToolChangeMode;
        set
        {
            if (!SetField(ref _selectedToolChangeMode, value))
                return;
            _profile.ToolChangeMode = ToolChangeModeOptions[value].Mode;
            try { _settings.Save(_profile); } catch { /* best effort */ }
            OnPropertyChanged(nameof(ShowToolSetter));
        }
    }

    private int IndexOfMode(ToolChangeMode mode)
    {
        for (var i = 0; i < ToolChangeModeOptions.Count; i++)
            if (ToolChangeModeOptions[i].Mode == mode)
                return i;
        return 0; // Ask
    }

    /// <summary>Re-resolve the option display names in the active locale (in place).</summary>
    public void Relocalize()
    {
        foreach (var option in Options)
            option.Name = _loc?.Resolve(option.LocaleKey, option.LocaleFallback) ?? option.LocaleFallback;
        foreach (var option in ToolChangeModeOptions)
            option.Name = _loc?.Resolve(option.LocaleKey, option.LocaleFallback) ?? option.LocaleFallback;
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (SetField(ref _selectedIndex, value))
                Save();
        }
    }

    // ---- post-tool-change tool-length routine ----

    /// <summary>Hidden on a machine whose controller performs the tool change itself
    /// (native M6 / ATC): there the controller owns the offsets and injected motion
    /// would fight its cycle.</summary>
    public bool ShowToolSetter => _profile.ToolChangeMode != ToolChangeMode.Native;

    /// <summary>Run the setter routine after every tool change.</summary>
    public bool UseToolSetter
    {
        get => _useToolSetter;
        set
        {
            if (!SetField(ref _useToolSetter, value))
                return;
            Save();
            RefreshRoutine();
            OnPropertyChanged(nameof(ShowRoutine));
        }
    }

    public double SetterX
    {
        get => _setterX;
        set { if (SetField(ref _setterX, value)) { Save(); RefreshRoutine(); } }
    }

    public double SetterY
    {
        get => _setterY;
        set { if (SetField(ref _setterY, value)) { Save(); RefreshRoutine(); } }
    }

    public double SetterZ
    {
        get => _setterZ;
        set { if (SetField(ref _setterZ, value)) { Save(); RefreshRoutine(); } }
    }

    public double SetterApproachZ
    {
        get => _setterApproachZ;
        set { if (SetField(ref _setterApproachZ, value)) { Save(); RefreshRoutine(); } }
    }

    /// <summary>Preview and test only mean something with the routine switched on.</summary>
    public bool ShowRoutine => _useToolSetter;

    /// <summary>The routine exactly as it will be sent. The <c>G10</c> line needs the
    /// controller's current work offset, so offline it stays symbolic.</summary>
    public string GeneratedRoutine
    {
        get
        {
            var config = ToConfig();
            return ToolSetterRoutine.TryWorkReference(_grbl?.WorkParameters, config, out var wcsIndex, out var plateWorkZ)
                ? string.Join(Environment.NewLine, ToolSetterRoutine.Build(config, wcsIndex, plateWorkZ))
                : string.Join(Environment.NewLine, ToolSetterRoutine.Preview(config));
        }
    }

    /// <summary>Empty when the numbers can produce a safe routine.</summary>
    public string RoutineProblem => ToConfig().Problem ?? string.Empty;

    public bool HasRoutineProblem => RoutineProblem.Length > 0;

    public bool IsRoutineValid => ToConfig().IsValid;

    /// <summary>"Test routine": runs it in check mode, so the controller validates every
    /// word without moving — the ready-or-rejected answer the operator needs before
    /// trusting it in a job.</summary>
    public DelegateCommand TestRoutineCommand { get; }

    public string TestResult
    {
        get => _testResult;
        private set => SetField(ref _testResult, value);
    }

    public async Task TestRoutineAsync()
    {
        TestResult = string.Empty;
        var config = ToConfig();
        if (!ToolSetterRoutine.TryWorkReference(_grbl?.WorkParameters, config, out var wcsIndex, out var plateWorkZ))
        {
            TestResult = Resolve("module.program.toolSetterNoOffsets",
                "The controller has not reported its work offsets yet - connect and wait for the status.");
            return;
        }

        var lines = ToolSetterRoutine.Build(config, wcsIndex, plateWorkZ);
        if (lines.Count == 0)
        {
            TestResult = RoutineProblem;
            return;
        }

        if (_grbl is not { IsConnected: true })
        {
            TestResult = Resolve("module.program.toolSetterNotConnected", "Connect the controller to test the routine.");
            return;
        }

        try
        {
            await _grbl.SendAsync("$C"); // check mode: parse everything, move nothing
            foreach (var line in lines)
            {
                var reply = await _grbl.SendProgramLineAsync(line);
                if (reply.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                {
                    TestResult = $"{line} — {reply}";
                    return;
                }
            }

            TestResult = Resolve("module.program.toolSetterReady",
                "Accepted — the routine is ready (check mode, nothing moved).");
        }
        catch (Exception ex)
        {
            TestResult = ex.Message;
        }
        finally
        {
            try { await _grbl.SendAsync("$C"); } catch { /* leaving check mode is best effort */ }
        }
    }

    private ToolSetterConfig ToConfig() => new()
    {
        Enabled = _useToolSetter,
        X = _setterX,
        Y = _setterY,
        Z = _setterZ,
        ApproachZ = _setterApproachZ,
    };

    private void RefreshRoutine()
    {
        OnPropertyChanged(nameof(GeneratedRoutine));
        OnPropertyChanged(nameof(RoutineProblem));
        OnPropertyChanged(nameof(HasRoutineProblem));
        OnPropertyChanged(nameof(IsRoutineValid));
        OnPropertyChanged(nameof(ShowRoutine));
        TestRoutineCommand.RaiseCanExecuteChanged();
    }

    private string Resolve(string key, string fallback) => _loc?.Resolve(key, fallback) ?? fallback;

    private void OnSettingsChanged()
    {
        // Profile may have switched while the dialog was open — re-sync.
        var config = ProgramConfigStore.Load(_settings.Load());
        var index = IndexOf(config.CompressCommentMode);
        _selectedIndex = index >= 0 ? index : 0;
        _useToolSetter = config.UseToolSetter;
        _setterX = config.SetterX;
        _setterY = config.SetterY;
        _setterZ = config.SetterZ;
        _setterApproachZ = config.SetterApproachZ;
        _selectedToolChangeMode = IndexOfMode(_settings.Load().ToolChangeMode);
        OnPropertyChanged(nameof(SelectedIndex));
        OnPropertyChanged(nameof(SelectedToolChangeMode));
        OnPropertyChanged(nameof(UseToolSetter));
        OnPropertyChanged(nameof(ShowToolSetter));
        OnPropertyChanged(nameof(SetterX));
        OnPropertyChanged(nameof(SetterY));
        OnPropertyChanged(nameof(SetterZ));
        OnPropertyChanged(nameof(SetterApproachZ));
        RefreshRoutine();
    }

    private bool _disposed;

    private void OnLocalizationChanged(object? sender, EventArgs e) => Relocalize();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        if (_loc is not null)
            _loc.Changed -= OnLocalizationChanged;
    }

    private int IndexOf(GCodeCommentMode mode)
    {
        for (var i = 0; i < Options.Count; i++)
            if (Options[i].Mode == mode)
                return i;
        return -1;
    }

    private void Save()
    {
        try
        {
            var config = ProgramConfigStore.Load(_profile);
            config.CompressCommentMode = Options[SelectedIndex].Mode;
            config.UseToolSetter = UseToolSetter;
            config.SetterX = _setterX;
            config.SetterY = _setterY;
            config.SetterZ = _setterZ;
            config.SetterApproachZ = _setterApproachZ;
            ProgramConfigStore.Save(_profile, config);
            _settings.Save(_profile);
        }
        catch
        {
            // Best-effort persistence; settings still apply for the session.
        }
    }
}