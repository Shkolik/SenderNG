/*
 * ConsoleModule.cs - Console module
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

using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Modules;

namespace SenderNG.Modules.Fixed;

public class ConsoleModule : IModule, IModuleSettingsProvider
{
    private ConsoleViewModel? _console;

    // Console display options (verbose/filter toggles) and the status-poll
    // intervals are app-level — the same console and poll rate apply to every
    // machine — so the section persists in global.json, not in a profile
    // (ConsoleSettingsStore.Load/Save take GlobalSettings). The App Settings
    // Console leaf exposes the same options as the toolbar toggles plus the two
    // poll intervals; all fields bind the singleton ConsoleViewModel so both
    // surfaces stay in step and save through its options store.
    public SettingsScope Scope => SettingsScope.Global;

    public string Id => "console";
    public string Name => "Console";
    public string Description => "Live G-code console: send commands and watch controller responses.";
    public int Order => 21;
    public PanelHint Panel => PanelHint.Center;
    public bool IsVisibleByDefault => true;
    public bool CanHide => false;
    public IReadOnlyList<HotKey> HotKeys { get; } = [];

    public void RegisterServices(IServiceCollection services) =>
        services.AddSingleton<ConsoleViewModel>();

    public void AttachServices(IServiceProvider services) =>
        _console = services.GetService<ConsoleViewModel>();

    public IEnumerable<ModuleSettingBool> GetBoolSettingFields()
    {
        if (_console is not { } vm)
            return [];
        return
        [
            new ModuleSettingBool("Verbose", () => vm.Verbose, v => vm.Verbose = v,
                key: "module.console.verbose"),
            new ModuleSettingBool("Auto-scroll", () => vm.AutoScroll, v => vm.AutoScroll = v,
                key: "module.console.autoScroll"),
            new ModuleSettingBool("Filter out realtime responses", () => vm.FilterRealtime, v => vm.FilterRealtime = v,
                key: "module.console.filterRealtime"),
            new ModuleSettingBool("Show all realtime responses", () => vm.ShowAllRealtime, v => vm.ShowAllRealtime = v,
                key: "module.console.showAllRealtime"),
        ];
    }

    public IEnumerable<ModuleSettingField> GetSettingFields()
    {
        if (_console is not { } vm)
            return [];
        return
        [
            new ModuleSettingField(
                "Report poll interval",
                () => vm.ReportPollIntervalMs,
                v => vm.ReportPollIntervalMs = (int)Math.Round(v),
                key: "module.console.reportPollInterval",
                unitKey: "common.ms",
                unit: "ms"),
            new ModuleSettingField(
                "Idle report interval",
                () => vm.IdleReportIntervalMs,
                v => vm.IdleReportIntervalMs = (int)Math.Round(v),
                key: "module.console.idleReportInterval",
                unitKey: "common.ms",
                unit: "ms"),
        ];
    }

    public object CreateViewModel(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<ConsoleViewModel>();

    public object CreateView(object viewModel) =>
        new ConsoleView { DataContext = viewModel };
}
