/*
 * LocalizedStateTests.cs - localized machine-state badge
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
using SenderNG.Core.Localization;
using SenderNG.ViewModels;
using Xunit;

namespace SenderNG.Core.Tests;

public class LocalizedStateTests
{
    [Fact]
    public void Machine_state_badge_follows_the_active_locale()
    {
        var settings = new SettingsService(
            Path.Combine(Path.GetTempPath(), "senderng-localized-state-" + Guid.NewGuid().ToString("N")));
        var locale = LocalizationService.LoadFromDirectory(
            Path.Combine(AppContext.BaseDirectory, "Locale"), "ru");
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(locale);
        services.AddSingleton(_ => new DemoGrblService(settings.Load()));
        services.AddSingleton<RealGrblService>();
        var subject = new BehaviorSubject<MachineState>(new MachineState(3) { Status = "Idle" });
        var vm = new MainViewModel(new StateGrbl(subject), settings, services.BuildServiceProvider());

        subject.OnNext(new MachineState(3) { Status = "Alarm", AlarmCode = 12 });

        Assert.Equal("АВАРИЯ:12", vm.MachineStateDisplay);
        Assert.StartsWith("АВАРИЯ:12", vm.MachineStateTooltip);
        Assert.StartsWith("АВАРИЯ:12", vm.Status);

        subject.OnNext(new MachineState(3) { Status = "Idle" });
        Assert.Equal("ГОТОВ", vm.MachineStateDisplay);
    }

    private sealed class StateGrbl(BehaviorSubject<MachineState> state) : IGrblService
    {
        public bool IsConnected => true;
        public IObservable<MachineState> State => state;
        public ControllerCapabilities Capabilities => ControllerCapabilities.Full;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }
}
