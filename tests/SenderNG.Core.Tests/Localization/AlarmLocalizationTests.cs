/*
 * AlarmLocalizationTests.cs - localized alarm-code text resolution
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

using Xunit;

namespace SenderNG.Core.Tests;

[Collection("LocalizationState")]
public class AlarmLocalizationTests
{
    [Fact]
    public void English_alarm_keys_match_the_builtin_table()
    {
        var locale = TestLocalization.Locale;
        locale.SetLocale("en");
        for (var code = 1; code <= 22; code++)
            Assert.Equal(CNC.Core.Services.GrblAlarmCodes.Describe(code), locale.TAlarm(code));
    }

    [Fact]
    public void Russian_alarm_keys_are_used_and_legacy_falls_back_to_english()
    {
        var locale = TestLocalization.Locale;
        locale.SetLocale("ru");
        try
        {
            Assert.StartsWith("Сработал", locale.TAlarm(1));
            Assert.Contains("Сработал", locale.DecorateAlarm("ALARM:1"));

            // grblHAL and classic disagree on 10; the localized table is the
            // grblHAL meaning, so classic must fall back to the English legacy text.
            Assert.Equal("Homing fail. Max travel is shorter than the pull off travel.",
                locale.TAlarm(10, grblHal: false));
        }
        finally
        {
            locale.SetLocale("en");
        }
    }
}
