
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

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Windows.Input;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.Core.Commands;
using SenderNG.Core.Localization;

namespace CNC.Core.ViewModels;

/// <summary>How the app connects to a controller, chosen in the connect dialog.</summary>
public enum ConnectMode
{
    Serial,
    Network,
    Demo,
}

/// <summary>What the user picked in the connect dialog (valid after Connect closes true).</summary>
public sealed record ConnectResult(ConnectMode Mode, string? Port, int BaudRate, string? Endpoint,
    ConnectResetMode SerialResetMode = ConnectResetMode.None, string? ProfileId = null, int DemoAxes = 3);

/// <summary>A named "On connect" reset option for the Serial tab (ioSender dropdown).</summary>
public sealed record ResetModeOption(ConnectResetMode Mode, string Name);

/// <summary>
/// Connect dialog: three tabs — Serial (live auto-refreshing port list + baud),
/// Network (TCP endpoint for grblHAL Ethernet boards) and Demo (simulated controller).
/// Serial is grayed out when no ports are enumerated, Network only when the
/// settings enable network connectivity, Demo is always available and switches
/// the app into demo mode. Port enumeration goes through
/// <see cref="IComPortService"/> so the dialog is cross-platform; the network
/// transport is <see cref="TcpGrblTransport"/> behind <see cref="RealGrblService"/>.
/// </summary>
public class ConnectViewModel : ViewModelBase, IClosableDialog, IDisposable
{
    private const int AutoRefreshIntervalMs = 1000;

    private readonly GlobalSettings _global;
    private readonly IComPortService? _ports;
    private readonly System.Action<System.Action>? _ui;
    private readonly LocalizationService? _localization;
    private readonly Func<ConnectResult, Task<string?>>? _connect;
    private MachineProfile _profile;
    private IReadOnlyList<MachineProfile> _allProfiles;
    private ProfileRow? _selectedProfile;
    private Timer? _autoRefreshTimer;
    private string _selectedPort = string.Empty;
    private int _baudRate = 115200;
    private ConnectResetMode _resetMode = ConnectResetMode.None;
    private string _networkEndpoint = string.Empty;
    private int _demoAxes = 3;
    private int _selectedIndex;
    private bool _isConnecting;
    private string? _errorMessage;

    public event EventHandler<bool>? CloseRequested;

    /// <param name="connect">
    /// Performs the actual connection for the chosen result and returns a
    /// user-facing error message, or null on success. When null (unit tests and
    /// headless hosts without a controller) the dialog closes as soon as Connect
    /// is pressed, preserving the old behavior. The host supplies it so the dialog
    /// can stay open while connecting and report a failure without closing.
    /// </param>
    /// <param name="ui">
    /// Optional marshaller that runs an action on the UI thread. When absent
    /// (e.g. unit tests, headless) the auto-refresh applies directly.
    /// </param>
    public ConnectViewModel(MachineProfile profile, GlobalSettings global, IComPortService? comPorts = null,
        System.Action<System.Action>? ui = null, LocalizationService? localization = null,
        IEnumerable<MachineProfile>? profiles = null, Func<ConnectResult, Task<string?>>? connect = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(global);
        _profile = profile;
        _global = global;
        _ports = comPorts;
        _ui = ui;
        _localization = localization ?? LocalizationService.Current;
        _connect = connect;

        ResetModeOptions =
        [
            new(ConnectResetMode.None, Resolve("connect.reset.none", "No action")),
            new(ConnectResetMode.ToggleDtr, Resolve("connect.reset.dtr", "Toggle DTR")),
            new(ConnectResetMode.ToggleRts, Resolve("connect.reset.rts", "Toggle RTS")),
        ];
        var list = profiles?.ToList();
        _allProfiles = list is null || list.Count == 0 ? [profile] : list;
        Profiles = _allProfiles.Select(p => new ProfileRow(p.Id, p.Name, p.MachineTypeId)).ToList();
        _selectedProfile = Profiles.FirstOrDefault(p => p.Id == profile.Id) ?? Profiles[0];

        ConnectCommand = new DelegateCommand(_ => _ = ConnectAsync(), _ => CanConnect);
        CancelCommand = new DelegateCommand(_ => RequestClose(false), _ => !IsConnecting);

        ApplyPrefill(_profile);

        // Default to the first usable tab: Serial when ports exist, otherwise
        // Network when enabled, otherwise Demo (always available).
        SelectedIndex = HasPorts ? 0 : NetworkEnabled ? 1 : 2;

        // Live-enumerate while the dialog is open: plugging in a controller
        // revives the (otherwise grayed-out) Serial tab without a manual refresh.
        _autoRefreshTimer = new Timer(_ => AutoRefreshPorts(), null, AutoRefreshIntervalMs, AutoRefreshIntervalMs);
    }

