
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

using System.Reactive.Linq;
using System.Reactive.Subjects;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Modules.Plugins;

namespace SenderNG.Core.Tests;

public class CoolantViewModelTests
{
    private sealed class RecordingGrbl(List<string> sent) : IGrblService
    {
        private readonly BehaviorSubject<MachineState> _subject = new(new MachineState(3));
        public bool IsConnected => true;
        public IObservable<MachineState> State => _subject;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public void SendRealtime(byte code) => sent.Add($"RT:{code:X2}");

        public Task SendAsync(string line)
        {
            sent.Add(line);
            return Task.CompletedTask;
        }

        public void Push(MachineState state) => _subject.OnNext(state);
    }

    [Fact]
    public void Coolant_starts_off()
    {
        var vm = new CoolantViewModel(new RecordingGrbl([]));

        Assert.False(vm.IsFlood);
        Assert.False(vm.IsMist);
    }

    [Fact]
    public void Toggle_commands_send_realtime_override_bytes()
    {
        var sent = new List<string>();
        var vm = new CoolantViewModel(new RecordingGrbl(sent));

        vm.ToggleFloodCommand.Execute(null);
        vm.ToggleMistCommand.Execute(null);

        Assert.Equal(["RT:A0", "RT:A1"], sent);
    }

    [Fact]
    public void State_subscription_mirrors_machine_coolant()
    {
        var grbl = new RecordingGrbl([]);
        var vm = new CoolantViewModel(grbl);

        grbl.Push(new MachineState(3) { Flood = true });
        Assert.True(vm.IsFlood);
        Assert.False(vm.IsMist);

        grbl.Push(new MachineState(3) { Flood = true, Mist = true });
        Assert.True(vm.IsFlood);
        Assert.True(vm.IsMist);

        grbl.Push(new MachineState(3) { Mist = true });
        Assert.False(vm.IsFlood);
        Assert.True(vm.IsMist);
    }
}

public class CoolantCapabilityVisibilityTests
{
    /// <summary>Test double that overrides Capabilities to simulate classic grbl (no M7).</summary>
    private sealed class CapsGrbl(ControllerCapabilities caps) : IGrblService
    {
        private readonly System.Reactive.Subjects.BehaviorSubject<MachineState> _sub =
            new(new MachineState(3));
        private ControllerCapabilities _caps = caps;
        public bool IsConnected => true;
        public System.IObservable<MachineState> State => _sub;
        public ControllerCapabilities Capabilities => _caps;
        public event EventHandler? CapabilitiesChanged;
        public void SetCapabilities(ControllerCapabilities caps)
        {
            _caps = caps;
            CapabilitiesChanged?.Invoke(this, EventArgs.Empty);
        }
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public void SendRealtime(byte code) { }
        public Task SendAsync(string line) => Task.CompletedTask;
    }

    [Fact]
    public void Classic_grbl_without_m7_hides_mist_toggle()
    {
        var grbl = new CapsGrbl(new ControllerCapabilities { IsGrblHAL = false, CoolantMist = false });
        var vm = new CoolantViewModel(grbl);

        Assert.True(vm.HasFlood);
        Assert.False(vm.HasMist);
    }

    [Fact]
    public void GrblHAL_shows_both_coolant_toggles()
    {
        var grbl = new CapsGrbl(ControllerCapabilities.Full);
        var vm = new CoolantViewModel(grbl);

        Assert.True(vm.HasFlood);
        Assert.True(vm.HasMist);
    }

    [Fact]
    public void Capabilities_arriving_after_construction_show_the_mist_toggle()
    {
        // The panel is built before connecting (capabilities Unknown -> mist off);
        // the handshake must re-evaluate the visibility binding, not leave it stale.
        var grbl = new CapsGrbl(ControllerCapabilities.Unknown);
        using var vm = new CoolantViewModel(grbl);
        Assert.False(vm.HasMist);
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        grbl.SetCapabilities(ControllerCapabilities.Full);

        Assert.True(vm.HasMist);
        Assert.Contains(nameof(CoolantViewModel.HasMist), raised);
        Assert.Contains(nameof(CoolantViewModel.HasFlood), raised);
    }
}

public class DemoGrblServiceCoolantTests
{
    [Fact]
    public async Task Realtime_overrides_toggle_flood_and_mist_independently()
    {
        var svc = new DemoGrblService(new MachineProfile());
        await svc.ConnectAsync("demo");

        svc.SendRealtime(GrblRealtime.CoolantFloodToggle);
        var st = await svc.State.FirstAsync();
        Assert.True(st.Flood);
        Assert.False(st.Mist);

        // Mist on while flood stays on (M9's both-off problem avoided).
        svc.SendRealtime(GrblRealtime.CoolantMistToggle);
        st = await svc.State.FirstAsync();
        Assert.True(st.Flood);
        Assert.True(st.Mist);

        // Flood off alone.
        svc.SendRealtime(GrblRealtime.CoolantFloodToggle);
        st = await svc.State.FirstAsync();
        Assert.False(st.Flood);
        Assert.True(st.Mist);
    }
}
