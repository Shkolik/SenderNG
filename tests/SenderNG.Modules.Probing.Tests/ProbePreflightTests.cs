/*
 * ProbePreflightTests.cs - probe-connected verification and status gate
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
using SenderNG.Modules.Plugins;
using SenderNG.Modules.Probing.Core;
using Xunit;
using Signals = CNC.Core.Signals;

namespace SenderNG.Modules.Probing.Tests;

[Collection("LocalizationState")]
public class ProbePreflightTests : IDisposable
{
    private readonly string _dir;
    private readonly SettingsService _settings;

    public ProbePreflightTests()
    {
        UiThread.ResetForTests();
        _dir = Path.Combine(Path.GetTempPath(), "senderng-probe-preflight-" + Guid.NewGuid().ToString("N"));
        _settings = new SettingsService(_dir);
    }

    [Fact]
    public void Default_profile_enables_the_status_check_but_not_manual_verification()
    {
        var p = ProbingProfile.CreateDefault();

        Assert.False(p.ValidateProbeConnected);
        Assert.True(p.CheckProbeStatus);
    }

    [Fact]
    public async Task Start_refuses_when_the_report_says_the_probe_is_disconnected()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle", Signals = Signals.ProbeDisconnected });
        var vm = new ProbeViewModel(grbl, _settings);

        await vm.StartAsync();

        Assert.Equal("Probe is not connected.", vm.LastResult);
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Start_refuses_when_the_probe_is_already_asserted()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle", Signals = Signals.Probe });
        var vm = new ProbeViewModel(grbl, _settings);

        await vm.StartAsync();

        Assert.Equal("Probe is asserted - release it before starting.", vm.LastResult);
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Manual_verification_is_asked_and_cancel_aborts_the_run()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle" });
        var prompt = new FakePrompt(ProbeVerifyResult.Cancelled);
        var vm = new ProbeViewModel(grbl, _settings, verificationPrompt: prompt)
        {
            ValidateProbeConnected = true,
        };

        await vm.PreflightAsync();

        Assert.Equal(1, prompt.Calls);
        Assert.Equal("Probe verification cancelled.", vm.LastResult);
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Manual_verification_can_be_skipped_by_the_operator()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle" });
        var prompt = new FakePrompt(ProbeVerifyResult.ContinueWithoutVerification);
        var vm = new ProbeViewModel(grbl, _settings, verificationPrompt: prompt)
        {
            ValidateProbeConnected = true,
        };

        var ok = await vm.PreflightAsync();

        Assert.True(ok);
        Assert.Equal(1, prompt.Calls);
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Manual_verification_is_remembered_for_the_session()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle" });
        var prompt = new FakePrompt(ProbeVerifyResult.ContinueWithoutVerification);
        var vm = new ProbeViewModel(grbl, _settings, verificationPrompt: prompt)
        {
            ValidateProbeConnected = true,
        };

        Assert.True(await vm.PreflightAsync());
        Assert.True(await vm.PreflightAsync());

        Assert.Equal(1, prompt.Calls);
    }

    [Fact]
    public async Task Manual_verification_is_skipped_when_the_probe_is_already_asserted()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle", Signals = Signals.Probe });
        var prompt = new FakePrompt(ProbeVerifyResult.Cancelled);
        var vm = new ProbeViewModel(grbl, _settings, verificationPrompt: prompt)
        {
            ValidateProbeConnected = true,
            CheckProbeStatus = false,
        };

        var ok = await vm.PreflightAsync();

        Assert.True(ok);
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public void Verification_dialog_closes_verified_when_the_probe_signal_arrives()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle" });
        using var vm = new ProbeVerifyViewModel(grbl);

        grbl.Push(new MachineState { Status = "Idle", Signals = Signals.Probe });

        Assert.Equal(ProbeVerifyResult.Verified, vm.Result);
    }

    [Fact]
    public void Verification_dialog_cancel_and_continue_have_distinct_results()
    {
        var grbl = new FakeGrbl(new MachineState { Status = "Idle" });

        using (var cancelled = new ProbeVerifyViewModel(grbl))
        {
            cancelled.CancelCommand.Execute(null);
            Assert.Equal(ProbeVerifyResult.Cancelled, cancelled.Result);
        }

        using var continued = new ProbeVerifyViewModel(grbl);
        continued.ContinueCommand.Execute(null);
        Assert.Equal(ProbeVerifyResult.ContinueWithoutVerification, continued.Result);
    }

    private sealed class FakePrompt(ProbeVerifyResult result) : IProbeVerificationPrompt
    {
        public int Calls { get; private set; }

        public Task<ProbeVerifyResult> VerifyAsync()
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeGrbl(MachineState initial) : IGrblService
    {
        private readonly BehaviorSubject<MachineState> _state = new(initial);

        public bool IsConnected { get; private set; } = true;

        public IObservable<MachineState> State => _state;

        public void Push(MachineState state) => _state.OnNext(state);

        public Task ConnectAsync(string port) => Task.CompletedTask;

        public void Disconnect() => IsConnected = false;

        public Task SendAsync(string line) => Task.CompletedTask;

        public Task<string> SendProgramLineAsync(string line, CancellationToken cancellationToken = default)
            => Task.FromResult("ok");

        public void SendRealtime(byte code) { }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
