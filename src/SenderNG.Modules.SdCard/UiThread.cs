/*
 * UiThread.cs - Avalonia dispatcher access for the SD-card module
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

using Avalonia.Threading;

namespace SenderNG.Modules.SdCard;

/// <summary>
/// Marshals callbacks to the Avalonia UI thread. The service publishes state from
/// background threads, while the view model owns bound collections; every
/// post-await mutation goes through here. The plugin's own copy of the pattern
/// (the host's <c>SenderNG.UiThread</c> is a different type across the LoadFrom
/// boundary). Headless/unit-test hosts never initialize it, so posts run inline.
/// </summary>
public static class UiThread
{
    private static Dispatcher? _uiDispatcher;

    /// <summary>Bind to the Avalonia UI dispatcher. Call once from the UI thread.</summary>
    public static void Initialize() => _uiDispatcher = Dispatcher.UIThread;

    /// <summary>Test seam: clears the captured dispatcher.</summary>
    internal static void ResetForTests() => _uiDispatcher = null;

    /// <summary>Runs <paramref name="action"/> on the UI thread, or inline when
    /// already there (or when no dispatcher was initialized).</summary>
    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = _uiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.Post(action);
    }
}
