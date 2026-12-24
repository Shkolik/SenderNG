/*
 * OffsetsViewHeadlessTests.cs - opening the offsets widget reloads controller offsets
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
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Modules.Fixed;
using Xunit;

namespace SenderNG.Tests;

/// <summary>
/// The offsets widget is cached and reattached every time its flyout opens. Opening
/// it must ask the controller for $# so offsets changed by a grblHAL keypad plugin
/// (which publishes no table snapshot) replace the stale cached rows.
/// </summary>
public sealed class OffsetsViewHeadlessTests
{
    [AvaloniaFact]
    public async Task Reopening_the_widget_reloads_offsets_changed_on_the_controller()
    {
        var grbl = new ExternalOffsetGrbl();
        var dir = Path.Combine(Path.GetTempPath(), "senderng-offsets-view-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(dir);
        settings.Save(settings.Load());
        var vm = new OffsetsViewModel(grbl, settings);
        var view = new OffsetsView { DataContext = vm };
        var row = Assert.Single(vm.Rows, x => x.Code == "G54");
        Assert.Equal("0", row.Cells[0].Value);

        var window = new Window { Width = 900, Height = 700, Content = view };
        try
        {
            // First open reads the controller even though the VM predates the view.
            window.Show();
            await WaitFor(() => grbl.RefreshCalls == 1, "opening the widget should request $#");
            Assert.Equal("0", row.Cells[0].Value);

            // Close the flyout. The keypad changes G54 on the controller directly;
            // no WorkParametersChanges snapshot is published for that write.
            window.Content = null;
            await Pump();
            grbl.SetBoardOffset("G54", 0, 26.172);
            grbl.SetBoardOffset("G54", 1, 21.852);
            grbl.PublishWorkOffsets(26.172, 21.852, 0);
            await Pump();
            Assert.Equal(1, grbl.RefreshCalls); // closed widget does not poll the controller
            Assert.Equal("0", row.Cells[0].Value);

            // Reopening the same cached view reloads the board table into the rows.
            window.Content = view;
            await WaitFor(
                () => grbl.RefreshCalls == 2 && row.Cells[0].Value == "26.172",
                "reopening the widget should reload the changed offsets");

            Assert.Equal(2, grbl.RefreshCalls);
            Assert.Equal(["26.172", "21.852", "0"], row.Values);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Open_widget_reloads_when_the_reported_work_offset_changes()
    {
        var grbl = new ExternalOffsetGrbl();
        var dir = Path.Combine(Path.GetTempPath(), "senderng-offsets-wco-" + Guid.NewGuid().ToString("N"));
        var settings = new SettingsService(dir);
        settings.Save(settings.Load());
        var vm = new OffsetsViewModel(grbl, settings);
        var view = new OffsetsView { DataContext = vm };
        var row = Assert.Single(vm.Rows, x => x.Code == "G54");

        var window = new Window { Width = 900, Height = 700, Content = view };
        try
        {
            window.Show();
            await WaitFor(() => grbl.RefreshCalls == 1, "opening the widget should request $#");

            // The keypad changes the active offset. Its status reports carry the new
            // WCO, but no work-parameter snapshot; the open editor must re-read $#.
            grbl.SetBoardOffset("G54", 0, 26.172);
            grbl.SetBoardOffset("G54", 1, 21.852);
            grbl.PublishWorkOffsets(26.172, 21.852, 0);

            await WaitFor(
                () => grbl.RefreshCalls == 2 && row.Cells[0].Value == "26.172",
                "a changed WCO should reload the open widget");
            Assert.Equal(["26.172", "21.852", "0"], row.Values);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitFor(Func<bool> condition, string because, int attempts = 500)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (condition())
                return;
            await Pump();
        }
        Assert.True(condition(), because);
    }

    private static async Task Pump()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(16);
        await Task.Yield();
    }

    /// <summary>Controller with an out-of-band board table. A refresh publishes a
    /// fresh snapshot, like RealGrblService's $# read; no other path does.</summary>
    private sealed class ExternalOffsetGrbl : IGrblService
    {
        private readonly BehaviorSubject<MachineState> _state = new(new MachineState(3));
        private readonly BehaviorSubject<WorkParameters> _parameters =
            new(WorkParameters.CreateDefault(3, 2));

        public bool IsConnected => true;
        public int RefreshCalls { get; private set; }
        public ControllerCapabilities Capabilities { get; } = new()
        {
            IsKnown = true,
            IsGrblHAL = true,
            NumAxes = 3,
            NumTools = 2,
        };
        public IObservable<MachineState> State => _state;
        public IObservable<WorkParameters> WorkParametersChanges => _parameters;
        public WorkParameters WorkParameters => _parameters.Value;
        private WorkParameters Board { get; set; } = WorkParameters.CreateDefault(3, 2);

        public void SetBoardOffset(string code, int axis, double value)
        {
            var board = Board.Clone();
            board.CoordinateSystems.Single(x => x.Code == code).Values[axis] = value;
            Board = board;
        }

        public Task RefreshWorkParametersAsync()
        {
            RefreshCalls++;
            _parameters.OnNext(Board.Clone());
            return Task.CompletedTask;
        }

        public void PublishWorkOffsets(params double[] workOffsets)
        {
            var state = _state.Value;
            state.WorkOffsets = workOffsets;
            _state.OnNext(state);
        }

        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public void SendRealtime(byte code) { }
        public Task SendAsync(string line) => Task.CompletedTask;
    }
}
