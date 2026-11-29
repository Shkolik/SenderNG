/*
 * ProbeVerifyViewModel.cs - "assert probe to verify" dialog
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
using SenderNG.Core.Commands;
using SenderNG.Modules.Probing.Localization;
using Signals = CNC.Core.Signals;

namespace SenderNG.Modules.Plugins;

/// <summary>
/// Modal prompt shown when the profile asks for manual probe verification. It
/// closes itself with <see cref="ProbeVerifyResult.Verified"/> as soon as the
/// controller reports the probe signal; the operator can also continue without
/// verification or cancel the run. Closing the window (X/Esc) cancels.
/// </summary>
public sealed class ProbeVerifyViewModel : IClosableDialog, IDisposable
{
    private readonly IDisposable _subscription;
    private bool _closed;

    public ProbeVerifyViewModel(IGrblService grbl)
    {
        Message = LocText.Resolve(
            "module.probing.probeVerifyMessage",
            "Assert the probe to verify the connection.");
        CancelCommand = new DelegateCommand(_ => Close(ProbeVerifyResult.Cancelled));
        ContinueCommand = new DelegateCommand(_ => Close(ProbeVerifyResult.ContinueWithoutVerification));

        _subscription = grbl.State.Subscribe(state =>
        {
            if ((state.Signals & Signals.Probe) != 0)
                UiThread.Post(() => Close(ProbeVerifyResult.Verified));
        });
    }

    public string Title => LocText.Resolve("module.probing.probeVerifyTitle", "Probe verification");

    public string Message { get; }

    public ProbeVerifyResult Result { get; private set; } = ProbeVerifyResult.Cancelled;

    public DelegateCommand CancelCommand { get; }

    public DelegateCommand ContinueCommand { get; }

    public event EventHandler<bool>? CloseRequested;

    private void Close(ProbeVerifyResult result)
    {
        if (_closed)
            return;
        _closed = true;
        Result = result;
        _subscription.Dispose();
        CloseRequested?.Invoke(this, result != ProbeVerifyResult.Cancelled);
    }

    public void Dispose() => _subscription.Dispose();
}
