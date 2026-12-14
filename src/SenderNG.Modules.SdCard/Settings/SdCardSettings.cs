/*
 * SdCardSettings.cs - per-profile settings for the SD-card module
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
using SenderNG.Modules.Common;

namespace SenderNG.Modules.SdCard.Settings;

/// <summary>The module's per-machine settings; defaults are the shipped behaviour.</summary>
public sealed class SdCardConfig
{
    /// <summary>List every file type (<c>$F+</c>) instead of the firmware's CNC
    /// whitelist. Off by default: the filtered list is what a sender is for.</summary>
    public bool ShowAllFiles { get; set; }
}

/// <summary>
/// Reads/writes the module's section in the active machine profile. Settings are
/// per machine (a card holds the programs of the machine it is in), and the
/// generic SDK helper tolerates a missing or corrupt section.
/// </summary>
public sealed class SdCardSettingsStore(SettingsService settings)
{
    /// <summary>Profile section key — the module id.</summary>
    public const string SectionKey = "sdcard";

    /// <summary>Relays the settings service's change event so the view model can
    /// follow an edit made in App Settings without a circular dependency.</summary>
    public event Action? Changed
    {
        add => settings.Changed += value;
        remove => settings.Changed -= value;
    }

    public SdCardConfig Load() =>
        ModuleSettingsJson.Load<SdCardConfig>(settings.Load(), SectionKey) ?? new SdCardConfig();

    public void Update(Action<SdCardConfig> change)
    {
        var profile = settings.Load();
        var config = ModuleSettingsJson.Load<SdCardConfig>(profile, SectionKey) ?? new SdCardConfig();
        change(config);
        ModuleSettingsJson.Save(profile, SectionKey, config);
        settings.Save(profile);
    }
}
