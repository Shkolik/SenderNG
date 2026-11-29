/*
 * ProbeMacroTests.cs - pre/post macros around a probing run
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

using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Core.Modules;
using SenderNG.Modules.Plugins;
using Xunit;

namespace SenderNG.Modules.Probing.Tests;

[Collection("LocalizationState")]
public class ProbeMacroTests : IDisposable
{
    private readonly string _dir;
    private readonly SettingsService _settings;

    public ProbeMacroTests()
    {
        UiThread.ResetForTests();
        _dir = Path.Combine(Path.GetTempPath(), "senderng-probe-macros-" + Guid.NewGuid().ToString("N"));
        _settings = new SettingsService(_dir);
    }

    [Fact]
    public async Task Pre_and_post_macros_wrap_the_probe_program()
    {
        var demo = new DemoGrblService(_settings.Load());
        await demo.ConnectAsync("demo");
        var recording = new RecordingGrblService(demo);
        var catalog = new FakeMacros(
            new MacroDefinition("Park", ["G0X1"]),
            new MacroDefinition("Clean", ["G0X2"]));
        var vm = new ProbeViewModel(recording, _settings, macroCatalog: catalog)
        {
            SelectedPreMacro = catalog.Macro("Park"),
            SelectedPostMacro = catalog.Macro("Clean"),
        };

        Assert.True(vm.HasMacros);
        await vm.StartAsync();

        var pre = recording.Lines.IndexOf("G0X1");
        var probe = recording.Lines.FindIndex(l => l.Contains("G38"));
        var post = recording.Lines.IndexOf("G0X2");

        Assert.True(pre >= 0, "pre macro was not sent: " + string.Join(" | ", recording.Lines));
        Assert.True(probe > pre, "probe program did not follow the pre macro");
        Assert.True(post > probe, "post macro did not follow the probe program");
    }

    [Fact]
    public void Macro_selectors_are_hidden_when_the_macro_module_is_unavailable()
    {
        var demo = new DemoGrblService(_settings.Load());
        var catalog = new FakeMacros(available: false, new MacroDefinition("Park", ["G0X1"]));
        var vm = new ProbeViewModel(demo, _settings, macroCatalog: catalog);

        Assert.False(vm.HasMacros);
        Assert.Single(vm.MacroChoices);
        Assert.Empty(vm.SelectedPreMacro!.Name);
    }

    [Fact]
    public async Task No_macro_lines_run_when_the_module_is_unavailable()
    {
        var demo = new DemoGrblService(_settings.Load());
        await demo.ConnectAsync("demo");
        var recording = new RecordingGrblService(demo);
        var catalog = new FakeMacros(available: false, new MacroDefinition("Park", ["G0X1"]));
        var vm = new ProbeViewModel(recording, _settings, macroCatalog: catalog);

        await vm.StartAsync();

        Assert.DoesNotContain("G0X1", recording.Lines);
    }

    [Fact]
    public async Task Post_macro_is_skipped_when_the_probe_program_fails()
    {
        var demo = new DemoGrblService(_settings.Load());
        await demo.ConnectAsync("demo");
        var recording = new RecordingGrblService(demo) { FailProgramLines = true };
        var catalog = new FakeMacros(new MacroDefinition("Clean", ["G0X2"]));
        var vm = new ProbeViewModel(recording, _settings, macroCatalog: catalog)
        {
            SelectedPostMacro = catalog.Macro("Clean"),
        };

        await vm.StartAsync();

        Assert.DoesNotContain("G0X2", recording.Lines);
    }

    private sealed class FakeMacros : IMacroCatalog
    {
        private readonly IReadOnlyList<MacroDefinition> _macros;

        public FakeMacros(params MacroDefinition[] macros)
            : this(available: true, macros)
        {
        }

        public FakeMacros(bool available, params MacroDefinition[] macros)
        {
            IsAvailable = available;
            _macros = macros;
        }

        public bool IsAvailable { get; }

        public IReadOnlyList<MacroDefinition> Macros => _macros;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public ProbeMacroChoice Macro(string name) =>
            new(name, name);
    }

    private sealed class RecordingGrblService(IGrblService inner) : IGrblService
    {
        public List<string> Lines { get; } = [];

        public bool FailProgramLines { get; set; }

        public bool IsConnected => inner.IsConnected;

        public IObservable<MachineState> State => inner.State;

        public Task ConnectAsync(string port) => inner.ConnectAsync(port);

        public void Disconnect() => inner.Disconnect();

        public void SendRealtime(byte code) => inner.SendRealtime(code);

        public Task SendAsync(string line)
        {
            Lines.Add(line);
            return FailProgramLines
                ? Task.FromException(new InvalidOperationException("error:22"))
                : inner.SendAsync(line);
        }

        public Task<string> SendProgramLineAsync(string line, CancellationToken cancellationToken = default)
        {
            Lines.Add(line);
            return inner.SendProgramLineAsync(line, cancellationToken);
        }

        public Task RefreshWorkParametersAsync() => inner.RefreshWorkParametersAsync();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
