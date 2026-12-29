/*
 * UpdatesSettingsLeaf.cs - App Settings > Global > Updates leaf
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
using SenderNG.Core.Updates;

namespace CNC.Core.ViewModels;

public sealed class UpdateChannelOption : ViewModelBase
{
    public UpdateChannelOption(UpdateChannel value, string label)
    {
        Value = value;
        Label = label;
    }

    public UpdateChannel Value { get; }
    public string Label { get; private set; }

    internal void Relocalize(string label)
    {
        if (Label == label)
            return;
        Label = label;
        OnPropertyChanged(nameof(Label));
    }
}

/// <summary>Global settings for checking and choosing the release channel. All
/// three writes go straight to global.json so no profile owns an update preference.</summary>
public sealed class UpdatesSettingsLeaf : AppSettingsLeaf
{
    private readonly SettingsService _settings;
    private readonly GlobalSettings _global;
    private readonly Func<string, string, string> _resolve;

    public UpdatesSettingsLeaf(
        SettingsService settings,
        Func<string, string, string> resolve,
        string name,
        string description)
        : base("updates", name, description)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(resolve);
        _settings = settings;
        _global = settings.Global;
        _resolve = resolve;
        ChannelOptions =
        [
            new UpdateChannelOption(UpdateChannel.Stable, _resolve("appSettings.updates.stable", "Stable")),
            new UpdateChannelOption(UpdateChannel.Weekly, _resolve("appSettings.updates.weekly", "Weekly Preview"))
        ];
    }

    public IReadOnlyList<UpdateChannelOption> ChannelOptions { get; }

    public string EnabledLabel => _resolve("appSettings.updates.enabled", "Enable updates");
    public string ChannelLabel => _resolve("appSettings.updates.channel", "Update channel");
    public string CheckOnStartupLabel => _resolve("appSettings.updates.checkOnStartup", "Check for updates on startup");

    public bool UpdatesEnabled
    {
        get => _global.UpdatesEnabled;
        set
        {
            if (_global.UpdatesEnabled == value)
                return;
            _global.UpdatesEnabled = value;
            _settings.SaveGlobal(_global);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfigure));
        }
    }

    public bool CanConfigure => UpdatesEnabled;

    public UpdateChannelOption? SelectedChannel
    {
        get => ChannelOptions.First(o => o.Value == UpdateChannels.Parse(_global.UpdateChannel));
        set
        {
            // ComboBoxes can push null while being detached; keep the stored channel.
            if (value is null || value.Value == UpdateChannels.Parse(_global.UpdateChannel))
                return;
            _global.UpdateChannel = UpdateChannels.ToSetting(value.Value);
            _settings.SaveGlobal(_global);
            OnPropertyChanged();
        }
    }

    public bool CheckOnStartup
    {
        get => _global.CheckForUpdatesOnStartup;
        set
        {
            if (_global.CheckForUpdatesOnStartup == value)
                return;
            _global.CheckForUpdatesOnStartup = value;
            _settings.SaveGlobal(_global);
            OnPropertyChanged();
        }
    }

    internal void RelocalizeAll()
    {
        foreach (var option in ChannelOptions)
        {
            option.Relocalize(option.Value == UpdateChannel.Weekly
                ? _resolve("appSettings.updates.weekly", "Weekly Preview")
                : _resolve("appSettings.updates.stable", "Stable"));
        }
        OnPropertyChanged(nameof(EnabledLabel));
        OnPropertyChanged(nameof(ChannelLabel));
        OnPropertyChanged(nameof(CheckOnStartupLabel));
        OnPropertyChanged(nameof(SelectedChannel));
    }
}
