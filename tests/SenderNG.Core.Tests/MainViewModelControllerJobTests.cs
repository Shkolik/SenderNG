/*
 * MainViewModelControllerJobTests.cs - observer mode for controller-driven file jobs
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

using System.Reactive.Subjects;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Modules.Fixed;
using SenderNG.ViewModels;

namespace SenderNG.Core.Tests;

/// <summary>
/// A controller that streams a file from its own storage drops every non-realtime
/// host byte without a reply. The shell must therefore observe, never fight: gate
/// the normal sends, keep only the cycle bar's hold/resume/stop (realtime bytes)
/// and show what the controller is running.
/// </summary>
[Collection("LocalizationState")]
public class MainViewModelControllerJobTests
{
    private sealed class FakeStateService : IGrblService
    {
        private readonly BehaviorSubject<MachineState> _state = new(new MachineState());

        public bool IsConnected { get; set; } = true;
        public List<string> Sends { get; } = [];
        public List<byte> Realtime { get; } = [];

        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() => IsConnected = false;
        public Task SendAsync(string line)
        {
            Sends.Add(line);
            return Task.CompletedTask;
        }
        public void SendRealtime(byte code) => Realtime.Add(code);
        public IObservable<MachineState> State => _state;

        public void Push(Action<MachineState> mutate)
        {
            mutate(_state.Value);
            _state.OnNext(_state.Value);
        }

        public void ClearRealtime() => Realtime.Clear();
    }

    private static SettingsService MakeSettings() =>
        new(Path.Combine(Path.GetTempPath(), "senderng-tests-" + Guid.NewGuid().ToString("N")));

    private static (FakeStateService Grbl, MainViewModel Vm, ProgramViewModel Program) Make()
    {
        var grbl = new FakeStateService();
        var settings = MakeSettings();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<ProgramViewModel>();
        var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);
        return (grbl, vm, provider.GetRequiredService<ProgramViewModel>());
    }

    private static void StartControllerJob(FakeStateService grbl, string status = "Run") =>
        grbl.Push(state =>
        {
            state.Status = status;
            state.SdStreamFile = "job.nc";
            state.SdStreamProgress = 42.3;
        });

    [Fact]
    public void A_controller_job_puts_the_sender_into_observer_mode()
    {
        var (grbl, vm, _) = Make();

        StartControllerJob(grbl);

        Assert.True(vm.IsControllerJobActive);
        Assert.Contains("job.nc", vm.ControllerJobText);
        Assert.Contains("42", vm.ControllerJobText);
        Assert.False(vm.CanSendMdi);
        Assert.Contains("running", vm.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Normal_sends_are_gated_while_observing()
    {
        var (grbl, vm, _) = Make();
        StartControllerJob(grbl);

        vm.MdiInput = "G0 X1";
        Assert.False(vm.SendMdiCommand.CanExecute(null));
        Assert.False(vm.HomeCommand.CanExecute(null));
        Assert.False(vm.UnlockCommand.CanExecute(null));
        Assert.False(vm.CheckCommand.CanExecute(null));
    }

    [Fact]
    public void Stop_and_hold_stay_available_while_the_job_reports_idle()
    {
        // grblHAL reports Idle between the blocks of a file job, with SD: still
        // present — the cycle bar must key off the job, not the status word.
        var (grbl, vm, _) = Make();
        StartControllerJob(grbl, status: "Idle");

        Assert.True(vm.IsControllerJobActive);
        Assert.True(vm.StopCommand.CanExecute(null));
        Assert.True(vm.FeedHoldCommand.CanExecute(null));
        Assert.False(vm.CycleStartCommand.CanExecute(null)); // not held: nothing to resume
    }

    [Fact]
    public void Stop_sends_a_controlled_stop_during_a_controller_job()
    {
        var (grbl, vm, _) = Make();
        StartControllerJob(grbl);
        grbl.ClearRealtime();

        Assert.True(vm.StopCommand.CanExecute(null));
        vm.StopCommand.Execute(null);

        // Bench T1: 0x19 aborts the stream and closes the file on grblHAL — no
        // reset needed, so the machine keeps its position and settings.
        Assert.Contains(GrblRealtime.Stop, grbl.Realtime);
        Assert.DoesNotContain(GrblRealtime.Reset, grbl.Realtime);
    }

    [Fact]
    public void Start_is_resume_only_and_sends_cycle_start()
    {
        var (grbl, vm, _) = Make();
        StartControllerJob(grbl, status: "Hold");
        grbl.ClearRealtime();

        Assert.True(vm.CycleStartCommand.CanExecute(null));
        vm.CycleStartCommand.Execute(null);

        Assert.Contains(GrblRealtime.CycleStart, grbl.Realtime);
    }

    [Fact]
    public void Start_cannot_launch_a_host_run_while_the_controller_runs_its_own()
    {
        var (grbl, vm, program) = Make();
        program.LoadGCode("G21\nG0 X10\nM2");

        StartControllerJob(grbl); // Run: resume is meaningless, a host run is forbidden

        Assert.True(program.ProgramRows.Count > 0);
        Assert.False(vm.CycleStartCommand.CanExecute(null));
        Assert.False(program.IsRunning);
    }

    [Fact]
    public void A_finished_controller_job_returns_the_sender_to_normal()
    {
        var (grbl, vm, _) = Make();
        StartControllerJob(grbl);

        grbl.Push(state =>
        {
            state.Status = "Idle";
            state.SdStreamFile = null;
            state.SdStreamProgress = null;
        });

        Assert.False(vm.IsControllerJobActive);
        Assert.Contains("finished", vm.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.CanSendMdi);
        Assert.True(vm.HomeCommand.CanExecute(null));
    }

    [Fact]
    public void An_ordinary_report_without_the_job_field_changes_nothing()
    {
        var (grbl, vm, _) = Make();
        StartControllerJob(grbl);

        // Every ordinary status report re-emits the state; only losing the SD:
        // field ends the observer mode.
        grbl.Push(state => state.Status = "Run");

        Assert.True(vm.IsControllerJobActive);
    }
}
