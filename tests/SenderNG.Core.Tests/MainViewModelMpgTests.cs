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

[Collection("LocalizationState")]
public class MainViewModelMpgTests
{
    private sealed class FakeGrbl : IGrblService
    {
        private readonly BehaviorSubject<MachineState> _state = new(new MachineState());
        private readonly Subject<string> _received = new();
        private TaskCompletionSource<string>? _pauseReply;

        public bool IsConnected { get; private set; } = true;
        public event EventHandler? ConnectionChanged;
        public List<string> Sends { get; } = [];
        public List<string> ProgramSends { get; } = [];
        public List<byte> Realtime { get; } = [];

        public IObservable<MachineState> State => _state;
        public IObservable<string> ReceivedLines => _received;

        public Task ConnectAsync(string port) => Task.CompletedTask;

        public Task SendAsync(string line)
        {
            Sends.Add(line);
            return Task.CompletedTask;
        }

        public async Task<string> SendProgramLineAsync(string line, CancellationToken cancellationToken = default)
        {
            ProgramSends.Add(line);
            if (line.Trim().StartsWith("M0", StringComparison.OrdinalIgnoreCase))
            {
                Push(state => state.Status = "Hold");
                _pauseReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                return await _pauseReply.Task.WaitAsync(cancellationToken);
            }
            return "ok";
        }

        public void SendRealtime(byte code)
        {
            Realtime.Add(code);
            if (code == GrblRealtime.CycleStart
                && _state.Value.Status.StartsWith("Hold", StringComparison.OrdinalIgnoreCase))
            {
                Push(state => state.Status = "Run");
                _pauseReply?.TrySetResult("ok");
                _pauseReply = null;
            }
        }

        public void Disconnect()
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Reconnect()
        {
            IsConnected = true;
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Push(Action<MachineState> mutate)
        {
            mutate(_state.Value);
            _state.OnNext(_state.Value);
        }

        public void Receive(string line) => _received.OnNext(line);
    }

    private static SettingsService MakeSettings() =>
        new(Path.Combine(Path.GetTempPath(), "senderng-mpg-tests-" + Guid.NewGuid().ToString("N")));

    private static (FakeGrbl Grbl, MainViewModel Vm, ProgramViewModel Program, ServiceProvider Services) Make()
    {
        var grbl = new FakeGrbl();
        var settings = MakeSettings();
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IGrblService>(grbl);
        services.AddSingleton<ProgramViewModel>();
        var provider = services.BuildServiceProvider();
        var vm = new MainViewModel(grbl, settings, provider);
        return (grbl, vm, provider.GetRequiredService<ProgramViewModel>(), provider);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 300; i++)
        {
            if (condition())
                return;
            await Task.Delay(10);
        }
        Assert.True(condition(), message);
    }

