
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

namespace SenderNG.Core.Modules;

/// <summary>Where a module's settings section is persisted.</summary>
public enum SettingsScope
{
    /// <summary>Machine-coupled: the section lives in the active profile's file
    /// (<c>profiles/&lt;id&gt;.json</c>, <see cref="CNC.Core.Services.MachineProfile.ModuleSettings"/>).
    /// Default — one machine's jog steps, macros, tools … are not another's.</summary>
    Profile,

    /// <summary>App-level: the section lives in <c>global.json</c>
    /// (<see cref="CNC.Core.Services.GlobalSettings.ModuleSettings"/>) and is shared
    /// by every machine. Built-in example: the Console module's display options.</summary>
    Global,
}

/// <summary>Modules implement this to expose editable fields in App Settings.</summary>
public interface IModuleSettingsProvider
{
    /// <summary>Declares where the module's settings section lives. The module's own
    /// store reads/writes the matching bag: <c>MachineProfile.ModuleSettings</c> for
    /// <see cref="SettingsScope.Profile"/> (default), <c>GlobalSettings.ModuleSettings</c>
    /// for <see cref="SettingsScope.Global"/>.</summary>
    SettingsScope Scope => SettingsScope.Profile;

    /// <summary>Numeric fields; default none (prefer CreateSettingsView).</summary>
    IEnumerable<ModuleSettingField> GetSettingFields() => [];

    /// <summary>Optional boolean fields (checkboxes); default none.</summary>
    IEnumerable<ModuleSettingBool> GetBoolSettingFields() => [];

    /// <summary>Module-provided settings UI, injected into the App Settings card.
    /// When non-null it replaces the generic field lists.</summary>
    object? CreateSettingsView() => null;

    /// <summary>Called once after host build so the module can resolve services
    /// (settings fields may be read before the module's own UI is ever opened).</summary>
    void AttachServices(IServiceProvider services) { }
}

public sealed class ModuleSettingField(string label, Func<double> get, Action<double> set, string? key = null,
    string? unitKey = null, string? unit = null)
{
    public string Label { get; } = label;
    /// <summary>Optional localization key resolved through LocalizationService (fallback = <see cref="Label"/>).</summary>
    public string? Key { get; } = key;
    /// <summary>Optional localization key for the unit shown after the input (e.g.
    /// <c>common.mm</c>), resolved through LocalizationService with <see cref="Unit"/> as
    /// the fallback. A field with no unit is dimensionless (a count, a scale factor).</summary>
    public string? UnitKey { get; } = unitKey;
    /// <summary>The unit's English text ("mm", "steps/mm"), used when the active locale
    /// has no entry for <see cref="UnitKey"/>.</summary>
    public string? Unit { get; } = unit;
    public Func<double> Get { get; } = get;
    public Action<double> Set { get; } = set;
}

public sealed class ModuleSettingBool(string label, Func<bool> get, Action<bool> set, string? key = null)
{
    public string Label { get; } = label;
    /// <summary>Optional localization key resolved through LocalizationService (fallback = <see cref="Label"/>).</summary>
    public string? Key { get; } = key;
    public Func<bool> Get { get; } = get;
    public Action<bool> Set { get; } = set;
}
