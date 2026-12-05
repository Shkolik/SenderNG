/*
 * ProgramViewModel.cs - Program view model
 */

/*

Copyright (c) 2018-2022 Io Engineering (Terje Io)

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
using System.Windows.Input;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Core.Commands;
using SenderNG.Localization;
using SenderNG.ViewModels;
using SenderNG;

namespace SenderNG.Modules.Fixed;

// Status glyphs: "·" idle, "@" in flight (sent, awaiting reply), "✓" ok, "✕" error.
public record GCodeProgramRow(int Line, string Status, string Data, string? Detail);

public record ProgramLimitRow(string Letter, double Min, double Max);

/// <summary>
/// ObservableCollection with bulk-update suppression: mutations between
/// <see cref="BeginUpdate"/> and <see cref="EndUpdate"/> raise no per-item
/// CollectionChanged events; <see cref="EndUpdate"/> raises one Reset. The
/// program list binds to it, so loading/rewinding a 100k-line file no longer
/// forces layout work per row on the UI thread.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    private int _batchDepth;

    public void BeginUpdate() => _batchDepth++;

    public void EndUpdate()
    {
        if (_batchDepth == 0)
            throw new InvalidOperationException("EndUpdate without BeginUpdate");
        if (--_batchDepth == 0)
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_batchDepth == 0)
            base.OnCollectionChanged(e);
    }
}

// ILoadedProgramSource: the read-only program surface external plugins (the
// plotter) resolve from DI — they must not reference this app-assembly type.
public class ProgramViewModel : ViewModelBase, ILoadedProgramSource, IProgramTransformTarget
{
    /// <summary>Which partial-send action owns the current session (null while a
    /// whole-program Run owns it). Drives the scope-aware messages and the
    /// per-line MDI-style echo.</summary>
    private enum LineAction
    {
        None,
        SendSelection,
        RunFromLine,
    }

    private readonly IGrblService? _grbl;
    private readonly SettingsService? _settings;
    private ProgramStreamSession? _session;
    private GCodeProgram? _program;
    private IReadOnlyList<AxisLimits> _limits = [];
    private MachineState _machineState = new();
    private int[] _selectedRows = [];
    private LineAction _lineAction;
    private int _lineActionFirstRow;
    private int _lineActionPlanned;
    // Incremental acked count (O(1) reads): a per-read scan of ProgramRows is
    // O(n) and ProgressText/DoneCount are re-read on EVERY row update, so a
    // scan made a run O(n²) — large programs froze the UI thread for seconds
    // (the plotter header re-read these counters per frontier tick).
    private int _doneCount;
    // The tool change the run is parked on (null when it is not parked on one).
    private ToolChangePrompt? _pendingToolChange;
    // Send order of that block's pause line; its "ok" arrives only after the resume,
    // which is the exact moment the prompt is over - whoever released the hold.
    private int _pendingPauseSequence;
    private IDisposable? _stateSubscription;
    private IDisposable? _workParametersSubscription;

    public ProgramViewModel(IGrblService? grbl = null, SettingsService? settings = null)
    {
        _grbl = grbl;
        _settings = settings;
        RunCommand = new DelegateCommand(_ => _ = RunAsync(), _ => CanRun);
        PauseCommand = new DelegateCommand(_ => Pause(), _ => IsRunning && IsMachineState("Run"));
        ResumeCommand = new DelegateCommand(_ => Resume(), _ => IsRunning && IsMachineState("Hold"));
        StopCommand = new DelegateCommand(_ => _ = StopAsync(), _ => IsRunning);
        // Line actions: MDI-like sends fed from the grid. The command parameter is
        // ignored; the run-from-here start row is the first selected one.
        SendSelectionCommand = new DelegateCommand(_ => _ = SendSelectionAsync(), _ => CanSendSelection);
        RunFromLineCommand = new DelegateCommand(
            _ => _ = RunFromAsync(_selectedRows.Length > 0 ? _selectedRows[0] : -1),
            _ => CanRunFromLine);

        if (_grbl is not null)
        {
            _stateSubscription = _grbl.State.Subscribe(state => UiThread.Post(() =>
            {
                _machineState = state;
                // Do NOT clear the pending tool change here: the prompt is set when the
                // pause line is SENT and the machine reaches Hold a moment later, so the
                // Run reports in between would wipe it before the card could show. The
                // card hides on its own because visibility also requires Hold, and the
                // pause block's "ok" (arriving after the resume) clears the pending block.
                OnPropertyChanged(nameof(IsPaused));
                OnPropertyChanged(nameof(IsToolChangePromptVisible));
                RaiseCommandStates();
            }));

            // Work parameters seed the emulator behind the limits computation:
            // a program loaded before connecting was computed with empty tables
            // (zero offsets, no G28/G30 rows), so recompute when controller data
            // arrives — and whenever offsets change thereafter, keeping G53/
            // G28/G30-driven limits honest.
            _workParametersSubscription = _grbl.WorkParametersChanges.Subscribe(wp => UiThread.Post(() =>
            {
                if (_program is null || LimitRows.Count == 0)
                    return;
                RefreshLimits();
            }));
        }
    }

    /// <summary>Rows with batched change notifications: a big file's load/rewind
    /// adds tens of thousands of items, and an ObservableCollection raises a
    /// CollectionChanged per item — the program list (and every observer) did
    /// layout work per row and the UI froze for seconds. Load/rewind/finalize
    /// wrap their bulk mutations in Begin/EndUpdate; per-line run updates stay
    /// unbatched (the list must track the live frontier row by row).</summary>
    public BatchObservableCollection<GCodeProgramRow> ProgramRows { get; } = new();

    public ObservableCollection<ProgramLimitRow> LimitRows { get; } = new();

    public bool HasLimits => LimitRows.Count > 0;

    /// <summary>Raw program text as loaded (transforms such as height map/rotation rewrite it).</summary>
    public string? LoadedText { get; private set; }

    // ---- ILoadedProgramSource: the plugin-facing program surface ----

    /// <summary>The engine-parsed program behind the rows (null when nothing is loaded).</summary>
    public GCodeProgram? Program => _program;

    /// <summary>The loaded program was replaced or cleared — content observers
    /// (the plotter) rebuild their geometry from <see cref="Program"/> on it.
    /// Raised by both the Open flow and the transforms (they all reload through
    /// <see cref="LoadProgram"/>, so a transformed program is picked up for free).</summary>
    public event Action? ProgramChanged;

    /// <summary>Row count (index-aligned with <see cref="GCodeProgram.Entries"/>).</summary>
    int ILoadedProgramSource.RowCount => ProgramRows.Count;

    ProgramRowState ILoadedProgramSource.GetRowState(int index)
    {
        if (index < 0 || index >= ProgramRows.Count)
            return ProgramRowState.Idle;
        return ProgramRows[index].Status switch
        {
            "@" => ProgramRowState.Sent,
            "\u2713" => ProgramRowState.Ok,
            "\u2715" => ProgramRowState.Error,
            _ => ProgramRowState.Idle,
        };
    }

    int ILoadedProgramSource.SendableCount => SendableCount;

    int ILoadedProgramSource.DoneCount => DoneCount;

    /// <summary>Highest row index whose send state has changed (run frontier as
    /// a row index) — maintained incrementally in <see cref="ApplyUpdate"/>,
    /// reset on load/clear/rewind. O(1) reads (observers bound their recolor
    /// windows with it instead of scanning rows).</summary>
    public int TouchedRow { get; private set; }

    // Raised after any row status/progress change — the status bar's block
    // counter and any other observers re-read their state on it.
    public event Action? RowsChanged;

    // ---- IProgramTransformTarget: the plugin-facing transform surface ----

    /// <summary>Raw program text as loaded (transforms such as height
    /// map/rotation rewrite it) — exposed through <see cref="IProgramTransformTarget"/>
    /// so plugin transforms can read and re-load the program without touching
    /// the app's view-model type.</summary>
    string? IProgramTransformTarget.LoadedText => LoadedText;

    /// <summary>Per-axis program limits (bounding box), as <see cref="AxisLimits"/>
    /// — the transform pivot resolves its corners/center from these. Kept in
    /// sync by <see cref="ApplyLimits"/> / <see cref="ClearProgram"/>.</summary>
    IReadOnlyList<AxisLimits> IProgramTransformTarget.Limits => _limits;

    void IProgramTransformTarget.LoadProgram(GCodeProgram program, string? text)
        => LoadProgram(program, text);

    // Raised while streaming when a row is touched — the view scrolls the send
    // frontier into the middle of the program pane so the queued commands stay
    // visible. The payload is the touched row's index in <see cref="ProgramRows"/>
    // (rows are uniform height, so the index maps to an exact scroll offset).
    public event Action<int>? ScrollRequested;

    /// <summary>Acknowledged sendable rows — O(1) (incrementally tracked in
    /// <see cref="ApplyUpdate"/>; resets on load/clear/rewind).</summary>
    public int DoneCount => _doneCount;

    /// <summary>Sendable lines in the loaded program (comments excluded) — the run's block total.</summary>
    public int SendableCount { get; private set; }

    public string ProgressText => $"{DoneCount}/{SendableCount}";

    /// <summary>True while a program is being parsed/analyzed off the UI thread
    /// (the open-file flow) — the program view shows a loading overlay.</summary>
    public bool IsBusy { get; private set; }

    public bool IsRunning => _session is not null;

    public bool IsPaused => IsRunning && IsMachineState("Hold");

    /// <summary>
    /// True while the run is parked at a program pause: the machine is in Hold and the
    /// line the streamer is waiting on is a pause point (tool change or plain M0). Derived
    /// from the controller state, so it cannot desync and needs no dismiss action.
    /// </summary>
    public bool IsToolChangePromptVisible =>
        _pendingToolChange is not null && IsMachineState("Hold");

    /// <summary>The tool change the run is parked on, or null when it is not parked.</summary>
    public ToolChangePrompt? PendingToolChange => _pendingToolChange;

    /// <summary>Last run summary (started / finished / failed / stopped), surfaces in the status bar.</summary>
    public string? RunMessage { get; private set; }

    public ICommand RunCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand StopCommand { get; }

    // ---- program line actions (MDI fed from the grid) ----

    /// <summary>Sends exactly the selected rows, in file order — the MDI replacement.</summary>
    public DelegateCommand SendSelectionCommand { get; }

    /// <summary>Sends from the first selected row to the program end.</summary>
    public DelegateCommand RunFromLineCommand { get; }

    /// <summary>Selected program rows (0-based, ascending), pushed by the view.</summary>
    public IReadOnlyList<int> SelectedRows => _selectedRows;

    public bool HasSelection => _selectedRows.Length > 0;

    /// <summary>Menu label, carrying the number of rows that will actually be
    /// sent (comments and other non-command rows in the selection are skipped).</summary>
    public string SendSelectionMenuText => LocText.Format(
        "module.program.sendSelection.menu", "Send selected lines ({0})", SendableSelectedCount);

    /// <summary>Menu label for the to-end variant — the first selected row's file line.</summary>
    public string RunFromLineMenuText => _selectedRows.Length > 0
        ? LocText.Format("module.program.runFromLine.menu", "Run from line {0} to end",
            ProgramRows[_selectedRows[0]].Line)
        : LocText.Resolve("module.program.runFromLine", "Run from line");

    public bool CanSendSelection => CanActOnSelectedLines && SendableSelectedCount > 0;

    public bool CanRunFromLine => CanActOnSelectedLines && _selectedRows.Length > 0;

    /// <summary>Shared gate: a raw command may only be injected into an idle
    /// controller (or check mode). Held/moving states are refused — the line would
    /// sit buffered and execute on resume, which is never what clicking a row meant.</summary>
    private bool CanActOnSelectedLines =>
        _grbl?.IsConnected == true && !IsRunning && _program is not null
        && (IsMachineState("Idle") || IsMachineState("Check"));

    private int SendableSelectedCount => _program is null
        ? 0
        : _selectedRows.Count(i => i < _program.Entries.Count && _program.Entries[i].IsSendable);

    /// <summary>Selection pushed by the view; indices are validated against the
    /// loaded rows and kept ascending so a selection send follows file order.</summary>
    public void SetSelection(IEnumerable<int> indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        var picked = indices
            .Where(i => i >= 0 && i < ProgramRows.Count)
            .Distinct()
            .OrderBy(i => i)
            .ToArray();
        if (picked.AsSpan().SequenceEqual(_selectedRows))
            return;
        _selectedRows = picked;
        RefreshLineActionTexts();
    }

    /// <summary>Re-reads the labels/command gates from the current selection.
    /// The view calls it when the context menu opens, so the item texts can never
    /// lag a just-changed selection.</summary>
    public void RefreshLineActionTexts()
    {
        OnPropertyChanged(nameof(SelectedRows));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SendSelectionMenuText));
        OnPropertyChanged(nameof(RunFromLineMenuText));
        OnPropertyChanged(nameof(CanSendSelection));
        OnPropertyChanged(nameof(CanRunFromLine));
        SendSelectionCommand.RaiseCanExecuteChanged();
        RunFromLineCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Raised when the view-model drops the row selection — a partial send
    /// starts with it, and a reload clears it. The view clears the ListBox on it so
    /// no stale highlight survives.</summary>
    public event Action? SelectionCleared;

    private void ClearSelection()
    {
        if (_selectedRows.Length == 0)
            return;
        _selectedRows = [];
        RefreshLineActionTexts();
        SelectionCleared?.Invoke();
    }

    private bool CanRun => _grbl?.IsConnected == true && !IsRunning && ProgramRows.Count > 0 && !IsMachineState("Alarm");

    private bool IsMachineState(string value) =>
        _machineState.Status.StartsWith(value, StringComparison.OrdinalIgnoreCase);

    private void RaiseCommandStates()
    {
        (RunCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (PauseCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (ResumeCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (StopCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        SendSelectionCommand.RaiseCanExecuteChanged();
        RunFromLineCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(CanSendSelection));
        OnPropertyChanged(nameof(CanRunFromLine));
    }

    /// <summary>Loads an engine-parsed program (the Open File path): rows keep
    /// real file line numbers, limits come from the single parse pass. The
    /// limits may arrive precomputed (the app computes them off the UI thread —
    /// the emulator pass is seconds on big files); null falls back to the
    /// inline computation (tests, transforms).</summary>
    public void LoadProgram(GCodeProgram program, string? text, IReadOnlyList<AxisLimits>? limits = null)
    {
        ClearSelection();
        ClearToolChangePrompt();
        _program = program;
        LoadedText = text;
        _doneCount = 0;
        TouchedRow = 0;
        SendableCount = program.Entries.Count(e => e.IsSendable);
        OnPropertyChanged(nameof(HasLimits));
        OnPropertyChanged(nameof(SendableCount));
        OnPropertyChanged(nameof(ProgressText));

        ProgramRows.BeginUpdate();
        ProgramRows.Clear();
        foreach (var entry in program.Entries)
            ProgramRows.Add(new GCodeProgramRow(entry.FileLine, "\u00b7", entry.Text, null));
        ProgramRows.EndUpdate();

        if (limits is not null)
            ApplyLimits(limits);
        else
            RefreshLimits();
        ProgramChanged?.Invoke();
        RowsChanged?.Invoke();
        // A new program always starts at its first line, same as Rewind: the pane
        // may have been scrolled to the previous file's send frontier.
        ScrollRequested?.Invoke(0);
    }

    /// <summary>Rows from a precomputed limits pass (single emulator run, off the UI thread).</summary>
    private void ApplyLimits(IReadOnlyList<AxisLimits> limits)
    {
        _limits = limits ?? [];
        LimitRows.Clear();
        if (limits is not null)
        {
            foreach (var l in limits)
                LimitRows.Add(new ProgramLimitRow(l.Letter.ToString(), l.Min, l.Max));
        }
        OnPropertyChanged(nameof(HasLimits));
    }

    /// <summary>Unloads the loaded program (rows, limits, loaded text) — used
    /// when the active machine profile changes, since a different geometry
    /// invalidates limits and jog semantics.</summary>
    public void ClearProgram()
    {
        ClearSelection();
        ClearToolChangePrompt();
        _program = null;
        LoadedText = null;
        _limits = [];
        ProgramRows.Clear();
        LimitRows.Clear();
        _doneCount = 0;
        TouchedRow = 0;
        SendableCount = 0;
        OnPropertyChanged(nameof(HasLimits));
        OnPropertyChanged(nameof(SendableCount));
        OnPropertyChanged(nameof(ProgressText));
        ProgramChanged?.Invoke();
        RowsChanged?.Invoke();
    }

    private void RefreshLimits()
    {
        LimitRows.Clear();
        if (_program is null)
        {
            _limits = [];
            return;
        }

        var limits = GCodeLimitsCalculator.Compute(_program.Tokens);
        _limits = limits ?? [];
        if (limits is not null)
        {
            foreach (var l in limits)
                LimitRows.Add(new ProgramLimitRow(l.Letter.ToString(), l.Min, l.Max));
        }
        OnPropertyChanged(nameof(HasLimits));
    }

    /// <summary>Load from raw text (probe transforms, tests): parsed by the same engine gate, rows from the entries.</summary>
    public void LoadGCode(string? text) =>
        LoadProgram(GCodeProgram.Parse(text), text);

    /// <summary>Marks the program busy while the open-file flow parses and
    /// analyzes it off the UI thread (the view shows a loading overlay).</summary>
    public void SetBusy(bool busy)
    {
        if (IsBusy == busy)
            return;
        IsBusy = busy;
        OnPropertyChanged(nameof(IsBusy));
    }

    /// <summary>Reset the loaded program to the start: all rows return to the un-sent state and the view scrolls to the first line.</summary>
    public void Rewind()
    {
        ClearToolChangePrompt();
        ProgramRows.BeginUpdate();
        for (var i = 0; i < ProgramRows.Count; i++)
            ProgramRows[i] = ProgramRows[i] with { Status = "\u00b7", Detail = null };
        ProgramRows.EndUpdate();
        _doneCount = 0;
        TouchedRow = 0;
        RowsChanged?.Invoke();
        ScrollRequested?.Invoke(0);
    }

    /// <summary>
    /// Starts streaming the loaded program: rewinds rows, starts the cycle
    /// (realtime cycle-start byte), then sends lines awaiting each "ok".
    /// </summary>
    public async Task RunAsync()
    {
        if (_grbl is null || !_grbl.IsConnected || IsRunning || _program is null || ProgramRows.Count == 0)
            return;

        Rewind();
        _lineAction = LineAction.None;
        var streamer = new GCodeProgramStreamer(_grbl);
        // Direct IProgress (NOT Progress<T>): callbacks from the run loop are
        // marshalled via UiThread — inline when no dispatcher (deterministic
        // unit tests), enqueued before the completion signal on the UI thread
        // (so the dispatcher drains them before Finalize re-raises state).
        _session = streamer.Start(_program, new UiProgress(ApplyUpdate), PostPauseRoutine);
        RunMessage = LocText.Format("module.program.started", "Run started ({0} blocks)", SendableCount);
        OnPropertyChanged(nameof(RunMessage));
        RaiseCommandStates();

        try
        {
            _grbl.SendRealtime(GrblRealtime.CycleStart);
        }
        catch (InvalidOperationException)
        {
            // Not connected between the checks and the byte write; the run will
            // fail on the first line anyway.
        }

        var result = await _session.Completion;
        _session = null;
        Finalize(result);
    }

    /// <summary>
    /// Sends the selected rows to the controller exactly as selected — one line at
    /// a time, awaiting each reply, in file order. This is the MDI replacement: no
    /// modal preamble, no rewind, no CycleStart; the controller's current modes
    /// apply. Stops at a program-end marker and on the first controller error.
    /// </summary>
    public async Task SendSelectionAsync()
    {
        if (!CanSendSelection || _program is null)
            return;
        var rows = _selectedRows.ToArray();
        var plan = ProgramRunPlan.Selection(_program, rows);
        await RunPartialAsync(plan, LineAction.SendSelection, rows, rows[0]);
    }

    /// <summary>
    /// Streams from <paramref name="row"/> to the program end ("run from here").
    /// An out-of-range row falls back to the first selected row.
    /// </summary>
    public async Task RunFromAsync(int row)
    {
        if (!CanRunFromLine || _program is null)
            return;
        var first = row >= 0 && row < ProgramRows.Count
            ? row
            : _selectedRows.Length > 0 ? _selectedRows[0] : -1;
        if (first < 0)
            return;
        var plan = ProgramRunPlan.FromLine(_program, first);
        await RunPartialAsync(plan, LineAction.RunFromLine,
            Enumerable.Range(first, ProgramRows.Count - first), first);
    }

    /// <summary>Shared partial-session body: reset only the scope's rows, start the
    /// streamer on the plan, then finalize with a scope-aware message.</summary>
    private async Task RunPartialAsync(
        ProgramRunPlan plan, LineAction action, IEnumerable<int> scopeRows, int firstRow)
    {
        if (_grbl is null)
            return;

        // The action is committed — drop the grid selection before the first byte.
        // The rows are immutable records, so every status update REPLACES the item
        // and the ListBox's selection model drops that index: a selection left up
        // would erode row by row (sent rows unhighlight, comment rows keep their
        // highlight). One deliberate clear is the honest state.
        ClearSelection();

        ResetRows(scopeRows);
        // The scope's frontier moved back to its first row: only ever LOWER
        // TouchedRow. The plotter treats a regression as a full rescan and depends
        // on monotonicity; advancing it here would leave the run's own Sent rows
        // outside its apply window (empty window → never recolored).
        TouchedRow = Math.Min(TouchedRow, Math.Max(0, firstRow - 1));

        _lineAction = action;
        _lineActionFirstRow = firstRow;
        _lineActionPlanned = plan.Entries.Count(e => e.IsSendable);

        var streamer = new GCodeProgramStreamer(_grbl);
        _session = streamer.Start(plan, new UiProgress(ApplyUpdate), PostPauseRoutine);
        RunMessage = action == LineAction.SendSelection
            ? LocText.Format("module.program.startedSelection", "Sending {0} blocks", _lineActionPlanned)
            : LocText.Format("module.program.startedFromLine", "Running from line {0} ({1} blocks)",
                ProgramRows[firstRow].Line, _lineActionPlanned);
        OnPropertyChanged(nameof(RunMessage));
        RaiseCommandStates();
        RowsChanged?.Invoke();

        ProgramRunResult result;
        try
        {
            result = await _session.Completion;
        }
        finally
        {
            _session = null;
        }
        Finalize(result);
    }

    /// <summary>Returns the scope's rows to "not sent" before a partial session,
    /// leaving the rest of the grid untouched. One batched Reset — the same
    /// suppression a rewind relies on — so a large range costs one layout pass.</summary>
    private void ResetRows(IEnumerable<int> indices)
    {
        var toReset = new List<int>();
        foreach (var i in indices)
        {
            if (i < 0 || i >= ProgramRows.Count)
                continue;
            if (ProgramRows[i].Status != "\u00b7" || ProgramRows[i].Detail is not null)
                toReset.Add(i);
        }
        if (toReset.Count == 0)
            return;

        ProgramRows.BeginUpdate();
        foreach (var i in toReset)
        {
            var row = ProgramRows[i];
            if (row.Status == "\u2713")
                _doneCount--;
            ProgramRows[i] = row with { Status = "\u00b7", Detail = null };
        }
        ProgramRows.EndUpdate();
        OnPropertyChanged(nameof(ProgressText));
    }

    /// <summary>Feed-hold pause: halts motion; the send loop observes Hold and waits.</summary>
    public void Pause()
    {
        if (!IsRunning || !IsMachineState("Run"))
            return;
        try { _grbl?.SendRealtime(GrblRealtime.FeedHold); } catch (InvalidOperationException) { }
    }

    /// <summary>Resumes a paused run (cycle start while the machine is Held).</summary>
    public void Resume()
    {
        if (!IsRunning || !IsMachineState("Hold"))
            return;
        try { _grbl?.SendRealtime(GrblRealtime.CycleStart); } catch (InvalidOperationException) { }
    }

    /// <summary>
    /// Aborts the run: stops sending immediately and halts motion with a controlled
    /// stop. grblHAL gets the 0x19 controlled stop (lands in Hold, no alarm); classic
    /// grbl has no 0x19, so it feed-holds and the user's cycle-bar Stop resets.
    /// </summary>
    public async Task StopAsync()
    {
        var session = _session;
        if (session is null)
            return;

        // Stop at a program pause: the hold is the controller's M0, so it has to be
        // released or the machine would sit in Hold with no session attached. Nothing is
        // buffered past the pause (the streamer stops at it), so cycle start can only
        // return the controller to Idle where it stands - no motion, no position loss.
        var releasePause = _pendingToolChange is not null && IsMachineState("Hold");

        session.Stop();
        if (releasePause)
        {
            try { _grbl?.SendRealtime(GrblRealtime.CycleStart); } catch (InvalidOperationException) { }
        }
        else if (IsMachineState("Run"))
        {
            var code = GrblRealtime.ProgramStopByte(_grbl?.Capabilities.IsGrblHAL == true);
            try { _grbl?.SendRealtime(code); } catch (InvalidOperationException) { }
        }

        ClearToolChangePrompt();
        await session.Completion; // Finalize runs in RunAsync's continuation
    }

    /// <summary>Cycle bar sent a hard reset (Stop while Held): end the session without resuming.</summary>
    public void OnHardReset()
    {
        _session?.Stop();
    }

    private sealed class UiProgress : IProgress<ProgramLineUpdate>
    {
        private readonly Action<ProgramLineUpdate> _apply;
        public UiProgress(Action<ProgramLineUpdate> apply) => _apply = apply;
        public void Report(ProgramLineUpdate value) => UiThread.Post(() => _apply(value));
    }

    private void ApplyUpdate(ProgramLineUpdate update)
    {
        var index = update.Sequence - 1;
        if (index < 0 || index >= ProgramRows.Count)
            return;

        var row = ProgramRows[index];
        if (row.Status == "\u2713")
            _doneCount--; // a re-sent line loses its previous ack
        var updated = update.Status switch
        {
            ProgramLineStatus.Sent => row with { Status = "@" },
            ProgramLineStatus.Ok => row with { Status = "\u2713", Detail = null },
            _ => row with { Status = "\u2715", Detail = update.Detail },
        };
        if (updated.Status == "\u2713")
            _doneCount++;
        if (index > TouchedRow)
            TouchedRow = index;
        ProgramRows[index] = updated;
        if (update.Status == ProgramLineStatus.Sent)
            TrackToolChange(update.Sequence);
        else if (update.Status == ProgramLineStatus.Ok && update.Sequence == _pendingPauseSequence)
            ClearToolChangePrompt(); // the pause block returned - the hold was released
        OnPropertyChanged(nameof(ProgressText));
        if (_lineAction != LineAction.None)
        {
            // MDI-style echo for the partial sends: the status bar shows the block
            // that is executing, so a batch is not a stream of anonymous "ok"s.
            RunMessage = LocText.Format("module.program.sendingLine", "Line {0}: {1}", updated.Line, updated.Data);
            OnPropertyChanged(nameof(RunMessage));
        }
        RowsChanged?.Invoke();
        ScrollRequested?.Invoke(index);
    }

    /// <summary>
    /// The run-failure message. A rejected <c>M6</c> gets the located explanation the
    /// operator can act on; everything else keeps the controller's own reply, which is
    /// what the console shows and what a bug report needs.
    /// </summary>
    private string DescribeFailure(ProgramRunResult result)
    {
        var error = result.Error ?? string.Empty;
        var entry = result.FailedEntry;
        if (entry is not null && _program is not null
            && entry.Text.Contains("M6", StringComparison.OrdinalIgnoreCase))
        {
            var block = _program.ToolChanges.FirstOrDefault(b => b.M6FileLine == entry.FileLine);
            if (block is not null)
            {
                return LocText.Format("module.program.toolChangeUnsupported",
                    "Line {0}: M6 - this controller does not support tool changes. Convert the file, or set the machine profile to pause at tool changes. ({1})",
                    entry.FileLine, error);
            }
        }

        return LocText.Format("module.program.failed", "Run failed: {0}", error);
    }

    /// <summary>
    /// The lines the run sends right after a pause block's "ok" - the tool-length setter
    /// routine, built from the machine profile's numbers. Resolved AT the pause, so the
    /// coordinate system and work offset are the ones in force then (a program may switch
    /// WCS mid-file). Empty for any other line, when the routine is off, when the numbers
    /// are unusable, or when the controller owns the tool change (native M6/ATC).
    /// </summary>
    private IReadOnlyList<string> PostPauseRoutine(int sequence)
    {
        if (_settings is null || _program is null)
            return [];

        if (!_program.ToolChanges.Any(block => block.Sequence == sequence))
            return [];

        var profile = _settings.Load();
        if (profile.ToolChangeMode == ToolChangeMode.Native)
            return [];

        var config = ProgramConfigStore.Load(profile).ToToolSetter();
        if (!config.Enabled || !config.IsValid)
            return [];

        // The G10 line targets the coordinate system active now, and the plate's work Z
        // comes from the tool in the spindle before the change - the controller must have
        // reported its offsets, or we must not guess.
        return ToolSetterRoutine.TryWorkReference(_grbl?.WorkParameters, config, out var wcsIndex, out var plateWorkZ)
            ? ToolSetterRoutine.Build(config, wcsIndex, plateWorkZ)
            : [];
    }

    /// <summary>Remembers the pause the streamer is parked on, so the shell can show the
    /// card. Any other line clears it; a bare M0 (no tool change) still gets the card.</summary>
    private void TrackToolChange(int sequence)
    {
        var blocks = _program?.ToolChanges;
        if (blocks is not null)
        {
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i].Sequence != sequence)
                    continue;

                _pendingToolChange = new ToolChangePrompt(
                    blocks[i].Tool, blocks[i].Message, i + 1, blocks.Count);
                _pendingPauseSequence = sequence;
                OnPropertyChanged(nameof(PendingToolChange));
                OnPropertyChanged(nameof(IsToolChangePromptVisible));
                return;
            }
        }

        ClearToolChangePrompt();

        if (_program is not null && sequence >= 1 && sequence <= _program.Entries.Count
            && ToolChangeScan.IsProgramPause(_program.Entries[sequence - 1].Text))
        {
            _pendingToolChange = new ToolChangePrompt(null, null, 0, 0);
            _pendingPauseSequence = sequence;
            OnPropertyChanged(nameof(PendingToolChange));
            OnPropertyChanged(nameof(IsToolChangePromptVisible));
        }
    }

    private void ClearToolChangePrompt()
    {
        if (_pendingToolChange is null)
            return;

        _pendingToolChange = null;
        _pendingPauseSequence = 0;
        OnPropertyChanged(nameof(PendingToolChange));
        OnPropertyChanged(nameof(IsToolChangePromptVisible));
    }

    private void Finalize(ProgramRunResult result)
    {
        ClearToolChangePrompt();
        // Lines still in flight never resolved; return them to idle.
        ProgramRows.BeginUpdate();
        for (var i = 0; i < ProgramRows.Count; i++)
        {
            if (ProgramRows[i].Status == "@")
                ProgramRows[i] = ProgramRows[i] with { Status = "\u00b7" };
        }
        ProgramRows.EndUpdate();

        RunMessage = _lineAction switch
        {
            LineAction.SendSelection => result.Outcome switch
            {
                ProgramRunOutcome.Completed when result.LinesOk < _lineActionPlanned =>
                    LocText.Format("module.program.sentSelectionCut",
                        "Sent {0} blocks — program end reached, {1} not sent",
                        result.LinesOk, _lineActionPlanned - result.LinesOk),
                ProgramRunOutcome.Completed =>
                    LocText.Format("module.program.sentSelection", "Sent {0} blocks", result.LinesOk),
                ProgramRunOutcome.Failed =>
                    DescribeFailure(result),
                _ => LocText.Resolve("module.program.stopped", "Run stopped"),
            },
            LineAction.RunFromLine => result.Outcome switch
            {
                ProgramRunOutcome.Completed =>
                    LocText.Format("module.program.sentFromLine", "Run from line {0} finished ({1} blocks)",
                        _lineActionFirstRow < ProgramRows.Count ? ProgramRows[_lineActionFirstRow].Line : _lineActionFirstRow + 1,
                        result.LinesOk),
                ProgramRunOutcome.Failed =>
                    DescribeFailure(result),
                _ => LocText.Resolve("module.program.stopped", "Run stopped"),
            },
            _ => result.Outcome switch
            {
                ProgramRunOutcome.Completed =>
                    LocText.Format("module.program.finished", "Run finished ({0} blocks)", result.LinesOk),
                ProgramRunOutcome.Failed =>
                    DescribeFailure(result),
                _ => LocText.Resolve("module.program.stopped", "Run stopped"),
            },
        };
        _lineAction = LineAction.None;
        _lineActionPlanned = 0;
        OnPropertyChanged(nameof(RunMessage));
        RaiseCommandStates();
        RowsChanged?.Invoke();
    }
}

/// <summary>
/// The tool change a run is parked on, ready to display: the CAM's tool number and
/// message when the file wrote them, and the block's position ("2 of 5") so the operator
/// knows how much of the job is left to set up.
/// </summary>
public sealed record ToolChangePrompt(int? Tool, string? Message, int Index, int Count)
{
    /// <summary>True when the CAM wrote a tool number - a bare pause has none.</summary>
    public bool HasTool => Tool is > 0;
}
