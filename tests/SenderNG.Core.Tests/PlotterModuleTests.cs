/*
 * PlotterModuleTests.cs
 *
 * The plotter ships as a true external plugin (own DLL, Modules/ scan). These
 * tests pin the module contract (id, panel hint, locale keys, plugin metadata)
 * the same way ConverterTests do, the ScanDirectory discovery of the staged
 * DLL, and the view model's plane slicing (foam two-carriage decomposition,
 * letter resolution, frontier mapping) against stubs.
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


using System.Text;
using Avalonia.Controls;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Localization;
using SenderNG.Core.Modules;
using SenderNG.Modules.Fixed;
using SenderNG.Modules.Plotter;
using SenderNG.Modules.Plotter.Settings;

namespace SenderNG.Core.Tests;

public class PlotterModuleTests
{
    [Fact]
    public void Module_exposes_contract_identity()
    {
        var module = new PlotterModule();

        Assert.Equal("plotter", module.Id);
        Assert.Equal(PanelHint.Center, module.Panel);
        Assert.True(module.IsVisibleByDefault);
        Assert.True(module.CanHide);
        Assert.Equal(22, module.Order);
        Assert.Empty(module.HotKeys);
    }

    [Fact]
    public void Module_declares_locale_keys_with_english_fallbacks()
    {
        var module = new PlotterModule();

        Assert.Equal("Plot", module.LocalizationKeys["module.plotter.name"]);
        Assert.Equal("Plot", module.Name);
        Assert.False(string.IsNullOrWhiteSpace(module.Description));
    }

    /// <summary>Every key the module DECLARES must exist in both catalogs.
    ///
    /// <para><c>LocalizationKeys</c> is the module's own list of the strings it
    /// produces — <c>ILocalizedModule</c> documents it as such, and the 3D sibling
    /// declares its own <c>settings.*</c> keys the same way. Before the view chrome
    /// landed this list held 8 while the catalogs carried 20, and nothing
    /// cross-checked the two - so deleting a key such as
    /// <c>module.plotter.noMotion</c> from BOTH files was invisible: the en/ru
    /// drift guard passes when the two agree, and every one of those labels has a
    /// hardcoded English fallback in the view model, so the result was a silently
    /// untranslated status line rather than a failure.</para>
    ///
    /// <para>One-directional on purpose, i.e. declared ⊆ catalog. Nothing at runtime
    /// reads this dictionary, so an extra catalog key still resolves; the risk worth
    /// guarding is a declared key that resolves to nothing.</para>
    ///
    /// <para>Kept here, next to the module contract, rather than in
    /// <c>PlotterLocaleTests</c> because the subject is the module's declaration;
    /// that file owns the catalogs. Reads the source tree through the same
    /// walk-up, so a mutation needs no rebuild.</para></summary>
    [Fact]
    public void Every_declared_locale_key_exists_in_both_catalogs()
    {
        var module = new PlotterModule();

        foreach (var locale in new[] { "en.json", "ru.json" })
        {
            var keys = CatalogKeys(locale);
            foreach (var key in module.LocalizationKeys.Keys)
            {
                Assert.True(
                    keys.Contains(key),
                    $"LocalizationKeys declares {key} but {locale} has no entry for it");
            }
        }
    }

    /// <summary>Keys in a source-tree catalog — the catalogs are source data, and
    /// the staged copies are asserted separately by
    /// <c>PlotterLocaleTests.The_staged_catalogs_ship_the_keys</c>. Reuses that
    /// file's walk-up rather than repeating it: a near-identical second copy that
    /// lacked the <c>.git</c> root stop would climb past this worktree into the
    /// main checkout above it and validate the wrong files.</summary>
    private static HashSet<string> CatalogKeys(string file)
    {
        var path = Localization.PlotterLocaleTests.LocalePath(file);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        return doc.RootElement.GetProperty("strings").EnumerateObject()
            .Select(p => p.Name).ToHashSet();
    }

    [Fact]
    public void Module_carries_plugin_metadata()
    {
        var module = new PlotterModule();

        Assert.False(string.IsNullOrWhiteSpace(module.Version));
        Assert.False(string.IsNullOrWhiteSpace(module.Author));
        Assert.False(string.IsNullOrWhiteSpace(module.License));
    }

    [Fact]
    public void ScanDirectory_discovers_the_staged_plotter_dll()
    {
        // The plugin DLL is staged into this project's OutputDir/Modules (same
        // Link trick the app csproj uses) — the real drop-in path.
        var dir = Path.Combine(AppContext.BaseDirectory, "Modules");
        Assert.True(Directory.Exists(dir), "plugin staging missing — rebuild the test project: " + dir);

        var sc = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        ModuleCatalog.ScanDirectory(sc, dir);


        // LoadFrom context: match by full name, not compile-time type identity.
        Assert.Contains(sc, d => d.ServiceType.FullName == "SenderNG.Modules.Plotter.PlotterModule");

        using var sp = sc.BuildServiceProvider();
        var modules = sp.GetServices<IModule>().ToList();
        Assert.Contains(modules, m => m.Id == "plotter");
    }

    // ---- View-model slicing ----

    private sealed class StubProgramSource : ILoadedProgramSource
    {
        public CNC.Core.Services.GCodeProgram? Program { get; set; }
        public event System.Action? ProgramChanged;
#pragma warning disable CS0067 // Test stub: RowsChanged stays unraised.
        public event System.Action? RowsChanged;
#pragma warning restore CS0067
        public int RowCount => Program?.Entries.Count ?? 0;
        public int SendableCount => Program?.Entries.Count(e => e.IsSendable) ?? 0;
        public int DoneCount => 0;
        public int TouchedRow { get; private set; }
        public ProgramRowState GetRowState(int index) => ProgramRowState.Idle;
        public bool IsRunning { get; set; }

        public void SetProgram(string gcode) =>
            Program = CNC.Core.Services.GCodeProgram.Parse(gcode);

        public void Load(string gcode)
        {
            SetProgram(gcode);
            TouchedRow = 0;
            ProgramChanged?.Invoke();
        }

        public void RaiseRowsChanged() => RowsChanged?.Invoke();
    }

    private sealed class StubGrbl : IGrblService
    {
        // Minimal stub in the SpyGrbl pattern: only the members without default
        // implementations; Capabilities is overridden to report the letters.
        private readonly string _letters;

        public StubGrbl(string letters = "XYZA") => _letters = letters;

        public bool IsConnected => false;
        public ControllerCapabilities Capabilities => ControllerCapabilities.Full with { AxisLetters = _letters };
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Never<MachineState>();
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    /// <summary>A controller double whose state stream the test pushes (the
    /// Skia plotter's start-position snapshot reads it).</summary>
    private sealed class PushStateGrbl : IGrblService
    {
        private readonly System.Reactive.Subjects.Subject<MachineState> _state = new();

        public bool IsConnected => true;

        public ControllerCapabilities Capabilities =>
            ControllerCapabilities.Full with { NumAxes = 3, AxisLetters = "XYZ" };

        public IObservable<MachineState> State => _state;

        public void Push(MachineState state) => _state.OnNext(state);

        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    private static (PlotterViewModel Vm, StubProgramSource Source) MakeVm(
        string machineTypeId = MachineTypes.Mill, string axisLetters = "XYZA",
        System.Action<MachineProfile>? configure = null)
    {
        var source = new StubProgramSource();
        return (MakeVmAround(source, machineTypeId, axisLetters, configure: configure), source);
    }

    /// <summary>Builds a plotter view model around a caller-supplied program
    /// surface — the live-overlay tests drive the real app <see cref="ProgramViewModel"/>
    /// (the ILoadedProgramSource implementation) instead of the stub.
    /// <paramref name="configure"/> runs against the saved profile before the view
    /// model resolves it, which is how a test writes an axis layout into the
    /// machine model (rather than into a per-plotter mapping, which is gone).</summary>
    private static PlotterViewModel MakeVmAround(
        ILoadedProgramSource source,
        string machineTypeId = MachineTypes.Mill,
        string axisLetters = "XYZA",
        IGrblService? grbl = null,
        LocalizationService? localization = null,
        System.Action<MachineProfile>? configure = null)
    {
        var settingsDir = Path.Combine(Path.GetTempPath(), "plotter-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDir);
        var settings = new SettingsService(settingsDir);
        var profile = settings.Load();
        profile.MachineTypeId = machineTypeId;
        configure?.Invoke(profile);
        settings.Save(profile);

        return new PlotterViewModel(source, grbl ?? new StubGrbl(axisLetters), settings,
            localization ?? new LocalizationService(new MemoryStream("{ \"strings\": {} }"u8.ToArray())));
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    [Fact]
    public void Mill_program_slices_into_one_plane()
    {
        var (vm, source) = MakeVm();
        source.Load("G0 X5 Y5\nG1 X15 Y5 F100\nG1 X15 Y15");

        Assert.Equal(1, vm.PlaneCount);
        var plane = Assert.Single(vm.Planes);
        Assert.True(plane.Count > 0);
        // Letters come from the stub controller (XYZA).
        Assert.Equal("XYZ", vm.PlaneLetters[0]);
    }

    [Fact]
    public void Foam_program_slices_into_two_carriage_planes()
    {
        var (vm, source) = MakeVm(MachineTypes.Foam);
        source.Load("G1 X10 Y2 Z8 A2 F100");

        Assert.Equal(2, vm.PlaneCount);
        Assert.Equal(2, vm.Planes.Count);

        var p0 = vm.Planes[0];
        var p1 = vm.Planes[1];
        var seg0 = Assert.Single(p0);
        var seg1 = Assert.Single(p1);
        // Plane 0 slice (X,Y): 0->10, 0->2. Plane 1 slice (Z,A): 0->8, 0->2.
        Assert.Equal(10, seg0.To[0]);
        Assert.Equal(2, seg0.To[1]);
        Assert.Equal(8, seg1.To[0]);
        Assert.Equal(2, seg1.To[1]);
        // Letters name each plane's OWN machine axes, in plane order: plane 0 is
        // machine X,Y and plane 1 is machine Z,A of the stub controller. Slot
        // order carries the orientation, so a bug-report [3, 2] layout would read
        // "AZ" — never a sorted "ZA".
        Assert.Equal("XY", vm.PlaneLetters[0]);
        Assert.Equal("ZA", vm.PlaneLetters[1]);
    }

    [Fact]
    public void PlaneAxisIndices_expose_the_schema_slices()
    {
        var (vm, _) = MakeVm(MachineTypes.Foam);
        Assert.Equal([0, 1], vm.PlaneAxisIndices(0));
        Assert.Equal([2, 3], vm.PlaneAxisIndices(1));
    }

    [Fact]
    public void Clearing_the_program_empties_the_planes()
    {
        var (vm, source) = MakeVm();
        source.Load("G1 X10 F100");
        Assert.True(vm.Planes[0].Count > 0);

        // ClearProgram flows through the app's ProgramViewModel; the stub
        // mirrors it with a fresh Load of empty text (same reset path).
        source.Load("");
        Assert.Empty(vm.Planes.SelectMany(p => p));
    }

    [Fact]
    public void Frontier_maps_file_lines_to_rows()
    {
        var (vm, source) = MakeVm();
        source.Load("G0 X5\nG1 X15 F100");

        // Segment lines map to their rows (row index == entry index here).
        Assert.Equal(0, vm.RowForLine(1));
        Assert.Equal(1, vm.RowForLine(2));
        Assert.Equal(-1, vm.RowForLine(999));
    }

    [Fact]
    public void Frontier_follows_the_parser_block_counter_not_the_file_line()
    {
        // Header ;/% rows never reach the parser's block counter, so the first
        // real block carries line 1 while its FileLine is already 4 — the row
        // map must key by the block counter, or the head segments resolve into
        // forever-Idle header rows (the device foam run's uncoloured start).
        var (vm, source) = MakeVm(MachineTypes.Foam);
        source.Load("; header\n; header2\n%\nG21\nG1 X1 Y2 Z8 A4 F100\nG1 X2 Y3 Z9 A5");

        // G21 is block 1 -> row 3; the two motions are blocks 2,3 -> rows 4,5.
        Assert.Equal(3, vm.RowForLine(1));
        Assert.Equal(4, vm.RowForLine(2));
        Assert.Equal(5, vm.RowForLine(3));
        Assert.Equal(-1, vm.RowForLine(999));
    }

    // ---- Degenerate input: no program / no motion / axis mismatch ----

    [Fact]
    public void No_program_yields_empty_geometry_and_status_not_a_crash()
    {
        var (vm, _) = MakeVm();

        // The layout is still known (one plane), but there is nothing to draw
        // and the status explains why — the old behaviour threw here.
        Assert.Equal(1, vm.PlaneCount);
        Assert.Empty(vm.Planes);
        Assert.False(vm.HasGeometry);
        Assert.Equal("No program loaded.", vm.StatusText);
        Assert.Empty(vm.SourceSegments);
    }

    [Fact]
    public void Program_without_motion_yields_no_motion_status()
    {
        var (vm, source) = MakeVm();
        source.Load("F100");

        Assert.False(vm.HasGeometry);
        Assert.Equal("Program contains no motion.", vm.StatusText);
    }

    /// <summary>A directory-backed en/ru pair carrying the two status keys this
    /// file exercises. <c>SetLocale</c> returns BEFORE raising <c>Changed</c>
    /// for a stream-built service (LocalizationService.SetLocale), so a
    /// live-switch assertion must run against a directory-backed one — the same
    /// trap <see cref="Localizable"/> documents.</summary>
    private static LocalizationService StatusLocale()
    {
        var dir = Path.Combine(Path.GetTempPath(), "plotter-status-loc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "en.json"), """
            {"strings":{
              "module.plotter.noProgram":"No program loaded.",
              "module.plotter.noMotion":"Program contains no motion."}}
            """);
        File.WriteAllText(Path.Combine(dir, "ru.json"), """
            {"strings":{
              "module.plotter.noProgram":"Программа не загружена.",
              "module.plotter.noMotion":"Программа не содержит перемещений."}}
            """);
        return LocalizationService.LoadFromDirectory(dir, "en");
    }

    /// <summary>The header's "no program loaded" notice must follow the Language
    /// picker without an app restart — it is stored as a resolved string today,
    /// so the notice keeps the language it was built in.</summary>
    [Fact]
    public void Status_text_reresolves_when_the_locale_switches_live()
    {
        var loc = StatusLocale();
        var source = new StubProgramSource();
        var vm = MakeVmAround(source, localization: loc);

        Assert.Equal("No program loaded.", vm.StatusText);

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        loc.SetLocale("ru");

        Assert.Contains(nameof(PlotterViewModel.StatusText), raised);
        Assert.Equal("Программа не загружена.", vm.StatusText);
    }

    /// <summary>The "no motion" notice reaches the header through the Geometry
    /// record rather than a direct status call, so it must survive a live locale
    /// switch by the same rule as the no-program notice.</summary>
    [Fact]
    public void No_motion_status_reresolves_when_the_locale_switches_live()
    {
        var loc = StatusLocale();
        var source = new StubProgramSource();
        var vm = MakeVmAround(source, localization: loc);
        source.Load("F100");

        Assert.Equal("Program contains no motion.", vm.StatusText);

        loc.SetLocale("ru");

        Assert.Equal("Программа не содержит перемещений.", vm.StatusText);
    }

    [Fact]
    public void Foam_machine_with_three_axis_program_renders_plane0_and_plane1_stays_empty()
    {
        // Segments are sized to the emulator's full axis range (X..W), never
        // the connected board's count — a 3-axis PROGRAM simply has no A data.
        var (vm, source) = MakeVm(MachineTypes.Foam, axisLetters: "XYZ");
        source.Load("G1 X10 Y2 Z3 F100");

        // Carriage 1 (X,Y = indices 0,1) renders the X/Y motion; carriage 2
        // (Z,A = indices 2,3) renders the Z motion only (A absent) — silently,
        // since the program itself is not axis-deficient.
        Assert.Equal(2, vm.PlaneCount);
        Assert.Equal(2, vm.Planes.Count);
        Assert.True(vm.Planes[0].Count > 0);
        Assert.Single(vm.Planes[1]); // the Z leg (A static)
        Assert.True(vm.HasGeometry);
        Assert.Null(vm.StatusText);
    }

    [Fact]
    public void Four_axis_foam_program_keeps_its_a_axis_on_a_three_axis_board()
    {
        // Regression guard for the wing report: a 4-axis foam file viewed while
        // the session's controller reports only 3 axes must NOT lose its A data
        // (the old board-driven slot count dropped it, emptying the ZA plane and
        // degrading the iso to a mill-style vertical render).
        var (vm, source) = MakeVm(MachineTypes.Foam, axisLetters: "XYZ");
        source.Load("G1 X10 Y2 Z3 A4 F100");

        // Both carriages move (A moves on plane 1) and both render — the
        // A axis data survives at index 3 (emulator-wide slots).
        Assert.Equal(2, vm.Planes.Count);
        Assert.True(vm.Planes[0].Count > 0);
        Assert.True(vm.Planes[1].Count > 0);
        Assert.True(vm.HasGeometry);
        Assert.Null(vm.StatusText);
        Assert.Equal(9, vm.Bounds.Length);
        Assert.True(vm.Bounds[3][1] > 0, "the A axis must carry its range");
    }

    [Fact]
    public void Mill_machine_with_two_axis_program_renders_the_xy_path()
    {
        var (vm, source) = MakeVm(MachineTypes.Mill, axisLetters: "XY");
        source.Load("G1 X10 Y2 F100");

        // The mill's plane (X,Y,Z) has motion in X/Y regardless of the
        // board's reported count — an XY-only file must still render.
        Assert.True(vm.HasGeometry);
        Assert.True(vm.Planes[0].Count > 0);
        Assert.Null(vm.StatusText);
    }

    // ---- Async build (large programs) ----

    [Fact]
    public async Task Large_program_builds_off_the_ui_thread_and_applies()
    {
        var (vm, source) = MakeVm();
        var sb = new StringBuilder("G0 X1 Y1\n");
        for (var i = 2; i <= 2500; i++)
            sb.Append("G0 X").Append(i % 11).Append(" Y").Append(i % 7).Append('\n');
        // ~2500 lines x several tokens each: comfortably past the threshold.
        source.Load(sb.ToString());

        // While the background build runs, the canvas must NOT keep the stale
        // "No program loaded." notice — it says what is actually happening.
        // (The build is fast on this size, but the status is set synchronously
        // inside the rebuild, so the assert races deterministically on the
        // UI-thread inline path.)
        if (!vm.HasGeometry)
            Assert.Equal("Plotting…", vm.StatusText);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (vm.Planes.Count == 0 || vm.Planes[0].Count == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "async build did not complete");
            await Task.Delay(10);
        }
        Assert.Null(vm.StatusText);
        Assert.True(vm.Planes[0].Count > 0);
    }

    [Fact]
    public async Task Rapid_program_switch_discards_the_stale_async_build()
    {
        var (vm, source) = MakeVm();
        var sb = new StringBuilder("G0 X1 Y1\n");
        for (var i = 2; i <= 2500; i++)
            sb.Append("G0 X").Append(i % 11).Append(" Y").Append(i % 7).Append('\n');
        source.Load(sb.ToString());    // kicks off the async build
        source.Load("G1 X5 F100");    // small program applies synchronously

        // The final geometry must be the small program's (one feed segment) —
        // the stale async result is discarded by the generation guard even if
        // it lands afterwards.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (vm.Planes.Count == 0 || vm.Planes[0].Count != 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "final build did not complete");
            await Task.Delay(10);
        }
        Assert.Null(vm.StatusText);
    }

    // ---- Isometric projection (pure math) ----

    [Fact]
    public void Isometric_projection_raises_z_and_splits_the_floor_diagonal()
    {
        var origin = PlotterProjection.Project(0, 0, 0);
        var up = PlotterProjection.Project(0, 0, 10);
        var px = PlotterProjection.Project(10, 0, 0);
        var py = PlotterProjection.Project(0, 10, 0);

        // +Z increases the projected Y — the canvases' Y-flip then shows it
        // UP on screen (M4 orientation fix: the old minus sign put Z down,
        // rendering the mill iso upside-down and the foam loft's carriage 2
        // BELOW carriage 1 — the reported vertical-wire view).
        Assert.True(up.Y > origin.Y);
        // X and Y run along opposite diagonals of the floor plane.
        Assert.True(px.X > origin.X);
        Assert.True(py.X < origin.X);
        // Isometric: equal floor steps project to equal screen lengths.
        var dx = px.X - origin.X; var dy = px.Y - origin.Y;
        var ex = py.X - origin.X; var ey = py.Y - origin.Y;
        Assert.True(Math.Abs(Math.Sqrt(dx * dx + dy * dy) - Math.Sqrt(ex * ex + ey * ey)) < 1e-9);
    }

    /// <summary>M7 layout decision for the wing file: the foam iso is "2D + 
    /// loft" — both carriage planes draw FLAT (each in its own quadrant with
    /// the semi-transparent coupling mesh between them), so the wing's chord
    /// (X), span (Z) and thickness (A) all stay in their plane slices instead
    /// of being re-projected into a stacked loft. This pins the per-plane
    /// geometry the flat iso renders: plane 0 carries the chord sweep at the
    /// constant tower-1 vertical, plane 1 carries span + thickness.</summary>
    [Fact]
    public void Foam_planes_keep_wing_span_chord_and_thickness_flat_per_carriage()
    {
        var (vm, source) = MakeVm(MachineTypes.Foam);
        var sb = new System.Text.StringBuilder("G21\n");
        for (var i = 0; i <= 400; i++)
        {
            var t = i / 400d;
            var z = 279 * t;
            var x = 55 + 50 * Math.Sin(t * Math.PI * 4);
            var a = 13 + 12 * Math.Sin(t * Math.PI * 4);
            sb.AppendLine($"G1 X{x:F3} Y27 Z{z:F3} A{a:F3} F240");
        }
        source.Load(sb.ToString());

        var p0 = vm.Planes[0]; // (X, Y)
        var p1 = vm.Planes[1]; // (Z, A)
        Assert.True(p0.Count > 0 && p1.Count > 0);

        // Plane 0: the chord sweeps 5..105 while Y stays at the tower-1
        // vertical (27) — the flat wing's chord band.
        double minX = double.MaxValue, maxX = double.MinValue, y = double.NaN;
        foreach (var s in p0)
        {
            minX = Math.Min(minX, Math.Min(s.From[0], s.To[0]));
            maxX = Math.Max(maxX, Math.Max(s.From[0], s.To[0]));
            y = s.From[1];
        }
        Assert.True(minX < 6 && maxX > 104, $"chord sweep must survive the slice: [{minX:F1}, {maxX:F1}]");
        Assert.True(Math.Abs(y - 27) < 1e-9, "plane 0's vertical must stay constant");

        // Plane 1: span sweeps 0..279 along Z, thickness rides A (0..26) —
        // both FLAT inside the carriage plane, nothing stacked.
        double minZ = double.MaxValue, maxZ = double.MinValue, minA = double.MaxValue, maxA = double.MinValue;
        foreach (var s in p1)
        {
            minZ = Math.Min(minZ, Math.Min(s.From[0], s.To[0]));
            maxZ = Math.Max(maxZ, Math.Max(s.From[0], s.To[0]));
            minA = Math.Min(minA, Math.Min(s.From[1], s.To[1]));
            maxA = Math.Max(maxA, Math.Max(s.From[1], s.To[1]));
        }
        Assert.True(minZ < 1 && maxZ > 278, $"span sweep must survive the slice: [{minZ:F1}, {maxZ:F1}]");
        Assert.True(minA < 1 && maxA > 24, $"thickness must survive the slice: [{minA:F1}, {maxA:F1}]");
    }

    // ---- M3: live overlay (real ProgramViewModel + scripted/demo services) ----

    [Fact]
    public async Task Demo_run_drives_the_frontier_progress_and_live_position()
    {
        var settingsDir = Path.Combine(Path.GetTempPath(), "plotter-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDir);
        var settings = new SettingsService(settingsDir);
        var profile = settings.Load();
        profile.MachineTypeId = MachineTypes.Mill;
        settings.Save(profile);

        var demo = new DemoGrblService(profile, Path.Combine(settingsDir, "demo-settings.txt"));
        try
        {
            await demo.ConnectAsync("demo");
            var source = new ProgramViewModel(demo);
            var vm = MakeVmAround(source, grbl: demo);

            // 6 rows, 4 sendable blocks (comments stay in the grid, never streamed).
            source.LoadGCode("G21\n; heading\nG0 X10 Y10\nG1 X20 Y20 F100\n; tail\nM5");
            Assert.True(vm.HasGeometry);

            await source.RunAsync();

            // Frontier: every sendable row is acknowledged; comments stay idle.
            Assert.Equal(ProgramRowState.Ok, vm.RowState(0));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(1)); // comment
            Assert.Equal(ProgramRowState.Ok, vm.RowState(2));
            Assert.Equal(ProgramRowState.Ok, vm.RowState(3));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(4)); // comment
            Assert.Equal(ProgramRowState.Ok, vm.RowState(5));

            // The counter agrees with the program view's n/n over SENDABLE blocks
            // — a commented file must read 4/4, not 4/6.
            Assert.Equal("4/4", vm.ProgressText);

            // The tool glyph's data: the live position ended at the program's
            // last commanded point (the demo applies motion immediately).
            Assert.NotNull(vm.LivePosition);
            Assert.Equal(20, vm.LivePosition![0], 6);
            Assert.Equal(20, vm.LivePosition![1], 6);

            // Rewind resets the frontier (rows → idle) without rebuilding geometry.
            var versionBefore = vm.GeometryVersion;
            source.Rewind();
            Assert.Equal("0/4", vm.ProgressText);
            ILoadedProgramSource rows = source;
            Assert.All(Enumerable.Range(0, rows.RowCount),
                i => Assert.Equal(ProgramRowState.Idle, vm.RowState(i)));
            Assert.Equal(versionBefore, vm.GeometryVersion);
        }
        finally
        {
            demo.Dispose();
        }
    }

    [Fact]
    public async Task Frontier_colors_the_acked_prefix_and_parks_at_the_inflight_line()
    {
        var svc = new ScriptedGrblService();
        var gate1 = svc.NextGate();
        var gate2 = svc.NextGate();
        var source = new ProgramViewModel(svc);
        var vm = MakeVmAround(source, grbl: svc);
        source.LoadGCode("G21\nG0 X10\nG1 X20 F100\nM5");

        var run = source.RunAsync();
        try
        {
            // Line 1 in flight: the frontier is exactly the sent line.
            await WaitForAsync(() => vm.RowState(0) == ProgramRowState.Sent);
            gate1.SetResult(); // line 1 acks, line 2 goes in flight
            await WaitForAsync(() => vm.RowState(1) == ProgramRowState.Sent);

            // Extent semantics: exactly the acked prefix is done, one line is
            // in flight, everything ahead is untouched.
            Assert.Equal(ProgramRowState.Ok, vm.RowState(0));
            Assert.Equal(ProgramRowState.Sent, vm.RowState(1));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(2));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(3));

            gate2.SetResult();
            await run;
            Assert.All(Enumerable.Range(0, 4),
                i => Assert.Equal(ProgramRowState.Ok, vm.RowState(i)));
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
        }
    }

    [Fact]
    public async Task Stopping_mid_run_keeps_the_acked_prefix_and_resets_the_inflight_row()
    {
        var svc = new ScriptedGrblService();
        var gate1 = svc.NextGate();
        var gate2 = svc.NextGate();
        var source = new ProgramViewModel(svc);
        var vm = MakeVmAround(source, grbl: svc);
        source.LoadGCode("G21\nG0 X10\nG1 X20 F100\nM5");

        var run = source.RunAsync();
        try
        {
            await WaitForAsync(() => vm.RowState(0) == ProgramRowState.Sent);
            gate1.SetResult();
            await WaitForAsync(() => vm.RowState(1) == ProgramRowState.Sent);

            await source.StopAsync();
            await run; // Finalize runs in RunAsync's continuation

            // Acknowledged rows stay done; the in-flight row returns to idle —
            // no phantom amber after a stop.
            Assert.Equal(ProgramRowState.Ok, vm.RowState(0));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(1));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(2));
            Assert.Equal(ProgramRowState.Idle, vm.RowState(3));
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
        }
    }

    [Fact]
    public async Task Errored_line_maps_to_the_error_row_state()
    {
        var svc = new ScriptedGrblService();
        svc.Reply("ok");
        svc.Reply("error:22");
        var source = new ProgramViewModel(svc);
        var vm = MakeVmAround(source, grbl: svc);
        source.LoadGCode("G21\nG0 X10\nG1 X20 F100\nM5");

        await source.RunAsync();

        // The plotter colors line 2's segments through the same row state the
        // program grid shows (✕) — the errored-line emphasis path.
        Assert.Equal(1, vm.RowForLine(2));
        Assert.Equal(ProgramRowState.Error, vm.RowState(vm.RowForLine(2)));
        // Lines after the failure were never sent — still idle.
        Assert.Equal(ProgramRowState.Idle, vm.RowState(vm.RowForLine(3)));
    }

    [Fact]
    public void GeometryVersion_bumps_on_rebuild_but_not_on_frontier_updates()
    {
        var source = new ProgramViewModel();
        var vm = MakeVmAround(source);
        var initial = vm.GeometryVersion; // 1: the ctor's empty state counts as a geometry
        // Pinned, because it is only 1 if the ctor assigned the field instead
        // of bumping it a second time on the way in.
        Assert.Equal(1, initial);

        source.LoadGCode("G1 X10 F100");
        var afterLoad = vm.GeometryVersion;
        Assert.True(afterLoad > initial);

        // Row-state changes (rewind, run progress) never rebuild geometry — the
        // canvases must not re-fit on them.
        source.Rewind();
        Assert.Equal(afterLoad, vm.GeometryVersion);

        // A clear is exactly ONE geometry event — not two: the plane mapping is
        // not re-derived on a program change (it is the settings layer's job),
        // so nothing here may add a bump.
        source.ClearProgram();
        Assert.Equal(afterLoad + 1, vm.GeometryVersion);
    }

    /// <summary>Writes the bug-report foam layout into the MACHINE: plane 2's
    /// slots are machine indices <c>[3, 2]</c> (A horizontal, Z vertical) —
    /// NON-MONOTONIC, which the old flattened role positions could not express.
    /// The profile's planes must exist first (a fresh profile seeds them the same
    /// way <c>SettingsService.CreateProfile</c> does); only the BINDINGS are the
    /// user's, the counts stay the preset's.</summary>
    private static void UseBugReportFoamLayout(MachineProfile profile)
    {
        profile.Planes = MachineTypeCatalog.Resolve(MachineTypes.Foam).CreateDefaultPlanes();
        profile.Planes[1].Axes[0].Index = 3; // slot 0 = A, the plane's horizontal
        profile.Planes[1].Axes[1].Index = 2; // slot 1 = Z, its vertical
    }

    /// <summary>The regression the whole model exists for: with plane 2 bound to
    /// <c>[3, 2]</c> the slice must follow SLOT order — A (index 3) on the
    /// plane's first slot, Z (index 2) on its second — and the header must read
    /// "AZ", not a sorted "ZA".</summary>
    [Fact]
    public void A_non_monotonic_plane_slices_in_slot_order_and_labels_in_slot_order()
    {
        var (vm, source) = MakeVm(
            MachineTypes.Foam, configure: UseBugReportFoamLayout);
        source.Load("G1 X10 Y2 Z8 A2 F100");

        Assert.Equal([3, 2], vm.PlaneAxisIndices(1));
        Assert.Equal("XY", vm.PlaneLetters[0]);
        Assert.Equal("AZ", vm.PlaneLetters[1]);

        var seg = Assert.Single(vm.Planes[1]);
        // Slot 0 = A = 2 on the slice's first entry, slot 1 = Z = 8 on its second.
        // The old `indices[^1]`-as-highest assumption and any sorted slice put Z
        // first and A second — the exact inverse.
        Assert.Equal(2, seg.To[0]);
        Assert.Equal(8, seg.To[1]);
    }

    /// <summary>The other half of the same assumption lives on the GL side (see
    /// <c>PlotterGlModuleTests.A_short_controller_report...</c>): a live
    /// controller report can be SHORTER than the plane's highest index, which is
    /// the only place the old <c>indices[^1]</c> availability check could bite —
    /// the program frame is always the emulator's nine slots.</summary>
    [Fact]
    public void A_non_monotonic_plane_still_slices_a_four_axis_program()
    {
        var (vm, source) = MakeVm(
            MachineTypes.Foam, configure: UseBugReportFoamLayout);
        source.Load("G1 X1 Y2 Z3 A4 F100");

        Assert.Equal([3, 2], vm.PlaneAxisIndices(1));
        var seg = Assert.Single(vm.Planes[1]);
        // Slot order: A=4 first (world X), Z=3 second (world Y).
        Assert.Equal(4, seg.To[0]);
        Assert.Equal(3, seg.To[1]);
    }

    /// <summary>The layout is re-read when the provider publishes, and the
    /// toolpath is re-sliced from the new machine's planes. The per-plotter
    /// mapping this used to assert against is deleted, so what a profile switch
    /// changes is the machine itself: the plane count, the slices and the
    /// letters.</summary>
    [Fact]
    public void A_profile_switch_re_slices_from_the_new_machines_planes()
    {
        var settingsDir = Path.Combine(Path.GetTempPath(), "plotter-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDir);
        var settings = new SettingsService(settingsDir);
        var foam = settings.Load();
        foam.MachineTypeId = MachineTypes.Foam;
        settings.Save(foam);
        // CreateProfile persists the second profile WITHOUT activating it, so the
        // foam profile is still the live one here (`Save` is the call that swaps
        // the shared graph, and it is not made).
        var mill = settings.CreateProfile("mill", MachineTypes.Mill);

        var source = new StubProgramSource();
        var vm = new PlotterViewModel(source, new StubGrbl("XYZA"), settings,
            new LocalizationService(new MemoryStream("{ \"strings\": {} }"u8.ToArray())));
        source.Load("G21\nG1 X10 Y2 Z8 A2 F100");
        Assert.Equal(2, vm.PlaneCount);
        Assert.Equal("ZA", vm.PlaneLetters[1]);

        settings.Activate(mill.Id);

        Assert.Equal(1, vm.PlaneCount);
        Assert.Equal("XYZ", vm.PlaneLetters[0]);
        Assert.Single(vm.Planes);
    }

    /// <summary>A rotary axis is never a plane slot (invariant 3), so it must not
    /// appear in any pane: the plane count, the slices and the letters come from
    /// the machine's PLANES, and the rotary lives in the optional axes. A program
    /// that turns A must plot exactly as it would without the rotary, because the
    /// plotter has no rotary projection — the axis is absent, not mislabelled into
    /// a spare slot.</summary>
    [Fact]
    public void A_rotary_optional_axis_is_absent_from_every_pane()
    {
        var (vm, source) = MakeVm(MachineTypes.Mill, configure: p =>
        {
            p.Planes = MachineTypeCatalog.Resolve(MachineTypes.Mill).CreateDefaultPlanes();
            p.OptionalAxes.Add(new MachineAxis
            {
                Index = 3,
                Kind = AxisKind.Rotary,
                Direction = AxisDirection.Width,
                RotationOrigin = [0, 0],
            });
        });
        source.Load("G1 X10 Y10 Z5 A90 F100");

        Assert.Equal([3], vm.Machine.RotaryAxes);
        Assert.Equal(1, vm.PlaneCount);
        Assert.Equal([0, 1, 2], vm.PlaneAxisIndices(0));
        Assert.DoesNotContain(3, Enumerable.Range(0, vm.PlaneCount).SelectMany(vm.PlaneAxisIndices));
        Assert.Equal("XYZ", vm.PlaneLetters[0]);

        // The slice's third slot is world Z (5), not the rotary's 90.
        var seg = Assert.Single(Assert.Single(vm.Planes));
        Assert.Equal(5, seg.To[2]);
    }

    // ---- App Settings provider (Task 9) ----

    /// <summary>A directory-backed <see cref="LocalizationService"/> over a real
    /// en/ru pair. The stream ctor leaves <c>_localeDirectory</c> null and
    /// <c>SetLocale</c> returns BEFORE raising <c>Changed</c>
    /// (LocalizationService.cs:160-161), so a locale-change assertion against a
    /// stream-built service would pass without ever entering the raise — the same
    /// trap Task 8's <c>A_locale_change_re_notifies_every_label</c> documents.</summary>
    private static LocalizationService Localizable(string root)
    {
        var dir = Path.Combine(root, "loc");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "en.json"),
            """{"strings":{"module.plotter.settings.view":"VIEW"}}""");
        File.WriteAllText(Path.Combine(dir, "ru.json"),
            """{"strings":{"module.plotter.settings.view":"ВИД"}}""");
        return LocalizationService.LoadFromDirectory(dir, "en");
    }

    /// <summary>Two profiles (foam active, mill idle) plus the service provider
    /// the module resolves them through. The bag must reach the DISK before
    /// <c>Activate</c>: Activate reloads the graph from the file and
    /// <c>SaveProfile</c> does not refresh it, so a section written only in
    /// memory is invisible to the view model's <c>Load()</c>.</summary>
    private static (SettingsService Settings, ServiceProvider Services, string FoamId, string MillId)
        ModuleHost(PlotterSettings? foamSection = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "plotter-module-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(dir);
        var foam = settings.CreateProfile("foam", MachineTypes.Foam);
        var mill = settings.CreateProfile("mill", MachineTypes.Mill);
        if (foamSection is not null)
        {
            PlotterConfig.Save(foam, foamSection);
            settings.SaveProfile(foam);
        }
        settings.Activate(foam.Id);

        var sc = new ServiceCollection();
        sc.AddSingleton(settings);
        sc.AddSingleton(Localizable(dir));
        sc.AddSingleton<ILoadedProgramSource>(new StubProgramSource());
        sc.AddSingleton<IGrblService>(new StubGrbl());
        // The machine seam the module resolves its view model through, wired the
        // same way HostSetup does it (one singleton over this profile + controller).
        sc.AddSingleton<IMachineKinematicsProvider>(
            sp => new MachineKinematicsProvider(
                sp.GetRequiredService<SettingsService>(),
                sp.GetRequiredService<IGrblService>()));
        return (settings, sc.BuildServiceProvider(), foam.Id, mill.Id);
    }

    /// <summary>The one shared settings model behind the App Settings leaf. Read
    /// through the leaf, which is how the host reaches it — never through a
    /// private field, so a leaf that stopped being bound fails here.</summary>
    private static PlotterSettingsViewModel LeafOf(IModuleSettingsProvider provider) =>
        (PlotterSettingsViewModel)((Control)provider.CreateSettingsView()!).DataContext!;

    [Fact]
    public void The_plotter_module_is_a_settings_provider()
    {
        Assert.IsAssignableFrom<IModuleSettingsProvider>(new PlotterModule());
    }

    [Fact]
    public void The_plotter_section_is_profile_scoped()
    {
        // The declaration AppSettingsViewModel.BuildModuleLeaves reads to decide
        // where the section is stored. Global would put the toggles in
        // global.json and share one machine's view setup with every other.
        Assert.Equal(
            SettingsScope.Profile,
            ((IModuleSettingsProvider)new PlotterModule()).Scope);
    }

    [Fact]
    public void A_module_with_no_services_attached_offers_no_settings_leaf()
    {
        // App Settings can enumerate providers before any service is resolved;
        // the leaf must be null rather than throw.
        Assert.Null(((IModuleSettingsProvider)new PlotterModule()).CreateSettingsView());
    }

    [Fact]
    public void An_attached_module_offers_the_plotter_settings_leaf()
    {
        // The whole point of the interface: with services attached the App
        // Settings card gets a Plot leaf, bound to the shared settings model.
        var (_, services, _, _) = ModuleHost();
        var module = new PlotterModule();
        module.AttachServices(services);

        var vm = LeafOf((IModuleSettingsProvider)module);
        Assert.True(vm.ShowGrid);                         // a fresh profile's defaults
        Assert.Equal("Show grid", vm.ShowGridLabel);
    }

    [Fact]
    public void Every_settings_leaf_binds_the_same_settings_model()
    {
        // ONE model, shared by both editor surfaces: a flip on one leaf must show
        // on the other, which a second VM (or a per-call rebuild) cannot do.
        var (_, services, _, _) = ModuleHost();
        var module = new PlotterModule();
        module.AttachServices(services);

        var first = LeafOf((IModuleSettingsProvider)module);
        var second = LeafOf((IModuleSettingsProvider)module);

        first.ShowGrid = false;
        Assert.False(second.ShowGrid);
    }

    [Fact]
    public void Profile_switches_do_not_accumulate_locale_subscriptions()
    {
        // The locale service is app-lifetime, and a settings model that subscribed
        // to it with a lambda it cannot unsubscribe made every profile switch
        // leak one more live model: after 3 switches a single language change ran
        // FOUR relabel passes. A smoke test cannot see that, so this is a COUNT
        // over every model the module ever handed out.
        const int switches = 3;
        var (settings, services, foamId, millId) = ModuleHost();
        var module = new PlotterModule();
        module.AttachServices(services);

        var notified = new List<string>();
        var models = new List<PlotterSettingsViewModel>();
        void Track()
        {
            var vm = LeafOf((IModuleSettingsProvider)module);
            vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName!);
            models.Add(vm);
        };

        Track();
        for (var i = 0; i < switches; i++)
        {
            settings.Activate(i % 2 == 0 ? millId : foamId);
            Track();
        }
        Assert.Equal(switches + 1, models.Count);

        notified.Clear();
        ((LocalizationService)services.GetService(typeof(LocalizationService))!).SetLocale("ru");

        Assert.Equal(1, notified.Count(n => n == nameof(PlotterSettingsViewModel.ViewLabel)));
    }

    // ---- start-position seed (WPos) ----

    [Fact]
    public void Geometry_starts_from_the_reported_work_position()
    {
        var grbl = new PushStateGrbl();
        var source = new StubProgramSource();
        using var vm = MakeVmAround(source, grbl: grbl);
        vm.OnControllerState(new MachineState { Positions = [100, 50, 5], PositionsKnown = true, Status = "Idle" });

        source.SetProgram("G0 X5 Y5\nG1 X15 Y5 F100");
        vm.Rebuild();

        var plane = Assert.Single(vm.Planes);
        Assert.Equal(100, plane[0].From[0]);
        Assert.Equal(50, plane[0].From[1]);
        Assert.Equal(5, plane[0].To[0]);
        Assert.Equal(5, plane[0].To[1]);
    }

    [Fact]
    public void Unknown_position_keeps_the_origin_fallback()
    {
        var grbl = new PushStateGrbl();
        var source = new StubProgramSource();
        using var vm = MakeVmAround(source, grbl: grbl);
        // Positions is non-zero, but no report has carried it: it is not known.
        vm.OnControllerState(new MachineState { Positions = [100, 50, 5], PositionsKnown = false, Status = "Idle" });

        source.SetProgram("G0 X5 Y5");
        vm.Rebuild();

        var plane = Assert.Single(vm.Planes);
        Assert.Equal(0, plane[0].From[0]);
        Assert.Equal(0, plane[0].From[1]);
    }

    [Fact]
    public void Cycle_start_resnapshots_the_start_and_freezes_it_for_the_run()
    {
        var grbl = new PushStateGrbl();
        var source = new StubProgramSource();
        using var vm = MakeVmAround(source, grbl: grbl);
        vm.OnControllerState(new MachineState { Positions = [100, 50, 0], PositionsKnown = true, Status = "Idle" });
        source.SetProgram("G0 X5 Y5\nG1 X15 Y5 F100");
        vm.Rebuild();
        Assert.Equal(100, Assert.Single(vm.Planes)[0].From[0]);

        // Moving the tool while idle does not rebuild the plot by itself …
        vm.OnControllerState(new MachineState { Positions = [200, 60, 0], PositionsKnown = true, Status = "Idle" });
        Assert.Equal(100, Assert.Single(vm.Planes)[0].From[0]);

        // … but the cycle start takes a fresh snapshot of where the tool really is.
        source.IsRunning = true;
        vm.OnControllerState(new MachineState { Positions = [200, 60, 0], PositionsKnown = true, Status = "Run" });
        Assert.Equal(200, Assert.Single(vm.Planes)[0].From[0]);
        Assert.Equal(60, Assert.Single(vm.Planes)[0].From[1]);

        // Progress within the run must not move the start again.
        vm.OnControllerState(new MachineState { Positions = [210, 61, 0], PositionsKnown = true, Status = "Run" });
        Assert.Equal(200, Assert.Single(vm.Planes)[0].From[0]);

        // The next cycle re-snapshots from the latest reported position.
        source.IsRunning = false;
        vm.OnControllerState(new MachineState { Positions = [210, 61, 0], PositionsKnown = true, Status = "Idle" });
        source.IsRunning = true;
        vm.OnControllerState(new MachineState { Positions = [210, 61, 0], PositionsKnown = true, Status = "Run" });
        Assert.Equal(210, Assert.Single(vm.Planes)[0].From[0]);
    }

    [Fact]
    public void A_run_already_active_when_the_view_model_is_built_adopts_the_first_known_position()
    {
        var grbl = new PushStateGrbl();
        var source = new StubProgramSource { IsRunning = true };
        source.SetProgram("G0 X5 Y5");
        using var vm = MakeVmAround(source, grbl: grbl);
        Assert.Equal(0, Assert.Single(vm.Planes)[0].From[0]); // no position replay from the stub

        vm.OnControllerState(new MachineState { Positions = [100, 50, 0], PositionsKnown = true, Status = "Run" });

        Assert.Equal(100, Assert.Single(vm.Planes)[0].From[0]);
        Assert.Equal(50, Assert.Single(vm.Planes)[0].From[1]);
    }

    [Fact]
    public void Replacing_the_program_mid_run_uses_the_current_position_not_the_old_runs_seed()
    {
        var grbl = new PushStateGrbl();
        var source = new StubProgramSource();
        using var vm = MakeVmAround(source, grbl: grbl);
        vm.OnControllerState(new MachineState { Positions = [100, 50, 0], PositionsKnown = true, Status = "Idle" });
        source.SetProgram("G0 X5 Y5");
        vm.Rebuild();

        source.IsRunning = true;
        vm.OnControllerState(new MachineState { Positions = [200, 60, 0], PositionsKnown = true, Status = "Run" });
        Assert.Equal(200, Assert.Single(vm.Planes)[0].From[0]);
        // Progress updates the known position but must not move the frozen seed.
        vm.OnControllerState(new MachineState { Positions = [250, 70, 0], PositionsKnown = true, Status = "Run" });
        Assert.Equal(200, Assert.Single(vm.Planes)[0].From[0]);

        source.Load("G0 X7 Y7");

        Assert.Equal(250, Assert.Single(vm.Planes)[0].From[0]);
        Assert.Equal(70, Assert.Single(vm.Planes)[0].From[1]);
    }
}
