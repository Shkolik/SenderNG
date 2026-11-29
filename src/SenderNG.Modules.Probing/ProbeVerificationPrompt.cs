/*
 * ProbeVerificationPrompt.cs - mandatory probe-connected preflight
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

using CNC.Core.Abstractions;

namespace SenderNG.Modules.Plugins;

/// <summary>Outcome of the "assert the probe to verify the connection" step.</summary>
public enum ProbeVerifyResult
{
    /// <summary>The operator closed/cancelled the dialog: do not start.</summary>
    Cancelled,

    /// <summary>The controller reported the probe signal while the dialog was open.</summary>
    Verified,

    /// <summary>The operator chose to start without verification.</summary>
    ContinueWithoutVerification,
}

/// <summary>
/// UI seam for the probe-connected preflight. The view model only needs the
/// outcome, so tests can drive it without an Avalonia dialog.
/// </summary>
public interface IProbeVerificationPrompt
{
    Task<ProbeVerifyResult> VerifyAsync();
}

/// <summary>
/// App-backed prompt: registers the verification dialog's view with the shared
/// <see cref="IViewFactory"/> and hosts it through <see cref="IDialogService"/>.
/// Registration is idempotent, matching the plugin dialog convention.
/// </summary>
public sealed class ProbeVerificationPrompt : IProbeVerificationPrompt
{
    private readonly IGrblService _grbl;
    private readonly IDialogService _dialogs;
    private readonly IViewFactory _views;

    public ProbeVerificationPrompt(IGrblService grbl, IDialogService dialogs, IViewFactory views)
    {
        _grbl = grbl;
        _dialogs = dialogs;
        _views = views;
    }

    public async Task<ProbeVerifyResult> VerifyAsync()
    {
        _views.Register<ProbeVerifyViewModel, ProbeVerifyView>();
        var vm = new ProbeVerifyViewModel(_grbl);
        try
        {
            await _dialogs.ShowDialogAsync(vm.Title, vm);
            return vm.Result;
        }
        finally
        {
            vm.Dispose();
        }
    }
}
