/*
 * UpdateApplyCommand.cs - command-line entry for the staged update helper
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

using System.Globalization;
using System.Text;

namespace SenderNG.Services.Updates;

internal static class UpdateApplyCommand
{
    public static bool IsApply(string[] args) =>
        args.Length > 0 && args[0] == "--apply-update";

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        string? plan = null;
        var waitPid = 0;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--apply-update":
                    if (i + 1 >= args.Length)
                        return 1;
                    plan = args[++i];
                    break;
                case "--wait-pid":
                    if (i + 1 >= args.Length ||
                        !int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out waitPid))
                        return 1;
                    break;
                default:
                    return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(plan) || !File.Exists(plan))
            return 1;
        var result = await UpdateApplyEngine.RunAsync(plan, waitPid, ct);
        new UpdateLog().Write($"Update apply from '{plan}': {(result.Success ? "succeeded" : "failed")} - {result.Message}");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(plan))!, "update-result.txt"),
                result.Message,
                new UTF8Encoding(false),
                ct);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return result.Success ? 0 : 1;
    }
}
