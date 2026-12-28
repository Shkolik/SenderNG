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

using System.Globalization;
using System.Reactive.Subjects;
using CNC.Core;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Core.Localization;
using SenderNG.Core.Models;
using SenderNG.Modules.Plugins;

namespace SenderNG.Core.Tests;

public class StepperCalibrationViewModelTests
{
    private sealed class RecordingGrbl : IGrblService
    {
        public List<string> Lines { get; } = [];
        public List<byte> Realtime { get; } = [];
        public ModalState? Modal { get; set; }
        public Func<string, Task>? OnSend { get; set; }
        public MachineState Current { get; } = new(3) { Status = "Idle", IsHomed = true };
        public ControllerCapabilities Capabilities { get; init; } = new() { NumAxes = 3 };
        public bool IsConnected => true;

        // BehaviorSubject, not Subject: exactly what DemoGrblService/
        // GrblServiceProxy expose in production, and the object the wizard's
        // idle gate sees. The gate subscribes *before* the send and drops the
        // subscribe-time replay, so the fake must emit the post-move state
        // during SendAsync the way a real controller's poller eventually does.
        private readonly BehaviorSubject<MachineState> _state;
        public IObservable<MachineState> State => _state;

        public RecordingGrbl() => _state = new BehaviorSubject<MachineState>(Current);

        // When set, SimulateMotion mutates the position without emitting: hosts
        // the C1 regression test, which streams status updates on its own to
        // mimic a poller that reports Run only while the axis actually moves.
        public bool DeferMotionEmit { get; set; }

        public void EmitStatus(string status)
        {
            Current.Status = status;
            _state.OnNext(Current);
        }

        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public void SendRealtime(byte code) => Realtime.Add(code);
        public Task SendAsync(string line)
        {
            Lines.Add(line);
            SimulateMotion(line);
            return OnSend?.Invoke(line) ?? Task.CompletedTask;
        }
        public Task<ModalState?> ReadModalStateAsync() => Task.FromResult(Modal);
        public void Emit() => _state.OnNext(Current);

