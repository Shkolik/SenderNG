/*
 * IMacroCatalog.cs - read-only view of the Macro module's macros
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

namespace SenderNG.Core.Modules;

/// <summary>
/// One runnable macro from the Macro module. <see cref="Lines"/> is the macro's
/// code split into non-empty, trimmed lines (what the macro runner would send).
/// </summary>
public sealed record MacroDefinition(string Name, IReadOnlyList<string> Lines);

/// <summary>
/// Optional cross-module contract exposed by the Macro module. Consumers (e.g.
/// probing's pre/post macro selectors) resolve it from DI and fall back to
/// "no macros" when it is absent — so a build without the Macro module keeps
/// working and no feature silently depends on it.
/// </summary>
public interface IMacroCatalog
{
    /// <summary>True when the Macro module is present, visible in the active profile, and has at least one runnable macro.</summary>
    bool IsAvailable { get; }

    /// <summary>Runnable macros in the operator's list order.</summary>
    IReadOnlyList<MacroDefinition> Macros { get; }

    /// <summary>Raised when the macro list, a macro's code/name, or the module's visibility changes.</summary>
    event EventHandler? Changed;
}
