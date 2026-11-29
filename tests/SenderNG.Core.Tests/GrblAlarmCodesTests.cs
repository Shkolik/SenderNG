/*
 * GrblAlarmCodesTests.cs - alarm-code descriptions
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

namespace SenderNG.Core.Tests;

public class GrblAlarmCodesTests
{
    [Theory]
    [InlineData(1, "Hard limit")]
    [InlineData(2, "Soft limit")]
    [InlineData(9, "search distances")]
    [InlineData(12, "Limit switch engaged")]
    [InlineData(15, "auto squared")]
    [InlineData(22, "Buffer overflow")]
    public void GrblHAL_alarm_codes_have_human_readable_descriptions(int code, string expected)
    {
        Assert.Contains(expected, GrblAlarmCodes.Describe(code, grblHal: true)!);
    }

    [Fact]
    public void Code_10_and_11_follow_the_firmware_family()
    {
        Assert.Equal("EStop asserted. Clear and reset.",
            GrblAlarmCodes.Describe(10, grblHal: true));
        Assert.Equal("Homing fail. Max travel is shorter than the pull off travel.",
            GrblAlarmCodes.Describe(10, grblHal: false));
        Assert.Equal("Homing required. Execute homing command ($H) to continue.",
            GrblAlarmCodes.Describe(11, grblHal: true));
        Assert.Equal("Serial RX buffer overflow.",
            GrblAlarmCodes.Describe(11, grblHal: false));
    }

    [Fact]
    public void Unknown_code_has_no_description()
    {
        Assert.Null(GrblAlarmCodes.Describe(200, grblHal: true));
        Assert.Null(GrblAlarmCodes.Describe(12, grblHal: false)); // grblHAL-only code
    }

    [Fact]
    public void Decorate_appends_the_description_only_for_known_alarm_lines()
    {
        Assert.Equal(
            "ALARM:12 - Limit switch engaged. Clear before continuing.",
            GrblAlarmCodes.Decorate("ALARM:12"));
        Assert.Equal("ALARM:200", GrblAlarmCodes.Decorate("ALARM:200"));
        Assert.Equal("<Alarm:12|MPos:0,0,0>", GrblAlarmCodes.Decorate("<Alarm:12|MPos:0,0,0>"));
    }
}