    [Fact]
    public async Task Mpg_mode_locks_machine_commands_but_keeps_telemetry_live()
    {
        var (grbl, vm, _, provider) = Make();
        using var _ = vm;
        using var services = provider;

        grbl.Push(state => state.IsMpgActive = true);
        await WaitUntilAsync(() => vm.IsMpgLocked, "MPG:1 should show the blocking overlay");

        Assert.True(vm.IsBlockingOverlayVisible);
        Assert.False(vm.IsRunPromptVisible);
        Assert.False(vm.CanSendMdi);
        Assert.False(vm.SendMdiCommand.CanExecute(null));
        Assert.False(vm.CycleStartCommand.CanExecute(null));
        Assert.False(vm.FeedHoldCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.False(vm.HomeCommand.CanExecute(null));
        Assert.False(vm.UnlockCommand.CanExecute(null));
        Assert.False(vm.CheckCommand.CanExecute(null));
        Assert.False(vm.ResetCommand.CanExecute(null));

        vm.MdiInput = "G0 X1";
        vm.SendMdiCommand.Execute(null);
        vm.HomeCommand.Execute(null);
        vm.UnlockCommand.Execute(null);
        vm.CheckCommand.Execute(null);
        vm.ResetCommand.Execute(null);
        vm.FeedHoldCommand.Execute(null);
        vm.StopCommand.Execute(null);
        await Task.Delay(40);

        Assert.Empty(grbl.Sends);
        Assert.Empty(grbl.Realtime);
        Assert.True(grbl.IsConnected, "the lockout must not disconnect the controller");

        grbl.Push(state => state.Status = "Run");
        await WaitUntilAsync(() => vm.MachineState == "Run", "machine state should keep updating under the lock");
        grbl.Receive("error:9");
        await WaitUntilAsync(() => vm.Status.Contains("G-code", StringComparison.OrdinalIgnoreCase),
            "console lines should keep reaching the shell under the lock");

        Assert.True(vm.IsMpgLocked);
        Assert.Empty(grbl.Sends);
        Assert.Empty(grbl.Realtime);
    }

    [Fact]
    public async Task Mpg_release_unlocks_without_sending_anything_itself()
    {
        var (grbl, vm, _, provider) = Make();
        using var _ = vm;
        using var services = provider;

        grbl.Push(state => state.IsMpgActive = true);
        await WaitUntilAsync(() => vm.IsMpgLocked, "MPG:1 should lock");
        grbl.Push(state =>
        {
            state.IsMpgActive = false;
            state.Status = "Idle";
        });
        await WaitUntilAsync(() => !vm.IsMpgLocked, "MPG:0 should release the overlay");

        Assert.False(vm.IsBlockingOverlayVisible);
        Assert.True(vm.CanSendMdi);
        vm.MdiInput = "G0 X1";
        Assert.True(vm.SendMdiCommand.CanExecute(null));
        Assert.True(vm.HomeCommand.CanExecute(null));
        Assert.True(vm.ResetCommand.CanExecute(null));
        Assert.Empty(grbl.Sends);
        Assert.Empty(grbl.Realtime);

        vm.MdiInput = "G0 X1";
        vm.SendMdiCommand.Execute(null);
        await WaitUntilAsync(() => grbl.Sends.Contains("G0 X1"), "ordinary commands should work again after MPG:0");
    }

    [Fact]
    public async Task Disconnect_releases_mpg_lock_and_a_stale_report_cannot_relock_it()
    {
        var (grbl, vm, _, provider) = Make();
        using var _ = vm;
        using var services = provider;

        grbl.Push(state => state.IsMpgActive = true);
        await WaitUntilAsync(() => vm.IsMpgLocked, "MPG:1 should lock");
        grbl.Push(state =>
        {
            state.IsMpgActive = false;
            state.Status = "Idle";
        });
        await WaitUntilAsync(() => !vm.IsMpgLocked, "MPG:0 should release");
        grbl.Push(state => state.IsMpgActive = true);
        await WaitUntilAsync(() => vm.IsMpgLocked, "MPG:1 should lock again");
        grbl.Sends.Clear();
        grbl.Realtime.Clear();

        Assert.True(vm.DisconnectCommand.CanExecute(null));
        vm.DisconnectCommand.Execute(null);
        await WaitUntilAsync(() => !vm.IsConnected, "Disconnect should still be available under the lock");
        await WaitUntilAsync(() => !vm.IsMpgLocked, "disconnect should dismiss the lock without MPG:0");

        Assert.False(vm.IsBlockingOverlayVisible);
        Assert.Empty(grbl.Sends);
        Assert.Empty(grbl.Realtime);

        // Deliberately retain IsMpgActive=true on the disconnected service: a queued
        // old-connection report must not re-lock the now-disconnected shell.
        grbl.Push(_ => { });
        await Task.Delay(40);
        Assert.False(vm.IsMpgLocked);

        grbl.Reconnect();
        await WaitUntilAsync(() => vm.IsConnected, "reconnect should restore the connection");
        await Task.Delay(40);
        Assert.False(vm.IsMpgLocked, "a new connection must not inherit the old pendant lock");
    }

    [Fact]
    public async Task Pending_tool_change_prompt_is_suspended_by_mpg_and_returns_after_release()
    {
        var (grbl, vm, program, provider) = Make();
        using var _ = vm;
        using var services = provider;

        Assert.True(await vm.LoadTextAsync("T1\n(MSG, first tool)\nM0\nG0 X1\nM2\n", "mpg-pause.nc"));
        vm.CycleStartCommand.Execute(null);
        await WaitUntilAsync(() => program.IsRunning && program.IsToolChangePromptVisible && vm.IsRunPromptVisible,
            "the program should park at its M0 tool-change prompt");
        var pending = program.PendingToolChange;
        Assert.NotNull(pending);

        grbl.Push(state => state.IsMpgActive = true);
        await WaitUntilAsync(() => vm.IsMpgLocked, "MPG:1 should take precedence over the prompt");

        Assert.True(vm.IsBlockingOverlayVisible);
        Assert.False(vm.IsRunPromptVisible);
        Assert.True(program.IsToolChangePromptVisible);
        Assert.Same(pending, program.PendingToolChange);
        Assert.False(vm.CycleStartCommand.CanExecute(null));
        Assert.False(vm.PromptStopCommand.CanExecute(null));
        var realtimeBefore = grbl.Realtime.Count;
        var programSendsBefore = grbl.ProgramSends.Count;

        // Execute bypasses CanExecute by design; the action methods must also refuse.
        vm.CycleStartCommand.Execute(null);
        vm.PromptStopCommand.Execute(null);
        vm.StopCommand.Execute(null);
        await Task.Delay(40);
        Assert.Equal(realtimeBefore, grbl.Realtime.Count);
        Assert.Equal(programSendsBefore, grbl.ProgramSends.Count);
        Assert.True(program.IsRunning);

        grbl.Push(state => state.IsMpgActive = false);
        await WaitUntilAsync(() => !vm.IsMpgLocked, "MPG:0 should restore the prompt");

        Assert.True(vm.IsRunPromptVisible);
        Assert.Same(pending, program.PendingToolChange);
        Assert.True(vm.CycleStartCommand.CanExecute(null));
        Assert.True(vm.PromptStopCommand.CanExecute(null));
        Assert.Equal(realtimeBefore, grbl.Realtime.Count);

        vm.CycleStartCommand.Execute(null);
        await WaitUntilAsync(() => grbl.Realtime.Count > realtimeBefore
                && grbl.Realtime[^1] == GrblRealtime.CycleStart,
            "the restored prompt's Resume should release the existing pause");
        await WaitUntilAsync(() => !program.IsRunning, "the program should finish after the resumed pause");
    }

    [Fact]
    public async Task Pending_load_question_is_suspended_by_mpg_without_resolving_its_answer()
    {
        var (grbl, vm, _, provider) = Make();
        using var _ = vm;
        using var services = provider;

        var load = vm.LoadTextAsync("M6\nG0 X1\nM2\n", "mpg-load.nc");
        await WaitUntilAsync(() => vm.IsLoadPromptVisible, "an M6 file should ask the load-time tool-change question");
        Assert.False(load.IsCompleted);

        grbl.Push(state => state.IsMpgActive = true);
        await WaitUntilAsync(() => vm.IsMpgLocked, "MPG:1 should take precedence over the load question");

        Assert.True(vm.IsBlockingOverlayVisible);
        Assert.False(vm.IsLoadPromptVisible);
        Assert.False(vm.LoadPromptProceedCommand.CanExecute(null));
        Assert.False(vm.LoadPromptConvertCommand.CanExecute(null));
        Assert.False(vm.LoadPromptCancelCommand.CanExecute(null));

        // Bypass CanExecute too: the pending question must not be answered while locked.
        vm.LoadPromptProceedCommand.Execute(null);
        await Task.Delay(40);
        Assert.False(load.IsCompleted);

        grbl.Push(state => state.IsMpgActive = false);
        await WaitUntilAsync(() => vm.IsLoadPromptVisible, "MPG:0 should restore the same load question");

        Assert.True(vm.LoadPromptCancelCommand.CanExecute(null));
        vm.LoadPromptCancelCommand.Execute(null);
        Assert.False(await load);
    }
}