        // The real controller advances its position as the move executes, and the
        // wizard's return leg bases its space check on where the forward leg left
        // the axis — so the fake has to move too. It re-emits Run then Idle, the
        // way a poller sees the axis travel then finish.
        private void SimulateMotion(string line)
        {
            var g1 = line.IndexOf("G1", StringComparison.Ordinal);
            if (g1 < 0 || g1 + 2 >= line.Length)
                return;
            var index = "XYZ".IndexOf(line[g1 + 2]);
            var feed = line.IndexOf('F', g1 + 3);
            var number = feed < 0 ? line[(g1 + 3)..] : line[(g1 + 3)..feed];
            if (index < 0 ||
                !double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var delta))
                return;
            if (index < Current.Positions.Length)
                Current.Positions[index] += delta;
            if (Current.MachinePositions is { } machine && index < machine.Length)
                machine[index] += delta;
            if (!DeferMotionEmit)
            {
                Current.Status = "Run";
                _state.OnNext(Current);
                Current.Status = "Idle";
                _state.OnNext(Current);
            }
        }
    }

    private sealed class StubProvider : IGrblSettingsProvider
    {
        public IReadOnlyList<string> ValueLines { get; set; } = [];
        public Task<IReadOnlyList<string>> GetSettingLinesAsync() => Task.FromResult(ValueLines);
        public Task<IReadOnlyList<string>> GetSettingDetailLinesAsync() =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> GetSettingGroupLinesAsync() =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> GetSettingDescriptionAsync(int id) => Task.FromResult<string?>(null);
    }

    private static readonly LocalizationService Loc = SenderNG.Core.Tests.TestLocalization.Locale;

    private static (StepperCalibrationViewModel Vm, RecordingGrbl Grbl, StubProvider Provider)
        Create(bool isHal = false, bool backlashSetting = true, bool homed = true,
            double machineX = -150, double? storedFeedRate = null, SettingsService? settings = null,
            params string[] extraSettings)
    {
        var lines = new List<string>
        {
            "$100=250.000", "$130=200.000",
        };
        if (backlashSetting)
            lines.Add("$160=0.000");
        lines.AddRange(extraSettings);
        var provider = new StubProvider { ValueLines = lines };
        var grbl = new RecordingGrbl();
        grbl.Current.IsHomed = homed;
        grbl.Current.Positions[0] = machineX;
        grbl.Current.MachinePositions![0] = machineX;
        var info = new GrblInfoState { NumAxes = 3, IsGrblHAL = isHal };
        settings ??= new SettingsService(
            Path.Combine(Path.GetTempPath(), $"stepper-{Guid.NewGuid():N}"));
        if (storedFeedRate is { } feedRate)
        {
            var profile = settings.Load();
            var stored = StepperCalibrationSettingsStore.Load(profile);
            stored.FeedRate = feedRate;
            StepperCalibrationSettingsStore.Save(profile, stored);
            settings.Save(profile);
        }
        var vm = new StepperCalibrationViewModel(grbl, provider, info, settings, Loc);
        return (vm, grbl, provider);
    }

    [Fact]
    public async Task Computes_new_steps_per_unit_with_classic_rounding()
    {
        var (vm, _, _) = Create();
        await vm.InitializeAsync();
        vm.Distance = 100;
        vm.MeasuredDistance = 90;
        Assert.Equal(277.778, vm.NewStepsPerUnit!.Value, 3);
    }

    [Fact]
    public async Task Computes_new_steps_per_unit_with_hal_rounding()
    {
        var (vm, _, _) = Create(isHal: true);
        await vm.InitializeAsync();
        vm.Distance = 100;
        vm.MeasuredDistance = 90;
        Assert.Equal(277.777778, vm.NewStepsPerUnit!.Value, 6);
    }

    [Fact]
    public async Task Computes_new_steps_from_the_absolute_distance()
    {
        var (vm, _, _) = Create();
        await vm.InitializeAsync();
        vm.Distance = -100;
        vm.MeasuredDistance = 90;
        Assert.Equal(277.778, vm.NewStepsPerUnit!.Value, 3);
    }

    [Fact]
    public async Task Negative_distance_moves_in_the_negative_direction()
    {
        var (vm, grbl, _) = Create(machineX: -100);   // -100 -> -200 stays inside $130=200
        await vm.InitializeAsync();
        vm.Distance = -100;
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains(grbl.Lines, l => l == "G21G91G1X-100F500");

        vm.MeasuredDistance = 100;
        await vm.NextAsync();                      // return leg comes back +100
        Assert.Equal(StepperCalibrationStep.MeasureBacklash, vm.Step);
        Assert.Contains(grbl.Lines, l => l == "G21G91G1X100F500");
    }

    [Fact]
    public async Task Prefills_backlash_when_reaching_the_measure_backlash_step()
    {
        var (vm, _, _) = Create();
        await vm.InitializeAsync();
        vm.MeasuredDistance = 100;
        await vm.NextAsync();               // forward
        Assert.Null(vm.Backlash);
        await vm.NextAsync();               // return -> MeasureBacklash
        Assert.Equal(StepperCalibrationStep.MeasureBacklash, vm.Step);
        Assert.Equal(0d, vm.Backlash);
        Assert.True(vm.CanSave);
    }

    [Fact]
    public async Task Resume_after_stop_keeps_the_entered_backlash()
    {
        var (vm, _, _) = Create();
        await vm.InitializeAsync();
        vm.MeasuredDistance = 100;
        await vm.NextAsync();
        await vm.NextAsync();
        vm.Backlash = 0.25;
        await vm.StopAsync();            // abort back to Setup; values are kept so the user can resume
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);

        await vm.NextAsync();            // re-run from Setup
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureBacklash, vm.Step);
        Assert.Equal(0.25, vm.Backlash); // the 0 prefill must not clobber a value already entered
    }

    [Fact]
    public async Task Advances_through_the_state_machine()
    {
        var (vm, grbl, _) = Create();
        await vm.InitializeAsync();
        Assert.True(vm.CanAdvance);

        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains("G21G91G1X100F500", grbl.Lines);

        vm.MeasuredDistance = 100;
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureBacklash, vm.Step);
        Assert.Contains("G21G91G1X-100F500", grbl.Lines);

        vm.Backlash = 0;
        Assert.True(vm.CanSave);
        await vm.SaveAsync();
        Assert.Equal(StepperCalibrationStep.Done, vm.Step);
        // forward, return, $100, $160 — no modal restore (this fake exposes no modal state)
        Assert.Equal(4, grbl.Lines.Count);
    }

    [Fact]
    public async Task Blocks_a_move_that_leaves_the_travel_envelope()
    {
        // Homed at -50 with $130=200: stock grbl/grblHAL machine space is [-200, 0],
        // so +100 would land at +50 past the homed (zero) end.
        var (vm, grbl, _) = Create(machineX: -50);
        await vm.InitializeAsync();
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);
        Assert.Empty(grbl.Lines);
        Assert.Contains("outside the machine range", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[-200, 0]", vm.Status);
    }

    [Fact]
    public async Task Blocks_a_move_past_the_far_end_of_travel()
    {
        var (vm, grbl, _) = Create(machineX: -150);
        await vm.InitializeAsync();
        vm.Distance = -100;                          // -250 lands beyond -$130 = -200
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);
        Assert.Empty(grbl.Lines);
        Assert.Contains("outside the machine range", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[-200, 0]", vm.Status);
    }

    [Fact]
    public async Task Allows_a_move_inside_the_real_machine_negative_space_envelope()
    {
        // Real grblHAL controller (calibration_fail/grbl-settings-2026-12-26.json):
        // $21=1 hard limits, $22=3 (machine origin NOT forced to 0), $23=0, $27=0.5,
        // $130=635. The homed X position is -321.211 mm (DRO 154.032 with G54 X
        // -475.243). A +10 mm move to -311.211 is inside [-634.5, -0.5] and must
        // not be rejected as "exceeds $130=635 mm".
        var (vm, grbl, _) = Create(isHal: true, machineX: -321.211,
            extraSettings: ["$21=1", "$22=3", "$23=0", "$27=0.5", "$290=0.5",
                "$100=440", "$130=635"]);
        await vm.InitializeAsync();
        vm.Distance = 10;
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains("G21G91G1X10F500", grbl.Lines);
        Assert.DoesNotContain("outside the machine range", vm.Status, StringComparison.OrdinalIgnoreCase);

        vm.MeasuredDistance = 10;
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureBacklash, vm.Step);
        Assert.Contains("G21G91G1X-10F500", grbl.Lines);
    }

    [Fact]
    public async Task GrblHal_forced_origin_positive_homing_moves_in_positive_space()
    {
        // $22=11 -> bit 3 set (robot origin at the homed switch), $23=1 -> X homes
        // positive. $130=200, hard limits on and pull-off 0.5 -> envelope [0, 199.5].
        var (vm, grbl, _) = Create(isHal: true, machineX: 100,
            extraSettings: ["$21=1", "$22=11", "$23=1", "$27=0.5", "$290=0.5"]);
        await vm.InitializeAsync();
        await vm.NextAsync();                        // +100 -> 200 > 199.5
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);
        Assert.Empty(grbl.Lines);
        Assert.Contains("[0, 199.5]", vm.Status);

        vm.Distance = 50;                            // +50 -> 150 is inside
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains("G21G91G1X50F500", grbl.Lines);
    }

    [Fact]
    public async Task GrblHal_pulloff_shrinks_the_envelope_only_with_hard_limits()
    {
        // $130=200, hard limits on, pull-off 0.5 -> [-199.5, -0.5]; -0.75 from -199
        // lands at -199.75, just past the soft envelope.
        var (limited, limitedGrbl, _) = Create(isHal: true, machineX: -199,
            extraSettings: ["$21=1", "$22=3", "$23=0", "$27=0.5", "$290=0.5"]);
        await limited.InitializeAsync();
        limited.Distance = -0.75;
        await limited.NextAsync();
        Assert.Equal(StepperCalibrationStep.Setup, limited.Step);
        Assert.Empty(limitedGrbl.Lines);
        Assert.Contains("[-199.5, -0.5]", limited.Status);

        // With hard limits off the firmware does not reserve the pull-off, so the
        // same landing is inside [-200, 0].
        var (open, openGrbl, _) = Create(isHal: true, machineX: -199,
            extraSettings: ["$21=0", "$22=3", "$23=0", "$27=0.5", "$290=0.5"]);
        await open.InitializeAsync();
        open.Distance = -0.75;
        await open.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, open.Step);
        Assert.Contains("G21G91G1X-0.75F500", openGrbl.Lines);
    }

    [Fact]
    public async Task GrblHal_prefers_the_per_axis_pulloff_over_the_legacy_setting()
    {
        // $27=2 would give [-198, -2] and reject +0.5 from -199; the per-axis
        // $290=0.5 gives [-199.5, -0.5], where -198.5 is inside.
        var (vm, grbl, _) = Create(isHal: true, machineX: -199,
            extraSettings: ["$21=1", "$22=3", "$23=0", "$27=2", "$290=0.5"]);
        await vm.InitializeAsync();
        vm.Distance = 0.5;
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains("G21G91G1X0.5F500", grbl.Lines);
    }

    [Fact]
    public async Task Classic_grbl_keeps_negative_machine_space_regardless_of_homing_direction()
    {
        // HOMING_FORCE_SET_ORIGIN is a compile-time classic-grbl option (off in
        // stock builds); the wire cannot report it, so classic stays [-travel, 0].
        var (vm, grbl, _) = Create(isHal: false, machineX: -150,
            extraSettings: ["$21=1", "$22=3", "$23=1", "$27=0.5"]);
        await vm.InitializeAsync();
        await vm.NextAsync();                        // -150 + 100 -> -50 is inside
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains("G21G91G1X100F500", grbl.Lines);
    }

    [Fact]
    public async Task Uses_the_feed_rate_saved_in_the_profile()
    {
        var (vm, grbl, _) = Create(storedFeedRate: 321.5);
        await vm.InitializeAsync();
        Assert.Equal(321.5, vm.FeedRate);
        await vm.NextAsync();
        Assert.Contains("G21G91G1X100F321.5", grbl.Lines);
    }

    [Fact]
    public async Task Save_persists_distance_without_touching_the_app_settings_feed_rate()
    {
        var settings = new SettingsService(
            Path.Combine(Path.GetTempPath(), $"stepper-{Guid.NewGuid():N}"));
        var (vm, _, _) = Create(settings: settings, storedFeedRate: 600);
        await vm.InitializeAsync();
        vm.Distance = 40;
        await vm.NextAsync();
        vm.MeasuredDistance = 40;
        await vm.NextAsync();
        await vm.SaveAsync();
        Assert.Equal(StepperCalibrationStep.Done, vm.Step);

        var stored = StepperCalibrationSettingsStore.Load(settings.Load());
        Assert.Equal(40, stored.Distance);
        Assert.Equal(600, stored.FeedRate);
    }

    [Fact]
    public async Task New_calibration_rereads_the_steps_from_the_controller()
    {
        var (vm, grbl, provider) = Create(storedFeedRate: 300);
        await vm.InitializeAsync();
        Assert.Equal(250, vm.CurrentStepsPerUnit);

        vm.Distance = 40;
        await vm.NextAsync();                        // forward
        vm.MeasuredDistance = 35;
        await vm.NextAsync();                        // return -> MeasureBacklash
        Assert.Equal(StepperCalibrationStep.MeasureBacklash, vm.Step);
        vm.Backlash = 0;
        await vm.SaveAsync();
        Assert.Equal(StepperCalibrationStep.Done, vm.Step);
        Assert.Contains("$100=285.714", grbl.Lines);

        // The controller now reports the saved steps/mm on the next $$ dump.
        provider.ValueLines = ["$100=285.714", "$130=200.000", "$160=0.000"];
        await vm.NewCalibrationAsync();

        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);
        Assert.Equal(285.714, vm.CurrentStepsPerUnit);
        Assert.Null(vm.NewStepsPerUnit);
        Assert.Null(vm.MeasuredDistance);
        Assert.Null(vm.Backlash);
    }

    [Fact]
    public async Task Warns_and_skips_the_check_when_travel_is_unknown()
    {
        var (vm, grbl, _) = Create(homed: false);
        await vm.InitializeAsync();
        await vm.NextAsync();
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
        Assert.Contains("G21G91G1X100F500", grbl.Lines);
        Assert.Contains("space check", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Writes_backlash_only_when_the_setting_exists()
    {
        var (vm, grbl, _) = Create(backlashSetting: true);
        await vm.InitializeAsync();
        vm.MeasuredDistance = 100;
        await vm.NextAsync();               // forward
        await vm.NextAsync();               // return
        vm.Backlash = 0.25;
        await vm.SaveAsync();
        Assert.Contains(grbl.Lines, l => l.StartsWith("$100="));
        Assert.Contains(grbl.Lines, l => l == "$160=0.25");
        Assert.True(vm.BacklashSupported);
        Assert.Contains("Calibration saved", vm.Status);
        Assert.Contains("Steps/mm: 250", vm.Status);
        Assert.Contains("backlash 0.25 mm saved", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Current_backlash_is_shown_and_new_shortfall_is_added_to_it()
    {
        var (vm, grbl, provider) = Create(extraSettings: ["$160=0.040"]);
        await vm.InitializeAsync();
        Assert.True(vm.BacklashSupported);
        Assert.Equal(0.04, vm.CurrentBacklash);

        vm.MeasuredDistance = 100;
        await vm.NextAsync();               // forward
        await vm.NextAsync();               // return -> MeasureBacklash

        // The field is the additional shortfall, not the whole compensation:
        // the return move already ran with the stored 0.04 mm applied.
        Assert.Equal(0d, vm.Backlash);
        vm.Backlash = 0.01;
        await vm.SaveAsync();

        Assert.Contains("$160=0.05", grbl.Lines);
        Assert.DoesNotContain(grbl.Lines, l => l == "$160=0.01");
        Assert.Contains("backlash 0.05 mm saved", vm.Status, StringComparison.OrdinalIgnoreCase);

        // New calibration picks up the newly saved compensation from the controller.
        provider.ValueLines = ["$100=250.000", "$130=200.000", "$160=0.050"];
        await vm.NewCalibrationAsync();
        Assert.Equal(0.05, vm.CurrentBacklash);
    }

    [Fact]
    public async Task Zero_additional_backlash_keeps_the_current_compensation()
    {
        var (vm, grbl, _) = Create(extraSettings: ["$160=0.040"]);
        await vm.InitializeAsync();
        vm.MeasuredDistance = 100;
        await vm.NextAsync();
        await vm.NextAsync();
        Assert.Equal(0d, vm.Backlash);      // returned exactly: nothing to add
        await vm.SaveAsync();
        Assert.Contains("$160=0.04", grbl.Lines);
        Assert.Contains("backlash 0.04 mm saved", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Controller_without_backlash_settings_skips_the_backlash_step_and_disclaimer()
    {
        var (vm, grbl, _) = Create(backlashSetting: false);
        await vm.InitializeAsync();
        Assert.False(vm.BacklashSupported);
        vm.MeasuredDistance = 100;
        await vm.NextAsync();
        await vm.NextAsync();

        // No backlash input to collect: Save is available as soon as the return leg
        // finishes, and the wizard asks for no backlash value.
        Assert.True(vm.CanSave);
        Assert.Equal(0d, vm.Backlash);
        Assert.Contains("ready", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("backlash", vm.Status, StringComparison.OrdinalIgnoreCase);

        await vm.SaveAsync();
        Assert.DoesNotContain(grbl.Lines, l => l.StartsWith("$160="));
        Assert.Contains("Calibration saved", vm.Status);
        Assert.Contains("Steps/mm: 250", vm.Status);
        Assert.DoesNotContain("not supported", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("backlash", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Restores_modal_state_after_save()
    {
        var (vm, grbl, _) = Create();
        grbl.Modal = new ModalState(false, false);   // G20 + G91
        await vm.InitializeAsync();
        vm.MeasuredDistance = 100;
        await vm.NextAsync();
        await vm.NextAsync();
        vm.Backlash = 0;
        await vm.SaveAsync();
        Assert.Equal(new[] { "G20", "G91" }, grbl.Lines.TakeLast(2));
    }

    [Fact]
    public async Task Stops_with_the_firmware_byte_during_a_move()
    {
        var (vm, grbl, _) = Create(isHal: true);
        await vm.InitializeAsync();
        var release = new TaskCompletionSource();
        grbl.OnSend = _ => release.Task;

        var move = vm.NextAsync();          // sets IsMoving, awaits the move
        Assert.True(vm.IsMoving);
        await vm.StopAsync();
        Assert.Equal(new[] { GrblRealtime.Stop }, grbl.Realtime);
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);

        release.SetResult();
        await move;
    }

    [Fact]
    public async Task Classic_stop_sends_reset_during_a_move()
    {
        var (vm, grbl, _) = Create(isHal: false);
        await vm.InitializeAsync();
        var release = new TaskCompletionSource();
        grbl.OnSend = _ => release.Task;

        var move = vm.NextAsync();
        await vm.StopAsync();
        Assert.Equal(new[] { GrblRealtime.Reset }, grbl.Realtime);

        release.SetResult();
        await move;
    }

    [Fact]
    public async Task Waits_for_a_real_idle_after_the_move_not_the_premove_replay()
    {
        var (vm, grbl, _) = Create();
        grbl.DeferMotionEmit = true;   // no post-move emission during SendAsync
        await vm.InitializeAsync();

        var move = vm.NextAsync();
        // The command was sent, but with the poller still reporting the pre-move
        // "Idle" the wizard must NOT advance — the subscribe-time replay no longer
        // fakes a completed move (C1 regression).
        Assert.Contains(grbl.Lines, l => l.StartsWith("G21G91G1X"));
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);
        Assert.True(vm.IsMoving);

        // The poller sees the axis move, then finish.
        grbl.EmitStatus("Run");
        grbl.EmitStatus("Idle");
        await move;
        Assert.Equal(StepperCalibrationStep.MeasureForward, vm.Step);
    }

    [Fact]
    public async Task Dialog_close_restores_modal_state_when_interrupted()
    {
        var (vm, grbl, _) = Create();
        grbl.Modal = new ModalState(false, false);   // G20 + G91
        await vm.InitializeAsync();
        vm.MeasuredDistance = 100;
        await vm.NextAsync();                        // mid-wizard: modal G91 left active
        await vm.OnDialogClosedAsync();
        Assert.Equal(new[] { "G20", "G91" }, grbl.Lines.TakeLast(2));
        Assert.Equal(StepperCalibrationStep.Setup, vm.Step);
    }
}
