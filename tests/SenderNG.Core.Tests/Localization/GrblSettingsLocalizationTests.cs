/*
 * GrblSettingsLocalizationTests.cs - localized grbl group and setting names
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

using SenderNG.Core.Localization;
using SenderNG.Core.Settings;
using Xunit;

namespace SenderNG.Core.Tests;

public class GrblSettingsLocalizationTests
{
    private static LocalizationService Russian() =>
        LocalizationService.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "Locale"), "ru");

    [Theory]
    [InlineData(10, "Manual control", "Ручное управление")]
    [InlineData(15, "Networking", "Сеть")]
    [InlineData(19, "Aux ports", "Вспомогательные порты")]
    [InlineData(36, "Stepper", "Шаговые двигатели")]
    [InlineData(43, "MPG/Pendant", "MPG/Пульт")]
    [InlineData(44, "Axis", "Оси")]
    [InlineData(45, "X-axis", "Ось X")]
    [InlineData(48, "A-axis", "Ось A")]
    [InlineData(49, "B-axis", "Ось B")]
    public void Current_controller_groups_are_localized(int id, string english, string russian)
    {
        var group = new GrblSettingGroup { Id = id, ParentId = 0, Name = english };
        Russian().ApplyGroupStrings(group);
        Assert.Equal(russian, group.Name);
    }

    [Theory]
    [InlineData(18, "Aux ports", "Вспомогательные порты")]
    [InlineData(35, "Stepper", "Шаговые двигатели")]
    [InlineData(42, "Axis", "Оси")]
    [InlineData(43, "X-axis", "Ось X")]
    [InlineData(44, "Y-axis", "Ось Y")]
    public void Legacy_group_ids_are_localized_by_english_name(int id, string english, string russian)
    {
        var group = new GrblSettingGroup { Id = id, ParentId = 0, Name = english };
        Russian().ApplyGroupStrings(group);
        Assert.Equal(russian, group.Name);
    }

    [Theory]
    [InlineData(70, "Network Services", "Сетевые сервисы")]
    [InlineData(290, "X-axis homing switch pull-off distance", "Расстояние отхода концевика оси X")]
    [InlineData(104, "B-axis travel resolution", "Разрешение по оси B")]
    [InlineData(134, "B-axis maximum travel", "Максимальный ход по оси B")]
    [InlineData(300, "Hostname", "Имя хоста")]
    [InlineData(305, "Telnet port", "Порт Telnet")]
    [InlineData(372, "Invert I/O Port outputs", "Инверсия выходов I/O")]
    [InlineData(703, "MPG autoreport interval", "Интервал автоотчёта MPG")]
    public void Settings_added_for_the_networking_axis_and_mpg_groups_are_localized(
        int id, string english, string russian)
    {
        var setting = new GrblSetting { Id = id, EnglishName = english, Name = english };
        Russian().ApplySettingStrings(setting);
        Assert.Equal(russian, setting.Name);
    }
}
