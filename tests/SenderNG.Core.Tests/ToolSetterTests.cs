/*
 * ToolSetterTests.cs - the post-tool-change tool-length routine and its injection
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
using Xunit;

namespace SenderNG.Core.Tests;

/// <summary>
/// The post-tool-change routine: numbers in, program lines out, sent between the pause
/// and the next program line. The correction is expressed as the work offset, because
/// classic grbl has no tool table: the setter plate is fixed, so its work coordinate must
/// not change when the tool does. Never written into the file.
/// </summary>
public class ToolSetterTests
{
    private static ToolSetterConfig Config(double z = -10, double approach = 5) => new()
    {
        Enabled = true,
        X = 120,
        Y = 45.5,
        Z = z,
        ApproachZ = approach,
        Feed = 50,
    };

    [Fact]
    public void Routine_reaches_the_setter_and_keeps_its_work_coordinate()
    {
        var lines = ToolSetterRoutine.Build(Config(), 1, 0);

        Assert.Equal(new[]
        {
            "G53 G0 Z5",
            "G53 G0 X120 Y45.5",
            "G38.2 Z-12 F50",
            "G10 L20 P1 Z0",
            "G53 G0 Z5",
        }, lines);
    }

    [Fact]
    public void Work_reference_uses_the_active_system_and_the_plate_minus_offset()
    {
        // MPos = WPos + offset: plate at machine -90, G55 Z offset -100 -> the plate reads
        // 10 in G55, and the routine must target P2, not P1.
        var work = WorkParameters.CreateDefault(3, 0);
        work.ActiveCoordinateSystem = "G55";
        work.CoordinateSystems.First(c => c.Code == "G55").Values[2] = -100;

        Assert.True(ToolSetterRoutine.TryWorkReference(work, Config(z: -90), out var wcs, out var plateWork));
        Assert.Equal(2, wcs);
        Assert.Equal(10, plateWork);

        var lines = ToolSetterRoutine.Build(Config(z: -90), wcs, plateWork);
        Assert.Contains("G10 L20 P2 Z10", lines);
    }

    [Fact]
    public void No_reported_offsets_means_no_routine()
    {
        Assert.False(ToolSetterRoutine.TryWorkReference(null, Config(), out _, out _));
    }

    [Fact]
    public void Approach_must_be_above_the_setter()
    {
        var invalid = Config(z: 10, approach: 5);

        Assert.False(invalid.IsValid);
        Assert.NotNull(invalid.Problem);
        Assert.Empty(ToolSetterRoutine.Build(invalid, 1, 0));
    }

    [Fact]
    public void Feed_must_be_positive()
    {
        var invalid = Config() with { Feed = 0 };

        Assert.False(invalid.IsValid);
        Assert.Empty(ToolSetterRoutine.Build(invalid, 1, 0));
    }

    [Fact]
    public async Task Routine_is_sent_between_the_pause_and_the_next_program_line()
    {
        var svc = new ScriptedGrblService();
        var program = GCodeProgram.Parse("T1\nM0\nG0 X1\n");
        var pause = Assert.Single(program.ToolChanges).Sequence;
        var routine = ToolSetterRoutine.Build(Config(), 1, 0);

        var session = new GCodeProgramStreamer(svc).Start(program, null,
            sequence => sequence == pause ? routine : []);
        var result = await session.Completion;

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[]
        {
            "T1", "M0", "G53 G0 Z5", "G53 G0 X120 Y45.5", "G38.2 Z-12 F50",
            "G10 L20 P1 Z0", "G53 G0 Z5", "G0 X1",
        }, svc.Sent);
    }

    [Fact]
    public async Task A_rejected_routine_line_fails_the_run_with_that_line()
    {
        var svc = new ScriptedGrblService();
        svc.Reply("ok");   // T1
        svc.Reply("ok");   // M0 (returns after the resume)
        svc.Reply("error:20");

        var program = GCodeProgram.Parse("T1\nM0\nG0 X1\n");
        var pause = Assert.Single(program.ToolChanges).Sequence;
        var routine = ToolSetterRoutine.Build(Config(), 1, 0);

        var session = new GCodeProgramStreamer(svc).Start(program, null,
            sequence => sequence == pause ? routine : []);
        var result = await session.Completion;

        Assert.Equal(ProgramRunOutcome.Failed, result.Outcome);
        Assert.Equal("G53 G0 Z5", result.FailedEntry?.Text);
    }
}
