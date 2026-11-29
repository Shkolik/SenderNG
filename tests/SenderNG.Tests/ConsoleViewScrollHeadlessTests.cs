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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Core.Localization;
using SenderNG.Modules.Fixed;
using Xunit;

namespace SenderNG.Tests;

[Collection("LocalizationState")]
public class ConsoleViewScrollHeadlessTests
{
    private sealed class QuietGrbl : IGrblService
    {
        public Subject<string> Lines { get; } = new();
        public bool IsConnected => true;
        public IObservable<MachineState> State => System.Reactive.Linq.Observable.Empty<MachineState>();
        public IObservable<string> ReceivedLines => Lines;
        public Task ConnectAsync(string port) => Task.CompletedTask;
        public void Disconnect() { }
        public Task SendAsync(string line) => Task.CompletedTask;
        public void SendRealtime(byte code) { }
    }

    private static SettingsService MakeSettings() =>
        new(Path.Combine(Path.GetTempPath(), "senderng-console-view-" + Guid.NewGuid().ToString("N")));

    private static (ConsoleView View, Window Window, ConsoleViewModel Vm) OpenConsole()
    {
        var vm = new ConsoleViewModel(new QuietGrbl(), MakeSettings());
        var view = new ConsoleView { DataContext = vm };
        var window = new Window { Width = 320, Height = 220, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (view, window, vm);
    }

    [AvaloniaFact]
    public void Header_groups_the_four_options_in_two_columns()
    {
        var previousLoc = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var (view, window, _) = OpenConsole();
            window.Width = 700; // room for the longest label pair side by side
            Dispatcher.UIThread.RunJobs();

            var boxes = view.GetVisualDescendants().OfType<CheckBox>().ToList();

            Assert.Equal(4, boxes.Count);
            // Two rows: the checkboxes share exactly two Y positions...
            Assert.Equal(2, boxes.Select(b => Math.Round(b.Bounds.Y)).Distinct().Count());
            // ...and two columns: each row has one box at the left edge and one offset.
            Assert.Equal(2, boxes.Select(b => Math.Round(b.Bounds.X)).Distinct().Count());
            window.Close();
        }
        finally
        {
            LocalizationService.Current = previousLoc;
        }
    }

    [AvaloniaFact]
    public void Long_history_is_virtualized()
    {
        var previousLoc = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var (view, window, vm) = OpenConsole();

            for (var i = 0; i < 20_000; i++)
                vm.Log($"line {i} " + new string('x', 80));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(20_000, vm.ConsoleLines.Count);
            // Only the visible rows (plus a small buffer) exist as controls; a
            // non-virtualized ItemsControl would realise all 20,000.
            var realized = view.GetVisualDescendants().OfType<SelectableTextBlock>().Count();
            Assert.InRange(realized, 1, 200);

            // And the view still follows the end.
            var viewer = view.WiredScrollViewer!;
            Assert.True(viewer.Offset.Y > 0, $"expected the history to be pinned to the end, Y={viewer.Offset.Y}");
            var visible = view.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Select(t => t.Text ?? string.Empty).ToList();
            Assert.Contains(visible, t => t.StartsWith("line 19999", StringComparison.Ordinal));
            window.Close();
        }
        finally
        {
            LocalizationService.Current = previousLoc;
        }
    }

    [AvaloniaFact]
    public void New_output_pins_vertically_without_shifting_horizontally()
    {
        var previousLoc = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var (view, window, vm) = OpenConsole();
            var viewer = view.WiredScrollViewer!;

            // Long lines make the horizontal scrollbar appear; enough of them
            // make the log taller than the viewport.
            for (var i = 0; i < 40; i++)
                vm.Log(new string('x', 400) + i);
            Dispatcher.UIThread.RunJobs();

            Assert.True(viewer.Extent.Width > viewer.Viewport.Width, "expected a horizontal scrollbar");
            Assert.True(viewer.Offset.Y > 0, $"expected a vertical autoscroll, got Y={viewer.Offset.Y}");

            // The user looks at the beginning of the lines, then a new line arrives.
            viewer.Offset = new Vector(0, viewer.Offset.Y);
            Dispatcher.UIThread.RunJobs();

            vm.Log(new string('y', 500));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, viewer.Offset.X);
            window.Close();
        }
        finally
        {
            LocalizationService.Current = previousLoc;
        }
    }

    [AvaloniaFact]
    public void AutoScroll_off_keeps_the_viewport_where_the_user_left_it()
    {
        var previousLoc = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var (view, window, vm) = OpenConsole();
            var viewer = view.WiredScrollViewer!;

            // A long, virtualized history: the list holds it all, only the visible
            // rows are realized.
            for (var i = 0; i < 2_000; i++)
                vm.Log($"line {i}");
            Dispatcher.UIThread.RunJobs();

            vm.AutoScroll = false;
            viewer.Offset = new Vector(0, 500); // user scrolled back to read
            Dispatcher.UIThread.RunJobs();

            for (var i = 0; i < 20; i++)
                vm.Log($"new line {i}");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(500, viewer.Offset.Y, 1);

            // Turning it back on reveals the newest output again.
            vm.AutoScroll = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewer.Offset.Y > 500, $"autoscroll did not resume, Y={viewer.Offset.Y}");
            window.Close();
        }
        finally
        {
            LocalizationService.Current = previousLoc;
        }
    }

    [AvaloniaFact]
    public void ScrollViewer_is_released_on_detach_and_rewired_on_reattach()
    {
        var previousLoc = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;

            var view = new ConsoleView();
            var window = new Window { Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(view.WiredScrollViewer);
            Assert.True(view.ScrollChangedHooked);

            window.Content = null;
            Dispatcher.UIThread.RunJobs();

            Assert.Null(view.WiredScrollViewer);
            Assert.False(view.ScrollChangedHooked);

            window.Content = view;
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(view.WiredScrollViewer);
            Assert.True(view.ScrollChangedHooked);
        }
        finally
        {
            LocalizationService.Current = previousLoc;
        }
    }
}