    /// <summary>Standard grbl / grblHAL baud choices (cross-platform friendly).</summary>
    public IReadOnlyList<int> BaudRates { get; } = [9600, 19200, 38400, 57600, 115200, 230400, 250000];

    /// <summary>Serial "On connect" reset options (ioSender dropdown): No action / Toggle DTR / Toggle RTS.
    /// Names resolve through the active locale when a localization service is set.</summary>
    public IReadOnlyList<ResetModeOption> ResetModeOptions { get; }

    /// <summary>Selected "On connect" reset action (persisted; applied when the serial port opens).</summary>
    public ConnectResetMode SelectedResetMode
    {
        get => _resetMode;
        set { if (SetField(ref _resetMode, value)) OnPropertyChanged(nameof(SelectedResetModeOption)); }
    }

    /// <summary>The matching named option, for binding the ComboBox selection.</summary>
    public ResetModeOption SelectedResetModeOption
    {
        get => ResetModeOptions.First(r => r.Mode == _resetMode);
        set
        {
            if (value is not null)
                SelectedResetMode = value.Mode;
        }
    }

    /// <summary>Ports as displayed in the Serial tab ("COM7 - USB Serial Device" when known).</summary>
    public ObservableCollection<SerialPortEntry> Ports { get; } = new();

    public DelegateCommand ConnectCommand { get; }

    public DelegateCommand CancelCommand { get; }

