/*
 * MacroCatalog.cs - exposes the Macro module to other modules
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

using System.Collections.Specialized;
using System.ComponentModel;
using CNC.Core.Services;
using SenderNG.Core.Modules;

namespace SenderNG.Modules.Plugins;

/// <summary>
/// App-side <see cref="IMacroCatalog"/> over <see cref="MacroViewModel"/>. The
/// service exists only because the Macro module is loaded; <see cref="IsAvailable"/>
/// additionally honours the profile's macro-module visibility, so hiding the
/// Macro module removes the probing pre/post selectors rather than silently
/// running hidden macros.
/// </summary>
public sealed class MacroCatalog : IMacroCatalog
{
    private readonly MacroViewModel _macros;
    private readonly SettingsService _settings;

    public MacroCatalog(MacroViewModel macros, SettingsService settings)
    {
        _macros = macros ?? throw new ArgumentNullException(nameof(macros));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _macros.Macros.CollectionChanged += OnCollectionChanged;
        foreach (var macro in _macros.Macros)
            macro.PropertyChanged += OnMacroChanged;
        _settings.Changed += OnSettingsChanged;
    }

    public event EventHandler? Changed;

    public bool IsAvailable => IsModuleVisible() && _macros.Macros.Any(IsRunnable);

    public IReadOnlyList<MacroDefinition> Macros =>
        _macros.Macros
            .Where(IsRunnable)
            .Select(macro => new MacroDefinition(
                macro.Name,
                macro.Code.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            .ToList();

    private bool IsModuleVisible()
    {
        var modules = _settings.Load().Modules;
        return !modules.TryGetValue("macro", out var visible) || visible;
    }

    private static bool IsRunnable(MacroItem macro) =>
        !string.IsNullOrWhiteSpace(macro.Name) && !string.IsNullOrWhiteSpace(macro.Code);

    private void OnSettingsChanged() => RaiseChanged();

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (MacroItem macro in e.OldItems)
                macro.PropertyChanged -= OnMacroChanged;
        }
        if (e.NewItems is not null)
        {
            foreach (MacroItem macro in e.NewItems)
                macro.PropertyChanged += OnMacroChanged;
        }
        RaiseChanged();
    }

    private void OnMacroChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MacroItem.Name) or nameof(MacroItem.Code))
            RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
