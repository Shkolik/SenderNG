/*
 * SdCardModule.cs - the SD-card module's contract, DI registration and settings leaf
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
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Modules;
using SenderNG.Modules.SdCard.Core;
using SenderNG.Modules.SdCard.Localization;
using SenderNG.Modules.SdCard.Settings;
using SenderNG.Modules.SdCard.ViewModels;

namespace SenderNG.Modules.SdCard;

/// <summary>
/// The SD-card flyout. It is an optional module: install the DLL and the flyout
/// can be enabled in App Settings, remove it and the app has no idea storage
/// browsing exists. The module never starts a controller-side run — with the
/// sender connected the sender owns the cycle, so a file is downloaded into the
/// Program tab and the operator starts it.
/// </summary>
public sealed class SdCardModule : IModule, IModuleSettingsProvider, ILocalizedModule, IPluginInfo
{
    /// <summary>Stable id: settings section, locale folder and settings keys.</summary>
    public const string ModuleId = "sdcard";

    public string Id => ModuleId;
    public string Name => "SD Card";
    public string Description => "Browse, download and delete files on the controller's SD card.";

    /// <summary>After the Plot 3D tabs (22/23) and before the right-panel widgets.</summary>
    public int Order => 52;

    public PanelHint Panel => PanelHint.Flyout;
    public bool IsVisibleByDefault => false;
    public bool CanHide => true;
    public IReadOnlyList<HotKey> HotKeys { get; } = [];

    public string Version => "0.1.0";
    public string Author => "Andrew Shkolik";
    public string License => "BSD-3-Clause";

    public IReadOnlyDictionary<string, string> LocalizationKeys { get; } =
        new Dictionary<string, string>
        {
            ["module.sdcard.name"] = "SD Card",
            ["module.sdcard.description"] = "Browse, download and delete files on the controller's SD card.",
            ["module.sdcard.showAll"] = "Show all file types",
        };

    private SdCardSettingsStore? _settings;

    public SettingsScope Scope => SettingsScope.Profile;

    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<SdCardSettingsStore>();
        services.AddSingleton(sp => new SdCardClient(
            sp.GetRequiredService<IGrblService>(),
            sp.GetRequiredService<IProgramHost>()));
        services.AddSingleton(sp => new SdCardViewModel(
            sp.GetRequiredService<IGrblService>(),
            sp.GetRequiredService<SdCardClient>(),
            sp.GetRequiredService<SdCardSettingsStore>(),
            sp.GetService<IFileDialogService>()));
    }

    public void AttachServices(IServiceProvider services)
    {
        // Captured before the view model is resolved: its state subscription posts
        // through this dispatcher (the plugin's own copy — the host's type is a
        // different assembly across the LoadFrom boundary).
        UiThread.Initialize();
        // The host applies the saved language after building the UI and exposes the
        // live service here; capture it so the flyout labels resolve and re-render
        // on a language switch.
        LocText.Initialize(services.GetService<SenderNG.Core.Localization.LocalizationService>());
        _settings = services.GetService<SdCardSettingsStore>();
    }

    public IEnumerable<ModuleSettingBool> GetBoolSettingFields()
    {
        yield return new ModuleSettingBool(
            "Show all file types",
            () => _settings?.Load().ShowAllFiles ?? false,
            value => _settings?.Update(c => c.ShowAllFiles = value),
            key: "module.sdcard.showAll");
    }

    public object CreateViewModel(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<SdCardViewModel>();

    public object CreateView(object viewModel) =>
        new SdCardView { DataContext = viewModel };
}