    /// <summary>True while the host's connect attempt is in flight: both footer buttons are locked.</summary>
    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (!SetField(ref _isConnecting, value))
                return;
            OnPropertyChanged(nameof(ConnectButtonLabel));
            RaiseCanConnectChanged();
            (CancelCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// Why the last connect attempt failed. Shown inline so the dialog can stay
    /// open with the user's port/address still filled in for a retry.
    /// </summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (!SetField(ref _errorMessage, value))
                return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    /// <summary>Clear a stale failure as soon as the user edits the target.</summary>
    private void ClearError() => ErrorMessage = null;

    public string SelectedPort
    {
        get => _selectedPort;
        set
        {
            if (SetField(ref _selectedPort, value ?? string.Empty))
            {
                ClearError();
                OnPropertyChanged(nameof(SelectedPortEntry));
                RaiseCanConnectChanged();
            }
        }
    }

    /// <summary>The selected <see cref="Ports"/> entry (the ComboBox binds this;
    /// <see cref="SelectedPort"/> stays the plain name used to open the port).</summary>
    public SerialPortEntry? SelectedPortEntry
    {
        get => Ports.FirstOrDefault(p => p.Name == _selectedPort);
        set
        {
            if (value is not null)
                SelectedPort = value.Name;
        }
    }

    public int BaudRate
    {
        get => _baudRate;
        set => SetField(ref _baudRate, value);
    }

    /// <summary>Selected tab as index (0 Serial, 1 Network, 2 Demo) for TabControl.SelectedIndex.</summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (SetField(ref _selectedIndex, Math.Clamp(value, 0, 2)))
            {
                ClearError();
                OnPropertyChanged(nameof(SelectedTab));
                OnPropertyChanged(nameof(ConnectButtonLabel));
                RaiseCanConnectChanged();
            }
        }
    }

    public ConnectMode SelectedTab => (ConnectMode)SelectedIndex;

    public IReadOnlyList<ProfileRow> Profiles { get; }

    public bool ProfileSelectorVisible => Profiles.Count > 1;

    public ProfileRow SelectedProfile
    {
        get => _selectedProfile!;
        set
        {
            if (value is null || value.Id == _selectedProfile?.Id) return;
            var profile = _allProfiles.FirstOrDefault(p => p.Id == value.Id);
            if (profile is null) return;
            _selectedProfile = value;
            OnPropertyChanged();
            ApplyPrefill(profile);
        }
    }

    /// <summary>Serial tab usable: at least one port was enumerated.</summary>
    public bool HasPorts => Ports.Count > 0;

    /// <summary>Serial tab content is grayed out when no ports are found.</summary>
    public bool SerialEnabled => HasPorts;

    /// <summary>Network tab is only available when the global settings say network connectivity is available.</summary>
    public bool NetworkEnabled => _global.NetworkAvailable;

    private string Resolve(string key, string fallback) =>
        _localization is null ? fallback : _localization.Resolve(key, fallback);

    public string NoPortsHint => HasPorts
        ? string.Empty
        : Resolve("connect.noPortsHint", "No serial ports found — plug in a controller and it will be detected automatically.");

    public string NetworkNote => NetworkEnabled
        ? Resolve("connect.networkNote", "Connect to a grblHAL controller over Ethernet/WiFi. Telnet: 192.168.5.1:23 · WebSocket: ws://192.168.5.1:80")
        : Resolve("connect.networkNoteDisabled", "Network connectivity is not enabled in settings (settings.json → NetworkAvailable).");

    /// <summary>Describes demo mode inside the Demo tab (the user must opt in knowingly).</summary>
    public string DemoDisclaimer => Resolve("connect.demoDisclaimer",
        "Demo mode simulates a controller locally so you can evaluate the app without hardware. Machine movement is not real.");

    /// <summary>Axis counts the demo controller can simulate (the Connect dialog offers only these).</summary>
    public IReadOnlyList<int> DemoAxisOptions { get; } = [3, 4, 5];

    /// <summary>Axes chosen for the next demo session (persisted by the caller on connect).</summary>
    public int DemoAxes
    {
        get => _demoAxes;
        set => SetField(ref _demoAxes, value);
    }

    public string ConnectButtonLabel => IsConnecting
        ? Resolve("connect.connecting", "Connecting…")
        : SelectedTab == ConnectMode.Demo
            ? Resolve("connect.startDemo", "Start demo")
            : Resolve("connect.connect", "Connect");

    /// <summary>Dialog window title, resolved through the active locale (the
    /// About dialog's <c>about.title</c> pattern); English fallback.</summary>
    public string Title => Resolve("connect.title", "Connect");

    public string NetworkEndpoint
    {
        get => _networkEndpoint;
        set
        {
            if (SetField(ref _networkEndpoint, value ?? string.Empty))
            {
                ClearError();
                OnPropertyChanged(nameof(IsWebSocket));
                RaiseCanConnectChanged();
            }
        }
    }

    /// <summary>
    /// True when the endpoint targets a WebSocket (<c>ws://</c>/<c>wss://</c>).
    /// Toggling rewrites the scheme and the protocol's default port (23 ↔ 80);
    /// a custom port is kept.
    /// </summary>
    public bool IsWebSocket
    {
        get => _networkEndpoint.TrimStart().StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
            || _networkEndpoint.TrimStart().StartsWith("wss://", StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value == IsWebSocket)
                return;
            NetworkEndpoint = RetargetTransport(NetworkEndpoint, value);
        }
    }

    private static string RetargetTransport(string endpoint, bool webSocket)
    {
        var trimmed = endpoint?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return webSocket ? "ws://192.168.5.1:80" : "192.168.5.1:23";

        if (!CNC.Core.Services.NetworkEndpoint.TryParse(trimmed, out _, out var host, out var port, out var secure))
            return webSocket ? "ws://" + trimmed : trimmed;

        if (webSocket)
        {
            var targetPort = port == CNC.Core.Services.NetworkEndpoint.TelnetDefaultPort
                ? CNC.Core.Services.NetworkEndpoint.WebSocketDefaultPort
                : port;
            return CNC.Core.Services.NetworkEndpoint.Format(
                CNC.Core.Services.NetworkTransport.WebSocket, host, targetPort);
        }

        var telnetPort = port == (secure
            ? CNC.Core.Services.NetworkEndpoint.SecureWebSocketDefaultPort
            : CNC.Core.Services.NetworkEndpoint.WebSocketDefaultPort)
            ? CNC.Core.Services.NetworkEndpoint.TelnetDefaultPort
            : port;
        return CNC.Core.Services.NetworkEndpoint.Format(
            CNC.Core.Services.NetworkTransport.Telnet, host, telnetPort);
    }

    /// <summary>The user's choice (valid only after Connect closes true).</summary>
    public ConnectResult? Result { get; private set; }

    /// <summary>Which serial port the user selected (valid only after Connect closes true).</summary>
    public string ResultPort => Result?.Port ?? string.Empty;

    /// <summary>Which baud the user selected (valid only after Connect closes true).</summary>
    public int ResultBaudRate => Result?.BaudRate ?? 0;

    /// <summary>Which network endpoint the user selected (valid only after Connect closes true).</summary>
    public string ResultEndpoint => Result?.Endpoint ?? string.Empty;

    private bool CanConnect => !IsConnecting && (SelectedTab switch
    {
        ConnectMode.Serial => !string.IsNullOrEmpty(SelectedPort),
        ConnectMode.Network => CNC.Core.Services.NetworkEndpoint.TryParse(
            NetworkEndpoint, out _, out _, out _, out _),
        _ => true,
    });

    private void RaiseCanConnectChanged() =>
        (ConnectCommand as DelegateCommand)?.RaiseCanExecuteChanged();

    /// <summary>
    /// Try the chosen target through the host callback. The dialog closes only when
    /// the host reports success; a failure keeps it open with the reason inline so
    /// the operator can fix the port/address and retry. Without a host callback
    /// (tests / headless) the selection is returned immediately, as before.
    /// </summary>
    private async Task ConnectAsync()
    {
        if (!CanConnect)
            return;

        ErrorMessage = null;
        var choice = BuildResult();

        if (_connect is null)
        {
            Result = choice;
            RequestClose(true);
            return;
        }

        IsConnecting = true;
        try
        {
            var error = await _connect(choice);
            if (error is null)
            {
                // Persistence of the last successful connection happens in the
                // caller, after it has verified the controller actually answered.
                Result = choice;
                RequestClose(true);
                return;
            }

            ErrorMessage = error;
        }
        catch (Exception ex)
        {
            ErrorMessage = string.Format(
                Resolve("app.msg.connectFailed", "Connection failed: {0}"), ex.Message);
        }
        finally
        {
            IsConnecting = false;
        }
    }

    private ConnectResult BuildResult() => SelectedTab switch
    {
        ConnectMode.Serial => new ConnectResult(
            ConnectMode.Serial, SelectedPort, BaudRate, null, SelectedResetMode, _profile.Id),
        ConnectMode.Network => new ConnectResult(
            ConnectMode.Network, null, 0, NetworkEndpoint?.Trim(), ProfileId: _profile.Id),
        _ => new ConnectResult(
            ConnectMode.Demo, null, 0, null, ProfileId: _profile.Id, DemoAxes: DemoAxes),
    };

    private void ApplyPrefill(MachineProfile profile)
    {
        _profile = profile;
        var savedBaud = profile.Connection.LastSerialBaudRate > 0
            ? profile.Connection.LastSerialBaudRate
            : profile.Connection.SerialBaudRate;
        _baudRate = BaudRates.Contains(savedBaud) ? savedBaud : 115200;
        _networkEndpoint = !string.IsNullOrWhiteSpace(profile.Connection.LastNetworkEndpoint)
            ? profile.Connection.LastNetworkEndpoint
            : "192.168.5.1:23"; // grblHAL factory network default
        _resetMode = ResetModeOptions.FirstOrDefault(
            r => r.Mode == profile.Connection.SerialResetMode, ResetModeOptions[0]).Mode;
        _demoAxes = Math.Clamp(profile.DemoAxes, DemoAxisOptions[0], DemoAxisOptions[^1]);
        OnPropertyChanged(nameof(BaudRate));
        OnPropertyChanged(nameof(NetworkEndpoint));
        OnPropertyChanged(nameof(IsWebSocket));
        OnPropertyChanged(nameof(SelectedResetMode));
        OnPropertyChanged(nameof(SelectedResetModeOption));
        OnPropertyChanged(nameof(DemoAxes));
        _selectedPort = string.Empty;
        RefreshPorts();
    }

    public void RefreshPorts()
    {
        var ports = _ports?.GetPortEntries() ?? Array.Empty<SerialPortEntry>();
        var previous = _selectedPort;

        Ports.Clear();
        foreach (var p in ports)
            Ports.Add(p);

        var names = ports.Select(p => p.Name).ToArray();
        // Prefer the current selection, then the last successful port, then the
        // profile's preferred port. With nothing persisted, pick the first real
        // (USB/PCI) port over phantom/Bluetooth entries so first-run doesn't
        // default to a virtual port, falling back to any enumerated port.
        SelectedPort = names.Contains(previous) ? previous
            : names.Contains(_profile.Connection.LastSerialPort) ? _profile.Connection.LastSerialPort
            : names.Contains(_profile.Connection.SerialPort) ? _profile.Connection.SerialPort
            : (ports.FirstOrDefault(p => p.Preferred)?.Name ?? names.FirstOrDefault()) ?? string.Empty;

        OnPropertyChanged(nameof(HasPorts));
        OnPropertyChanged(nameof(SerialEnabled));
        OnPropertyChanged(nameof(NoPortsHint));
        OnPropertyChanged(nameof(SelectedPortEntry));
        RaiseCanConnectChanged();
    }

    /// <summary>
    /// Periodically re-enumerate ports. Only when the enumerated set actually
    /// changes do we refresh the UI — steady state stays untouched so the user's
    /// selection/scroll position is never disturbed by a no-op timer tick.
    /// </summary>
    private void AutoRefreshPorts()
    {
        // Enumerate on the timer (threadpool) thread; the comparison is pure
        // reads, and the UI mutation is marshalled so ObservableCollection changes
        // stay on the dispatcher thread in the Avalonia app. The cheap name-only
        // pass detects changes; the device-name lookup (registry walk on Windows)
        // only runs when the port set actually changed.
        var current = _ports?.GetPorts() ?? Array.Empty<string>();
        if (current.Length == Ports.Count
            && current.All(name => Ports.Any(p => p.Name == name))
            && Ports.All(p => current.Contains(p.Name)))
            return;

        if (_ui is not null)
            _ui(() => RefreshPorts());
        else
            RefreshPorts();
    }

    protected void RequestClose(bool result)
    {
        // The dialog is closing; stop background port enumeration.
        _autoRefreshTimer?.Dispose();
        _autoRefreshTimer = null;
        CloseRequested?.Invoke(this, result);
    }

    public void Dispose()
    {
        _autoRefreshTimer?.Dispose();
        _autoRefreshTimer = null;
        GC.SuppressFinalize(this);
    }
}
