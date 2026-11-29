/*
 * ConnectViewHeadlessTests.cs - headless UI tests for the connect dialog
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

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using CNC.Core.ViewModels;
using SenderNG.Core.Localization;
using SenderNG.Views;
using Xunit;

namespace SenderNG.Tests;

[Collection("LocalizationState")]
public class ConnectViewHeadlessTests
{
    private sealed class StubPorts(string[] ports) : IComPortService
    {
        public string[] GetPorts() => ports;

        public IReadOnlyList<SerialPortEntry> GetPortEntries() =>
            ports.Select(p => new SerialPortEntry(p, $"{p} - USB Serial Device", false)).ToArray();
    }

    [AvaloniaFact]
    public void Enter_in_the_endpoint_box_starts_the_connect_attempt()
    {
        var previous = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var attempts = new List<ConnectResult>();
            var vm = new ConnectViewModel(
                new MachineProfile(), new GlobalSettings { NetworkAvailable = true },
                connect: choice =>
                {
                    attempts.Add(choice);
                    return Task.FromResult<string?>("No controller answered.");
                });
            vm.SelectedIndex = (int)ConnectMode.Network;
            vm.NetworkEndpoint = "192.168.5.1:23";

            var view = new ConnectView { DataContext = vm };
            var window = new Window { Width = 380, Height = 420, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // The operator edits the endpoint and presses Enter: the Connect button
            // is the dialog's default, so the attempt starts without clicking it.
            var endpoint = view.GetVisualDescendants().OfType<TextBox>().First();
            endpoint.Focus();
            Dispatcher.UIThread.RunJobs();

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            var choice = Assert.Single(attempts);
            Assert.Equal(ConnectMode.Network, choice.Mode);
            Assert.Equal("192.168.5.1:23", choice.Endpoint);
        }
        finally
        {
            LocalizationService.Current = previous;
        }
    }

    [AvaloniaFact]
    public void WebSocket_toggle_rewrites_the_endpoint_and_enter_connects_with_it()
    {
        var previous = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var attempts = new List<ConnectResult>();
            var vm = new ConnectViewModel(
                new MachineProfile(), new GlobalSettings { NetworkAvailable = true },
                connect: choice =>
                {
                    attempts.Add(choice);
                    return Task.FromResult<string?>("No controller answered.");
                });
            vm.SelectedIndex = (int)ConnectMode.Network;
            vm.NetworkEndpoint = "192.168.5.1:23";

            var view = new ConnectView { DataContext = vm };
            var window = new Window { Width = 380, Height = 420, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var webSocket = view.GetVisualDescendants().OfType<CheckBox>().Single();
            webSocket.IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsWebSocket);
            Assert.Equal("ws://192.168.5.1:80", vm.NetworkEndpoint);

            view.GetVisualDescendants().OfType<TextBox>().First().Focus();
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            var choice = Assert.Single(attempts);
            Assert.Equal("ws://192.168.5.1:80", choice.Endpoint);
        }
        finally
        {
            LocalizationService.Current = previous;
        }
    }

    [AvaloniaFact]
    public void Enter_on_the_closed_port_selector_starts_the_connect_attempt()
    {
        var previous = LocalizationService.Current;
        try
        {
            LocalizationService.Current = HeadlessTestCatalog.Locale;
            var attempts = new List<ConnectResult>();
            var vm = new ConnectViewModel(
                new MachineProfile(), new GlobalSettings(), new StubPorts(["COM3"]),
                connect: choice =>
                {
                    attempts.Add(choice);
                    return Task.FromResult<string?>("No controller answered.");
                });
            Assert.Equal(ConnectMode.Serial, vm.SelectedTab);

            var view = new ConnectView { DataContext = vm };
            var window = new Window { Width = 380, Height = 420, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // After changing the port the dropdown closes with focus still on it;
            // Enter must start the connect rather than only re-open the list.
            var portSelector = view.GetVisualDescendants().OfType<ComboBox>().First();
            portSelector.Focus();
            Dispatcher.UIThread.RunJobs();

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            var choice = Assert.Single(attempts);
            Assert.Equal(ConnectMode.Serial, choice.Mode);
            Assert.Equal("COM3", choice.Port);
        }
        finally
        {
            LocalizationService.Current = previous;
        }
    }
}
