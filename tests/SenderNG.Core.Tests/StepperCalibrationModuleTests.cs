/*
 * StepperCalibrationModuleTests.cs - profile settings exposed for stepper calibration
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
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Modules;
using SenderNG.Modules.Plugins;

namespace SenderNG.Core.Tests;

public class StepperCalibrationModuleTests
{
    private static (StepperCalibrationModule Module, SettingsService Settings) Create()
    {
        var settings = new SettingsService(
            Path.Combine(Path.GetTempPath(), $"stepper-module-{Guid.NewGuid():N}"));
        var module = new StepperCalibrationModule();
        module.AttachServices(new ServiceCollection().AddSingleton(settings).BuildServiceProvider());
        return (module, settings);
    }

    [Fact]
    public void Exposes_distance_and_feed_rate_with_units_and_localization_keys()
    {
        var (module, _) = Create();
        var fields = module.GetSettingFields().ToList();

        var distance = fields.Single(f => f.Key == "module.stepper-calibration.distance");
        Assert.Equal("Distance", distance.Label);
        Assert.Equal("common.mm", distance.UnitKey);
        Assert.Equal("mm", distance.Unit);
        Assert.Equal(100d, distance.Get());

        var feedRate = fields.Single(f => f.Key == "module.stepper-calibration.feedRate");
        Assert.Equal("Feed rate", feedRate.Label);
        Assert.Equal("common.mmMin", feedRate.UnitKey);
        Assert.Equal("mm/min", feedRate.Unit);
        Assert.Equal(500d, feedRate.Get());

        Assert.Contains("module.stepper-calibration.feedRate", module.LocalizationKeys.Keys);
        Assert.Contains("module.stepper-calibration.invalidFeedRate", module.LocalizationKeys.Keys);
    }

    [Fact]
    public void Editing_one_field_preserves_the_other()
    {
        var (module, settings) = Create();
        var distance = module.GetSettingFields()
            .Single(f => f.Key == "module.stepper-calibration.distance");
        var feedRate = module.GetSettingFields()
            .Single(f => f.Key == "module.stepper-calibration.feedRate");

        distance.Set(40);
        feedRate.Set(800);
        var stored = StepperCalibrationSettingsStore.Load(settings.Load());
        Assert.Equal(40d, stored.Distance);
        Assert.Equal(800d, stored.FeedRate);
        Assert.Equal(40d, distance.Get());
        Assert.Equal(800d, feedRate.Get());

        // Editing the distance again must not reset the feed rate to its default.
        distance.Set(-25);
        stored = StepperCalibrationSettingsStore.Load(settings.Load());
        Assert.Equal(-25d, stored.Distance);
        Assert.Equal(800d, stored.FeedRate);
    }

    [Fact]
    public void Non_positive_feed_rate_and_zero_distance_are_ignored()
    {
        var (module, settings) = Create();
        var distance = module.GetSettingFields()
            .Single(f => f.Key == "module.stepper-calibration.distance");
        var feedRate = module.GetSettingFields()
            .Single(f => f.Key == "module.stepper-calibration.feedRate");

        distance.Set(40);
        feedRate.Set(800);
        feedRate.Set(0);
        feedRate.Set(-5);
        distance.Set(0);

        var stored = StepperCalibrationSettingsStore.Load(settings.Load());
        Assert.Equal(40d, stored.Distance);
        Assert.Equal(800d, stored.FeedRate);
    }
}
