/*
 * ConsoleViewModel.cs - Console view model
 */

/*

Copyright (c) 2018-2022 Io Engineering (Terje Io)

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

using System.Collections.ObjectModel;
using System.Text.Json;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using SenderNG.ViewModels;
using SenderNG.Core.Commands;
using SenderNG.Core.Localization;

namespace SenderNG.Modules.Fixed;

/// <summary>Console display options, persisted under GlobalSettings.ModuleSettings["Console"]
/// (observability preferences are global — not machine-coupled).</summary>
public sealed class ConsoleOptions
{
    public bool Verbose { get; set; }

    /// <summary>Pin to the newest output on every line; off lets the user read back without being yanked down.</summary>
    public bool AutoScroll { get; set; } = true;

    public bool FilterRealtime { get; set; }
    public bool ShowAllRealtime { get; set; }
    public bool FilterOk { get; set; }

    /// <summary>Active status-poll interval in ms ('?' timer, min 50).</summary>
    public int ReportPollIntervalMs { get; set; } = 200;

    /// <summary>Status-poll interval in ms while settled Idle (min 50).</summary>
    public int IdleReportIntervalMs { get; set; } = 1000;
}

/// <summary>Loads/saves the console options section (defensive against Dictionary and JsonElement shapes).</summary>
public static class ConsoleSettingsStore
{
    public const string SectionKey = "Console";

    public static ConsoleOptions Load(GlobalSettings settings)
    {
        var options = new ConsoleOptions();
        if (settings.ModuleSettings.TryGetValue(SectionKey, out var raw) && AsObject(raw) is { } section)
        {
            options.Verbose = ReadBool(section, "Verbose") ?? options.Verbose;
            options.AutoScroll = ReadBool(section, "AutoScroll") ?? options.AutoScroll;
            options.FilterRealtime = ReadBool(section, "FilterRealtime") ?? options.FilterRealtime;
            options.ShowAllRealtime = ReadBool(section, "ShowAllRealtime") ?? options.ShowAllRealtime;
            options.FilterOk = ReadBool(section, "FilterOk") ?? options.FilterOk;
            options.ReportPollIntervalMs = Math.Clamp(ReadInt(section, "ReportPollIntervalMs") ?? options.ReportPollIntervalMs, 50, 60000);
            options.IdleReportIntervalMs = Math.Clamp(ReadInt(section, "IdleReportIntervalMs") ?? options.IdleReportIntervalMs, 50, 60000);
        }
        return options;
    }

    public static void Save(GlobalSettings settings, ConsoleOptions options)
    {
        settings.ModuleSettings[SectionKey] = new Dictionary<string, object?>
        {
            ["Verbose"] = options.Verbose,
            ["AutoScroll"] = options.AutoScroll,
            ["FilterRealtime"] = options.FilterRealtime,
            ["ShowAllRealtime"] = options.ShowAllRealtime,
            ["FilterOk"] = options.FilterOk,
            ["ReportPollIntervalMs"] = options.ReportPollIntervalMs,
            ["IdleReportIntervalMs"] = options.IdleReportIntervalMs,
        };
    }

    private static Dictionary<string, object?>? AsObject(object? value) => value switch
    {
        // Nullable annotations are erased at runtime, so a Dictionary<string, object?>
        // matches this arm too.
        Dictionary<string, object> typed => typed.ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
        JsonElement { ValueKind: JsonValueKind.Object } el => ReadObject(el),
        _ => null,
    };

    private static Dictionary<string, object?> ReadObject(JsonElement el)
    {
        var result = new Dictionary<string, object?>();
        foreach (var prop in el.EnumerateObject())
            result[prop.Name] = prop.Value;
        return result;
    }

    private static bool? ReadBool(IReadOnlyDictionary<string, object?> section, string key) =>
        section.TryGetValue(key, out var v)
            ? v switch
            {
                bool b => b,
                // Freshly deserialized settings.json exposes section values as JsonElement.
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                _ => null,
            }
            : null;

    private static int? ReadInt(IReadOnlyDictionary<string, object?> section, string key) =>
        section.TryGetValue(key, out var v)
            ? v switch
            {
                int i => i,
                long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
                double d when d is >= int.MinValue and <= int.MaxValue => (int)Math.Round(d),
                JsonElement { ValueKind: JsonValueKind.Number } el when el.TryGetInt32(out var i) => i,
                JsonElement { ValueKind: JsonValueKind.String } el
                    when int.TryParse(el.GetString(), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            }
            : null;
}

/// <summary>
/// Console tab: shows the controller's actual raw output (ioSender console
/// semantics). Every line the transport reads is rendered exactly as sent —
/// status reports, "ok"/"error:nn" replies, $I identity/options, [PRB:...]
/// results and $$ dumps. Demo mode publishes no raw lines, so the console no
/// longer floods with synthesized status strings.
/// <para>
/// Filters mirror ioSender's ResponseLog options: without Verbose only
/// meaningful lines are shown (status reports, "$" dumps, "ok" and
/// [GC...]/enumeration replies are hidden); with Verbose everything appears,
/// subject to "Filter out realtime responses" and "Show all realtime
/// responses" (unchanged status reports are hidden unless shown). The history
/// is unbounded: the view renders it as a virtualized list, so adding lines does
/// not re-measure the whole log (which is why the old TextBox needed a 200-line
/// cap).
/// </para>
/// </summary>
public class ConsoleViewModel : ViewModelBase
{
    private readonly SettingsService _settings;
    private readonly ConsoleOptions _options;
    private readonly IDisposable _linesSubscription;
    private readonly LocalizationService? _localization;
    private readonly IGrblService _grbl;
    private string? _lastStatusLine;

    public ObservableCollection<string> ConsoleLines { get; } = new();

    /// <summary>
    /// The console log as one joined string, used by "Copy all". Unlike the old
    /// TextBox binding this is built on demand, not on every incoming line.
    /// </summary>
    public string ConsoleText => string.Join(Environment.NewLine, ConsoleLines);

    public ConsoleViewModel(IGrblService grbl, SettingsService settings,
        LocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(grbl);
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _localization = localization;
        _grbl = grbl;
        _options = ConsoleSettingsStore.Load(settings.Global);

        ClearCommand = new DelegateCommand(_ => ConsoleLines.Clear());

        // Raw controller output, before status parsing, so the console shows
        // exactly what the controller sent. UiThread.Post keeps the collection
        // mutations on the UI thread when lines arrive from the reader thread.
        _linesSubscription = grbl.ReceivedLines.Subscribe(line => UiThread.Post(() => OnLineReceived(line)));
    }

    public DelegateCommand ClearCommand { get; }

    /// <summary>Show everything, including status reports and "ok" replies (ioSender "Verbose").</summary>
    public bool Verbose
    {
        get => _options.Verbose;
        set { if (_options.Verbose != value) { _options.Verbose = value; OnPropertyChanged(); Save(); } }
    }

    /// <summary>
    /// Keep the newest output in view. Off lets the operator scroll back and read
    /// while the controller keeps talking; the view only pins while this is true.
    /// </summary>
    public bool AutoScroll
    {
        get => _options.AutoScroll;
        set { if (_options.AutoScroll != value) { _options.AutoScroll = value; OnPropertyChanged(); Save(); } }
    }

    /// <summary>Hide "<...>" status reports even in verbose mode.</summary>
    public bool FilterRealtime
    {
        get => _options.FilterRealtime;
        set { if (_options.FilterRealtime != value) { _options.FilterRealtime = value; OnPropertyChanged(); Save(); } }
    }

    /// <summary>In verbose mode, show status reports even when nothing changed.</summary>
    public bool ShowAllRealtime
    {
        get => _options.ShowAllRealtime;
        set { if (_options.ShowAllRealtime != value) { _options.ShowAllRealtime = value; OnPropertyChanged(); Save(); } }
    }

    /// <summary>Hide "ok" replies (ioSender ResponseLogFilterOk; not exposed in the console UI).</summary>
    public bool FilterOk
    {
        get => _options.FilterOk;
        set { if (_options.FilterOk != value) { _options.FilterOk = value; OnPropertyChanged(); Save(); } }
    }

    /// <summary>
    /// How often the status '?' report is polled while the machine is active
    /// (min 50 ms). Lower values make limit/probe lamps and the DRO feel snappier
    /// at the cost of more controller traffic and console lines.
    /// </summary>
    public int ReportPollIntervalMs
    {
        get => _options.ReportPollIntervalMs;
        set
        {
            var v = Math.Clamp(value, 50, 60000);
            if (_options.ReportPollIntervalMs == v)
                return;
            _options.ReportPollIntervalMs = v;
            OnPropertyChanged();
            Save();
        }
    }

    /// <summary>
    /// Status '?' poll interval while the controller is settled in Idle (min 50 ms).
    /// Set it equal to <see cref="ReportPollIntervalMs"/> to keep the fast rate
    /// while idle; a longer interval keeps the raw console quieter.
    /// </summary>
    public int IdleReportIntervalMs
    {
        get => _options.IdleReportIntervalMs;
        set
        {
            var v = Math.Clamp(value, 50, 60000);
            if (_options.IdleReportIntervalMs == v)
                return;
            _options.IdleReportIntervalMs = v;
            OnPropertyChanged();
            Save();
        }
    }

    /// <summary>
    /// Append one line to the history. The view owns presentation: it renders the
    /// collection as a virtualized list and follows the end while Auto-scroll is on.
    /// </summary>
    public void Log(string line)
    {
        ConsoleLines.Add(line);
    }

    private void OnLineReceived(string data)
    {
        if (string.IsNullOrEmpty(data))
            return;

        var first = data[0];
        var isStatus = first == '<';
        var isError = data.StartsWith("error");
        // ioSender noise set hidden when not verbose: <status reports>, $
        // settings dumps, "ok", and [GC...]/enumeration replies.
        var isNoise = isStatus || first == '$' || first == 'o'
            || (first == '[' && (data.StartsWith("[GC") || IsEnumeration(data)));

        if (!Verbose && !isError && isNoise)
            return;

        if (isStatus && FilterRealtime)
            return;

        string? line = null;
        if (isError)
        {
            // ioSender semantics: show the raw reply with its explanation
            // appended, e.g. "error:2 - Missing the expected G-code word value
            // or numeric value format is not valid." Resolves through the active
            // locale when available (fallback: the built-in English dictionary).
            line = _localization?.DecorateError(data) ?? GrblErrorCodes.Decorate(data);
        }
        else if (data == "ok")
        {
            line = FilterOk ? null : data;
        }
        else if (isStatus)
        {
            // Verbose: status reports are shown only when they changed, unless
            // "Show all realtime responses" is set (ioSender stateChanged logic).
            var changed = data != _lastStatusLine;
            _lastStatusLine = data;
            if (changed || ShowAllRealtime)
                line = data;
        }
        else
        {
            // Alarm messages are asynchronous one-off lines; decode them like
            // error replies so the console shows the code and its explanation.
            line = _localization?.DecorateAlarm(data, _grbl.Capabilities.IsGrblHAL)
                ?? GrblAlarmCodes.Decorate(data, _grbl.Capabilities.IsGrblHAL);
        }

        if (line is null)
            return;

        Log(line);
    }

    private void Save()
    {
        try
        {
            var global = _settings.Global;
            ConsoleSettingsStore.Save(global, _options);
            _settings.SaveGlobal(global);
        }
        catch
        {
            // Best-effort persistence; console options still apply for the session.
        }
    }

    private static bool IsEnumeration(string data) =>
        data.StartsWith("[SETTING:") || data.StartsWith("[ERRORCODE:") ||
        data.StartsWith("[ALARMCODE:") || data.StartsWith("[SETTINGGROUP:") ||
        data.StartsWith("[SETTINGDESCR:");
}
