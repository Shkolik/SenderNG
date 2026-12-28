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
using Xunit;

namespace SenderNG.Core.Tests;

public class StatusReportParserTests
{
    [Fact]
    public void Parses_the_executing_line_number_from_Ln_field()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Run|WPos:1,2,3|Ln:42>", state));

        Assert.Equal("Run", state.Status);
        Assert.Equal(42, state.LineNumber);
    }

    [Fact]
    public void Positions_are_unknown_until_a_report_carries_one()
    {
        var state = new MachineState(3);
        Assert.False(state.PositionsKnown);

        Assert.True(StatusReportParser.Parse("<Idle|FS:0,0>", state));
        Assert.False(state.PositionsKnown);

        Assert.True(StatusReportParser.Parse("<Idle|WPos:1,2,3>", state));
        Assert.True(state.PositionsKnown);
    }

    [Theory]
    [InlineData("<Idle|WPos:1,2,3>")]
    [InlineData("<Idle|MPos:1,2,3>")]
    public void Either_position_field_marks_the_position_known(string report)
    {
        var state = new MachineState(3);

        Assert.True(StatusReportParser.Parse(report, state));
        Assert.True(state.PositionsKnown);
    }

    [Theory]
    [InlineData("<Idle|WPos:>")]
    [InlineData("<Idle|WPos:foo,bar,baz>")]
    [InlineData("<Idle|WPos:1,2>")]
    public void Malformed_or_short_position_fields_do_not_mark_positions_known(string report)
    {
        var state = new MachineState(3);

        Assert.True(StatusReportParser.Parse(report, state));
        Assert.False(state.PositionsKnown);
        Assert.All(state.Positions, p => Assert.Equal(0, p));
    }

    [Fact]
    public void Alarm_status_keeps_the_code_and_exposes_it()
    {
        var state = new MachineState(3) { IsHomed = true };
        Assert.True(StatusReportParser.Parse("<Alarm:12|MPos:0,0,0>", state));

        Assert.Equal("Alarm:12", state.Status);
        Assert.Equal(12, state.AlarmCode!.Value);
        Assert.False(state.IsHomed);
    }

    [Fact]
    public void Alarm_without_a_code_leaves_the_code_unknown()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Alarm|MPos:0,0,0>", state));

        Assert.Null(state.AlarmCode);
    }

    [Fact]
    public void Leaving_alarm_clears_the_previous_code()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Alarm:12|MPos:0,0,0>", state));
        Assert.True(StatusReportParser.Parse("<Idle|MPos:0,0,0>", state));

        Assert.Null(state.AlarmCode);
    }

    [Fact]
    public void Plain_alarm_status_keeps_the_code_from_the_one_off_message()
    {
        var state = new MachineState(3) { AlarmCode = 12, IsHomed = true };
        Assert.True(StatusReportParser.Parse("<Alarm|MPos:0,0,0>", state));

        Assert.Equal("Alarm", state.Status);
        Assert.Equal(12, state.AlarmCode!.Value);
        Assert.False(state.IsHomed);
    }

    [Fact]
    public void Raw_alarm_message_is_recognized_with_and_without_a_code()
    {
        Assert.True(StatusReportParser.TryParseAlarmMessage("ALARM:12", out var code));
        Assert.Equal(12, code);
        Assert.True(StatusReportParser.TryParseAlarmMessage("ALARM", out var bare));
        Assert.Equal(0, bare);
        Assert.False(StatusReportParser.TryParseAlarmMessage("<Alarm:12|MPos:0,0,0>", out _));
        Assert.False(StatusReportParser.TryParseAlarmMessage("ALARM:oops", out _));
    }

    [Theory]
    [InlineData("H:1", true)]
    [InlineData("H:1,7", true)]
    [InlineData("H:0", false)]
    [InlineData("H:0,3", false)]
    public void H_field_reports_the_controllers_homed_state(string field, bool expected)
    {
        var state = new MachineState(3) { IsHomed = !expected };

        Assert.True(StatusReportParser.Parse($"<Idle|MPos:0,0,0|{field}>", state));
        Assert.Equal(expected, state.IsHomed);
    }

    [Theory]
    [InlineData("H:")]
    [InlineData("H:2")]
    [InlineData("H:x")]
    public void Malformed_H_values_leave_the_homed_state_unchanged(string field)
    {
        var homed = new MachineState(3) { IsHomed = true };
        Assert.True(StatusReportParser.Parse($"<Idle|MPos:0,0,0|{field}>", homed));
        Assert.True(homed.IsHomed);

        var notHomed = new MachineState(3);
        Assert.True(StatusReportParser.Parse($"<Idle|MPos:0,0,0|{field}>", notHomed));
        Assert.False(notHomed.IsHomed);
    }

    [Fact]
    public void Reports_without_H_keep_the_senders_own_homing_memory()
    {
        var state = new MachineState(3) { IsHomed = true };
        Assert.True(StatusReportParser.Parse("<Idle|MPos:0,0,0>", state));
        Assert.True(state.IsHomed);
        Assert.True(StatusReportParser.Parse("<Idle|WPos:1,2,3>", state));
        Assert.True(state.IsHomed);
    }

    [Fact]
    public void Alarm_clears_homed_even_when_the_report_carries_H1()
    {
        var state = new MachineState(3) { IsHomed = true };
        Assert.True(StatusReportParser.Parse("<Alarm|MPos:0,0,0|H:1>", state));
        Assert.False(state.IsHomed);
    }

    [Fact]
    public void Line_number_stays_zero_when_field_is_absent()
    {
        var state = new MachineState(3);
        StatusReportParser.Parse("<Idle|WPos:0,0,0>", state);

        Assert.Equal(0, state.LineNumber);
    }

    [Fact]
    public void Ports_field_position_is_preserved()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Hold|MPos:0,0,0|WPos:1,2,3|Ln:12|FS:0,0>", state));

        Assert.Equal("Hold", state.Status);
        Assert.Equal(12, state.LineNumber);
        Assert.Equal(1, state.Positions[0]);
    }

    // grbl/grblHAL report exactly ONE position field per status report ($10 bit 0
    // picks MPos or WPos), so the two read-outs must be derived from whichever one
    // the controller sends plus WCO. Machine position is the reported field here.
    [Fact]
    public void Machine_position_report_derives_work_position_from_the_reported_offset()
    {
        var state = new MachineState(4);
        Assert.True(StatusReportParser.Parse("<Idle|MPos:10,-10,10,0|WCO:-870,-300,0,0>", state));

        Assert.Equal([10, -10, 10, 0], state.MachinePositions!);
        Assert.Equal([880, 290, 10, 0], state.Positions);
    }

    // The mirror case: a controller configured for work position never sends an
    // MPos: field, and the MPos read-out used to stay frozen on the seeded zeros.
    [Fact]
    public void Work_position_report_derives_machine_position_from_the_reported_offset()
    {
        var state = new MachineState(4);
        Assert.True(StatusReportParser.Parse("<Idle|WPos:880,290,10,0|WCO:-870,-300,0,0>", state));

        Assert.Equal([880, 290, 10, 0], state.Positions);
        Assert.Equal([10, -10, 10, 0], state.MachinePositions!);
    }

    // Offsets are reported periodically, not in every report (grblHAL's WCO
    // counter), so the last known WCO has to be carried across reports.
    [Fact]
    public void Work_position_report_reuses_the_last_known_offset()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Idle|WPos:880,0,0|WCO:-870,0,0>", state));
        Assert.True(StatusReportParser.Parse("<Jog|WPos:885,0,0>", state));

        Assert.Equal(885, state.Positions[0]);
        Assert.Equal(15, state.MachinePositions![0]);
    }

    // A controller that reports neither offset nor machine position (WCO disabled)
    // has no offset as far as the sender knows: the read-outs agree, exactly like
    // the MPos-only fallback derives work = machine.
    [Fact]
    public void Work_position_report_without_any_offset_leaves_the_readouts_equal()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Idle|WPos:12,34,56>", state));

        Assert.Equal([12, 34, 56], state.Positions);
        Assert.Equal([12, 34, 56], state.MachinePositions!);
    }

    [Fact]
    public void Sd_field_reports_the_streaming_file_and_progress()
    {
        // grblHAL's SD plugin appends |SD:<pct>,<filename> to every normal status
        // report while it streams a file from the controller's storage.
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Run|WPos:0,0,0|SD:42.3,jog.nc>", state));

        Assert.Equal("jog.nc", state.SdStreamFile);
        Assert.Equal(42.3, state.SdStreamProgress);
    }

    [Fact]
    public void Sd_file_name_may_contain_paths_and_commas_after_the_first()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Run|WPos:0,0,0|SD:5.0,sub/dir/a,b.nc>", state));

        Assert.Equal("sub/dir/a,b.nc", state.SdStreamFile);
        Assert.Equal(5.0, state.SdStreamProgress);
    }

    [Fact]
    public void Full_report_without_SD_keeps_a_running_controller_job()
    {
        // A full (0x87) status report omits the SD: streaming field even mid-job.
        // The identity must survive it, else the observer UI would flicker off.
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Run|WPos:0,0,0|SD:10.0,job.nc>", state));
        Assert.True(StatusReportParser.Parse("<Run|MPos:1,2,3|FS:500,0>", state));

        Assert.Equal("job.nc", state.SdStreamFile);
        Assert.Equal(10.0, state.SdStreamProgress);
    }

    [Fact]
    public void Sd_job_ends_when_a_report_without_the_field_arrives_outside_run_or_hold()
    {
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Run|WPos:0,0,0|SD:99.9,job.nc>", state));
        Assert.True(StatusReportParser.Parse("<Idle|WPos:0,0,0|FS:0,0>", state));

        Assert.Null(state.SdStreamFile);
        Assert.Null(state.SdStreamProgress);
    }

    [Fact]
    public void Sd_mount_state_and_pending_are_not_mistaken_for_a_streaming_file()
    {
        // Mount state (0..3) arrives on full reports; "Pending" while a rewound
        // file waits for cycle start. Neither identifies a streaming file.
        var state = new MachineState(3);
        Assert.True(StatusReportParser.Parse("<Idle|WPos:0,0,0|SD:2>", state));
        Assert.Null(state.SdStreamFile);

        Assert.True(StatusReportParser.Parse("<Idle|WPos:0,0,0|SD:Pending>", state));
        Assert.Null(state.SdStreamFile);
        Assert.Null(state.SdStreamProgress);
    }

    [Fact]
    public void Mpg_mode_is_sticky_until_an_explicit_release()
    {
        var state = new MachineState(3);
        Assert.False(state.IsMpgActive);

        Assert.True(StatusReportParser.Parse("<Idle|WPos:1,2,3|MPG:1|FS:0,0>", state));
        Assert.True(state.IsMpgActive);
        Assert.Equal(1, state.Positions[0]);

        // MPG: is optional in ordinary status reports. Their absence must not unlock.
        Assert.True(StatusReportParser.Parse("<Idle|MPos:2,3,4|FS:0,0>", state));
        Assert.True(state.IsMpgActive);
        Assert.Equal(2, state.MachinePositions![0]);

        Assert.True(StatusReportParser.Parse("<Idle|WPos:5,6,7|MPG:0>", state));
        Assert.False(state.IsMpgActive);
        Assert.Equal(5, state.Positions[0]);

        Assert.True(StatusReportParser.Parse("<Idle|WPos:8,9,10>", state));
        Assert.False(state.IsMpgActive);
    }

    [Theory]
    [InlineData("MPG:")]
    [InlineData("MPG:2")]
    [InlineData("MPG:true")]
    public void Malformed_mpg_values_leave_the_last_valid_state_unchanged(string field)
    {
        var active = new MachineState(3) { IsMpgActive = true };
        Assert.True(StatusReportParser.Parse($"<Idle|WPos:0,0,0|{field}>", active));
        Assert.True(active.IsMpgActive);

        var released = new MachineState(3);
        Assert.True(StatusReportParser.Parse($"<Idle|WPos:0,0,0|{field}>", released));
        Assert.False(released.IsMpgActive);
    }

    [Theory]
    [InlineData("MPG:01", true)]
    [InlineData("MPG:+1", true)]
    [InlineData("MPG:00", false)]
    [InlineData("MPG:-0", false)]
    public void Numeric_mpg_values_are_parsed_normally(string field, bool expected)
    {
        var state = new MachineState(3) { IsMpgActive = !expected };

        Assert.True(StatusReportParser.Parse($"<Idle|WPos:0,0,0|{field}>", state));
        Assert.Equal(expected, state.IsMpgActive);
    }

    [Theory]
    [InlineData("[PRB:1.5,2,3:01]", true)]
    [InlineData("[PRB:1.5,2,3:+1]", true)]
    [InlineData("[PRB:1.5,2,3:0]", false)]
    [InlineData("[PRB:1.5,2,3:-0]", false)]
    [InlineData("[PRB:1.5,2,3:2]", false)]
    [InlineData("[PRB:1.5,2,3:true]", false)]
    public void Numeric_probe_result_uses_one_for_success(string report, bool expected)
    {
        var state = new MachineState(3);

        Assert.True(StatusReportParser.Parse(report, state));
        Assert.Equal(1.5, state.ProbePosition![0]);
        Assert.Equal(expected, state.ProbeSuccess);
    }
}
