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

using CNC.Core.Services;
using SenderNG.Modules.Fixed;
using SenderNG.Modules.Plugins;

namespace SenderNG.Core.Tests;

/// <summary>
/// A controller-driven SD job reports Idle between blocks, so the ordinary
/// "not running" gates would leave motion/settings commands enabled while the
/// controller silently drops them. Each sender must also watch SdStreamFile.
/// </summary>
[Collection("LocalizationState")]
public class ObserverGatingTests
{
    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met within the test window");
            await Task.Delay(10);
        }
    }

    private static void Push(JogViewModelTests.RecordingGrbl grbl, string? sdFile) =>
        grbl.Push(new MachineState(4) { Status = "Idle", SdStreamFile = sdFile });

    [Fact]
    public async Task Jog_is_disabled_while_a_controller_job_streams()
    {
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        var vm = new JogViewModel(grbl, JogViewModelTests.MakeSettings());
        Push(grbl, null);
        await WaitFor(() => vm.CanJog);

        Push(grbl, "job.nc");
        await WaitFor(() => !vm.CanJog);
    }

    [Fact]
    public async Task Goto_is_disabled_while_a_controller_job_streams()
    {
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        var vm = new GotoViewModel(grbl, new CNC.Core.GrblInfoState());
        grbl.Push(new MachineState(4) { Status = "Idle", IsHomed = true });
        await WaitFor(() => vm.CanOperate);

        Push(grbl, "job.nc");
        await WaitFor(() => !vm.CanOperate);
    }

    [Fact]
    public async Task Dro_zero_is_disabled_while_a_controller_job_streams()
    {
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        var vm = new DroViewModel(grbl);
        await WaitFor(() => vm.CanZero);

        Push(grbl, "job.nc");
        await WaitFor(() => !vm.CanZero);
    }

    [Fact]
    public void Dro_zero_tracks_the_connection_state()
    {
        // The DRO is built before connecting: a connection change is not a state
        // emission, so the zero gate must be re-raised on ConnectionChanged.
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        grbl.IsConnected = false;
        var vm = new DroViewModel(grbl);
        Assert.False(vm.CanZero);
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        grbl.SetConnected(true);
        Assert.True(vm.CanZero);
        Assert.Contains(nameof(DroViewModel.CanZero), raised);

        grbl.SetConnected(false);
        Assert.False(vm.CanZero);
        Assert.Equal(2, raised.Count(name => name == nameof(DroViewModel.CanZero)));
    }

    [Fact]
    public async Task Offsets_editor_is_disabled_while_a_controller_job_streams()
    {
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        var vm = new OffsetsViewModel(grbl, JogViewModelTests.MakeSettings());
        Assert.True(vm.IsReady);

        Push(grbl, "job.nc");
        await WaitFor(() => !vm.IsReady);
    }

    [Fact]
    public async Task Work_parameter_selectors_are_disabled_while_a_controller_job_streams()
    {
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        var vm = new WorkParametersViewModel(grbl);
        await WaitFor(() => vm.CanChange);

        Push(grbl, "job.nc");
        await WaitFor(() => !vm.CanChange);
    }

    [Fact]
    public async Task Macros_are_disabled_while_a_controller_job_streams()
    {
        var grbl = new JogViewModelTests.RecordingGrbl([]);
        var vm = new MacroViewModel(JogViewModelTests.MakeSettings(), grbl);
        await WaitFor(() => vm.CanRunMacros);

        Push(grbl, "job.nc");
        await WaitFor(() => !vm.CanRunMacros);
    }
}
