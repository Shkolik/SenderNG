/*
 * IProgramHost.cs - host-side program loading for modules that produce g-code in memory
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

namespace CNC.Core.Abstractions;

/// <summary>
/// Host-side program loading for modules that produce g-code in memory (the SD
/// module's "download to run"): the text goes through the SAME gate as
/// File → Open — parse, validation errors, the tool-change question, limits — so
/// a module can never inject a program the app would have refused from disk.
/// Loading does not start the run; the operator presses Start. Implemented by the
/// shell and registered in DI; plugins resolve this interface, never the app's
/// view-model type.
/// </summary>
public interface IProgramHost
{
    /// <summary>
    /// Loads <paramref name="text"/> as the current program. <paramref name="displayName"/>
    /// is what the title and the status messages show (e.g. the storage file name).
    /// Returns false when the text failed validation, the operator cancelled the
    /// tool-change question, or loading failed — the previous program is kept.
    /// </summary>
    Task<bool> LoadTextAsync(string text, string displayName, CancellationToken cancellationToken = default);
}
