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

using CNC.Core;
using CNC.Core.Abstractions;
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Modules;

namespace SenderNG.Modules.Plugins;

/// <summary>
/// Settings-menu module hosting the stepper calibration wizard. The distance field
/// lives in App Settings (profile scope); the wizard opens as a dialog from the menu.
/// </summary>
public class StepperCalibrationModule : IModule, IModuleSettingsProvider, ILocalizedModule
{
    private SettingsService? _settingsService;

    public string Id => "stepper-calibration";
    public string Name => "Stepper calibration";
    public string Description => "Measure and correct each axis's steps/mm and backlash.";
    public int Order => 39;
    public PanelHint Panel => PanelHint.Menu;
    public bool IsVisibleByDefault => true;
    public bool CanHide => true;
    public IReadOnlyList<HotKey> HotKeys { get; } = [];

    public IReadOnlyDictionary<string, string> LocalizationKeys { get; } =
        new Dictionary<string, string>
        {
            ["module.stepper-calibration.name"] = "Stepper calibration",
            ["module.stepper-calibration.distance"] = "Distance",
            ["module.stepper-calibration.feedRate"] = "Feed rate",
            ["module.stepper-calibration.axis"] = "Axis",
            ["module.stepper-calibration.measured"] = "Measured distance",
            ["module.stepper-calibration.backlash"] = "Measured backlash",
            ["module.stepper-calibration.currentSteps"] = "Current steps",
            ["module.stepper-calibration.currentBacklash"] = "Current backlash",
            ["module.stepper-calibration.newSteps"] = "New steps",
            ["module.stepper-calibration.next"] = "Next",
            ["module.stepper-calibration.back"] = "Back",
            ["module.stepper-calibration.save"] = "Save",
            ["module.stepper-calibration.stop"] = "Stop",
            ["module.stepper-calibration.newCalibration"] = "New calibration",
            ["module.stepper-calibration.instructions"] = "New calibration. Select axis and enter how far it should move.",
            ["module.stepper-calibration.invalidFeedRate"] = "Enter a feed rate greater than 0.",
            ["module.stepper-calibration.readyToSave"] = "Calibration ready. Press Save to write the new steps/mm to the controller.",
        };

    public void RegisterServices(IServiceCollection services) =>
        services.AddTransient(sp => new StepperCalibrationViewModel(
            sp.GetRequiredService<IGrblService>(),
            sp.GetRequiredService<IGrblSettingsProvider>(),
            sp.GetRequiredService<GrblInfoState>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<SenderNG.Core.Localization.LocalizationService>()));

    public IEnumerable<ModuleSettingField> GetSettingFields()
    {
        yield return new ModuleSettingField(
            "Distance",
            () => _settingsService is null
                ? StepperCalibrationSettings.DefaultDistance
                : StepperCalibrationSettingsStore.Load(_settingsService.Load()).Distance,
            value =>
            {
                if (!double.IsFinite(value) || value == 0)
                    return;
                UpdateStored(settings => settings.Distance = value);
            },
            key: "module.stepper-calibration.distance",
            unitKey: "common.mm",
            unit: "mm");

        yield return new ModuleSettingField(
            "Feed rate",
            () => _settingsService is null
                ? StepperCalibrationSettings.DefaultFeedRate
                : StepperCalibrationSettingsStore.Load(_settingsService.Load()).FeedRate,
            value =>
            {
                if (!double.IsFinite(value) || value <= 0)
                    return;
                UpdateStored(settings => settings.FeedRate = value);
            },
            key: "module.stepper-calibration.feedRate",
            unitKey: "common.mmMin",
            unit: "mm/min");
    }

    // Load-modify-save so editing one field never resets the other to its default.
    private void UpdateStored(Action<StepperCalibrationSettings> update)
    {
        if (_settingsService is not { } service)
            return;
        try
        {
            var profile = service.Load();
            var settings = StepperCalibrationSettingsStore.Load(profile);
            update(settings);
            StepperCalibrationSettingsStore.Save(profile, settings);
            service.Save(profile);
        }
        catch
        {
            // Best-effort persistence; the field value still applies for the session.
        }
    }

    public void AttachServices(IServiceProvider services) =>
        _settingsService = services.GetService<SettingsService>();

    public object CreateViewModel(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<StepperCalibrationViewModel>();

    public object CreateView(object viewModel) =>
        new StepperCalibrationView { DataContext = viewModel };
}
