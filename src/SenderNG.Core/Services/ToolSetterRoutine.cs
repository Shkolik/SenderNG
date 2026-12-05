/*
 * ToolSetterRoutine.cs - the post-tool-change tool-length routine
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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CNC.Core.Services;

/// <summary>
/// Where the tool-length setter is and how to touch it — a few numbers instead of a
/// raw G-code snippet, so the sender can build the routine and the operator never has
/// to type G-code into a settings box. Machine coordinates: the setter is bolted to
/// the machine, not to the work.
/// </summary>
public sealed record ToolSetterConfig
{
    /// <summary>Run the routine after every tool change (the run card says so).</summary>
    public bool Enabled { get; init; }

    /// <summary>Setter contact point, machine X.</summary>
    public double X { get; init; }

    /// <summary>Setter contact point, machine Y.</summary>
    public double Y { get; init; }

    /// <summary>Setter contact point, machine Z (the plate the tool tip touches).</summary>
    public double Z { get; init; }

    /// <summary>Safe Z to travel at above the setter, machine coordinates.</summary>
    public double ApproachZ { get; init; }

    /// <summary>Probe feed rate (mm/min).</summary>
    public double Feed { get; init; } = 50d;

    /// <summary>True when the numbers can produce a safe routine.</summary>
    public bool IsValid => Feed > 0d && ApproachZ > Z;

    /// <summary>What is wrong with the numbers, in operator terms.</summary>
    public string? Problem =>
        Feed <= 0d ? "The probe feed must be greater than zero."
        : ApproachZ <= Z ? "Approach Z must be above the setter contact Z."
        : null;
}

/// <summary>
/// Builds the post-tool-change tool-length routine. Classic grbl has no tool table, so
/// the correction is expressed as the work offset: the setter plate is a fixed object,
/// its <em>work</em> coordinate must not change when the tool does. Before probing we
/// know that coordinate (setter machine Z minus the current WCS Z offset); after the new
/// tool touches the plate we tell the controller that this point still reads what it
/// did, which moves the work zero by exactly the new tool's length difference.
/// <para>
/// Machine-coordinate moves keep the approach independent of the program's offsets; the
/// <c>G10 L20</c> line targets the coordinate system the program is actually running in.
/// Emitted as ordinary program lines and sent between the pause and the next program
/// line — never written into the loaded file, so the file stays portable.
/// </para>
/// </summary>
public static class ToolSetterRoutine
{
    /// <summary>How far below the nominal contact the probe search goes. The setter's
    /// nominal Z is the expected trip point; the margin makes a missed touch an alarm
    /// instead of a crash into the plate.</summary>
    public const double SearchDepth = 2d;

    /// <summary>The routine, one line per entry, or empty when the config is unusable.</summary>
    /// <param name="config">Where the setter is.</param>
    /// <param name="wcsIndex">The active work coordinate system as <c>G10 L20 P</c> wants it
    /// (G54 = 1 … G59 = 6) — the program may be running in any of them.</param>
    /// <param name="plateWorkZ">The setter contact plane's Z in that coordinate system,
    /// measured with the tool that was in the spindle before the change.</param>
    public static IReadOnlyList<string> Build(ToolSetterConfig config, int wcsIndex, double plateWorkZ)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsValid)
            return [];

        return
        [
            Approach(config),
            "G53 G0 X" + Num(config.X) + " Y" + Num(config.Y),
            Probe(config),
            "G10 L20 P" + wcsIndex.ToString(CultureInfo.InvariantCulture) + " Z" + Num(plateWorkZ),
            Approach(config),
        ];
    }

    /// <summary>The routine without the values that only a connected controller knows —
    /// the settings preview, where the <c>G10</c> line is still symbolic.</summary>
    public static IReadOnlyList<string> Preview(ToolSetterConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsValid)
            return [];

        return
        [
            Approach(config),
            "G53 G0 X" + Num(config.X) + " Y" + Num(config.Y),
            Probe(config),
            "G10 L20 P<current WCS> Z<setter Z - work offset>",
            Approach(config),
        ];
    }

    /// <summary>
    /// Resolves the two values only a connected controller knows: the coordinate system
    /// the program is running in (as <c>G10 L20 P</c> numbers it) and the setter plane's
    /// Z in that system. The plate is a fixed object, so its work coordinate must not
    /// change when the tool does — it is measured with the tool that is in the spindle
    /// before the change: <c>MPos = WPos + offset</c>, so <c>plateWPos = plateMPos - offsetZ</c>.
    /// </summary>
    /// <returns>False when the controller has not reported its work offsets yet — the
    /// routine must not guess, or it would set the work zero to the wrong place.</returns>
    public static bool TryWorkReference(
        WorkParameters? workParameters, ToolSetterConfig config, out int wcsIndex, out double plateWorkZ)
    {
        wcsIndex = 0;
        plateWorkZ = 0;
        if (workParameters is null || !config.IsValid)
            return false;

        var active = workParameters.ActiveCoordinateSystem;
        var system = workParameters.CoordinateSystems.FirstOrDefault(c => c.Code == active);
        if (system is null || system.Values.Length <= 2)
            return false;

        wcsIndex = active switch
        {
            "G55" => 2,
            "G56" => 3,
            "G57" => 4,
            "G58" => 5,
            "G59" => 6,
            _ => 1, // G54 and anything unknown (grbl's default)
        };

        plateWorkZ = config.Z - system.Values[2];
        return true;
    }

    private static string Approach(ToolSetterConfig config) => "G53 G0 Z" + Num(config.ApproachZ);

    private static string Probe(ToolSetterConfig config) =>
        "G38.2 Z" + Num(config.Z - SearchDepth) + " F" + Num(config.Feed);

    private static string Num(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}
