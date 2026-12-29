/*
 * UpdateCheckViewModel.cs - result of a manual update check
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
using SenderNG.Localization;
using SenderNG.Services.Updates;

namespace SenderNG.ViewModels;

public sealed class UpdateCheckViewModel : ViewModelBase, IClosableDialog
{
    private readonly Action<UpdateInfo>? _install;

    public UpdateCheckViewModel(
        UpdateCheckResult result, string currentVersion, Action<UpdateInfo>? install = null)
    {
        Result = result;
        CurrentVersion = currentVersion;
        _install = install;
        CloseCmd = new DelegateCommand(_ => CloseRequested?.Invoke(this, true));
        InstallCmd = new DelegateCommand(_ => Install(), _ => CanInstall);
    }

    public UpdateCheckResult Result { get; }
    public string CurrentVersion { get; }
    public UpdateInfo? Update => Result.Update;
    public bool HasUpdate => Result.Status == UpdateCheckStatus.UpdateAvailable;
    public bool HasError => Result.Status == UpdateCheckStatus.Failed;
    public bool HasReleasePage => HasUpdate && Update is not null;
    public bool CanInstall => HasUpdate && Update is not null && _install is not null;
    public string ReleaseUrl => Update?.ReleasePage.AbsoluteUri ?? string.Empty;

    public string Title => LocText.Resolve("update.check.title", "Check for updates");
    public string CloseText => LocText.Resolve("common.close", "Close");

    public string Headline => Result.Status switch
    {
        UpdateCheckStatus.UpdateAvailable =>
            LocText.Format("update.check.available", "Version {0} is available.", Update!.Version),
        UpdateCheckStatus.UpToDate =>
            LocText.Format("update.check.current", "SenderNG {0} is up to date.", CurrentVersion),
        _ => LocText.Resolve("update.check.failed", "Could not check for updates.")
    };

    public string Detail => Result.Status switch
    {
        UpdateCheckStatus.UpdateAvailable =>
            LocText.Format("update.check.detail", "Current version: {0}.", CurrentVersion),
        UpdateCheckStatus.Failed => Result.Error ?? string.Empty,
        _ => string.Empty
    };

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public string InstallText => LocText.Resolve("update.check.install", "Download and install");

    public DelegateCommand CloseCmd { get; }
    public DelegateCommand InstallCmd { get; }
    public event EventHandler<bool>? CloseRequested;

    private void Install()
    {
        if (!CanInstall)
            return;
        var update = Update!;
        CloseRequested?.Invoke(this, false);
        _install!(update);
    }
}
