/*
 * GrblAlarmCodes.cs - human-readable grbl/grblHAL alarm descriptions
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

namespace CNC.Core.Services;

using System.Text.RegularExpressions;

/// <summary>
/// Dictionary of grbl/grblHAL alarm codes with the controller's own explanation
/// text. Codes 1–9 are shared with classic grbl; grblHAL extends the table and
/// reassigns 10/11, so <see cref="Describe(int, bool)"/> takes the firmware family.
/// </summary>
public static class GrblAlarmCodes
{
    private static readonly Dictionary<int, string> GrblHalDescriptions = new()
    {
        [1] = "Hard limit has been triggered. Machine position is likely lost due to sudden halt. Re-homing is highly recommended.",
        [2] = "Soft limit alarm. G-code motion target exceeds machine travel. Machine position retained. Alarm may be safely unlocked.",
        [3] = "Reset/E-stop while in motion. Machine position is likely lost due to sudden halt. Re-homing is highly recommended.",
        [4] = "Probe fail. Probe is not in the expected initial state before starting probe cycle when G38.2 and G38.3 is not triggered and G38.4 and G38.5 is triggered.",
        [5] = "Probe fail. Probe did not contact the workpiece within the programmed travel for G38.2 and G38.4.",
        [6] = "Homing fail. The active homing cycle was reset.",
        [7] = "Homing fail. Safety door was opened during homing cycle.",
        [8] = "Homing fail. Pull off travel failed to clear limit switch. Try increasing pull-off setting or check wiring.",
        [9] = "Homing fail. Could not find limit switch within search distances. Try increasing max travel, decreasing pull-off distance, or check wiring.",
        [10] = "EStop asserted. Clear and reset.",
        [11] = "Homing required. Execute homing command ($H) to continue.",
        [12] = "Limit switch engaged. Clear before continuing.",
        [13] = "Probe protection triggered. Clear before continuing.",
        [14] = "Spindle at speed timeout. Clear before continuing.",
        [15] = "Homing fail. Could not find second limit switch for auto squared axis within search distances. Try increasing max travel, decreasing pull-off distance, or check wiring.",
        [16] = "Power on selftest (POS) failed.",
        [17] = "Motor fault.",
        [18] = "Homing fail. Bad configuration.",
        [19] = "Modbus exception. Timeout or message error.",
        [20] = "I/O expander communication failed.",
        [21] = "Non Volatile Storage (EEPROM) failure.",
        [22] = "Buffer overflow.",
    };

    private static readonly Dictionary<int, string> LegacyDescriptions = CreateLegacyDescriptions();

    private static Dictionary<int, string> CreateLegacyDescriptions()
    {
        var legacy = new Dictionary<int, string>();
        for (var code = 1; code <= 9; code++)
            legacy[code] = GrblHalDescriptions[code];
        legacy[10] = "Homing fail. Max travel is shorter than the pull off travel.";
        legacy[11] = "Serial RX buffer overflow.";
        return legacy;
    }

    /// <summary>Matches the raw <c>ALARM:NN</c> message line.</summary>
    public static readonly Regex AlarmReply = new("^ALARM:([0-9]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Controller explanation for an alarm code, or null when unknown.</summary>
    public static string? Describe(int code, bool grblHal = true) =>
        (grblHal ? GrblHalDescriptions : LegacyDescriptions).TryGetValue(code, out var text)
            ? text
            : null;

    /// <summary>
    /// Render a raw <c>ALARM:NN</c> console line with its explanation appended,
    /// e.g. <c>ALARM:12 - Limit switch engaged. Clear before continuing.</c>.
    /// Unknown codes and non-alarm lines pass through unchanged.
    /// </summary>
    public static string Decorate(string line, bool grblHal = true)
    {
        var match = AlarmReply.Match(line);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var code))
            return line;

        var description = Describe(code, grblHal);
        return description is null ? line : $"{line} - {description}";
    }
}
