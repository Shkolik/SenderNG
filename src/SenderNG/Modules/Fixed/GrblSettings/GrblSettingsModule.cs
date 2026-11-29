/*
 * GrblSettingsModule.cs - GRBL settings module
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
using CNC.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using SenderNG.Core.Modules;

namespace SenderNG.Modules.Fixed;

public class GrblSettingsModule : IModule
{
    public string Id => "grbl-settings";
    public string Name => "GRBL Settings";
    public string Description => "View and edit controller settings ($) with a searchable, self-documented tree.";
    public int Order => 40;
    // First module claiming the menu: opened as a modal dialog from Settings.
    public PanelHint Panel => PanelHint.Menu;
    public bool IsVisibleByDefault => true;

    // A settings dialog, not a module card: never exposed as a leaf, never hideable.
    public bool CanHide => false;

    // Sized + resizable window, matching App Settings (dialog service sets CanResize).
    public (double Width, double Height)? DialogPreferredSize => SettingsDialogSize.Preferred;
    public IReadOnlyList<HotKey> HotKeys { get; } = [];

    // Transient, not singleton: OpenMenuModuleAsync asks CreateViewModel on every
    // dialog open, so a fresh ViewModel (whose constructor LoadAsync() re-reads the
    // board) must be created each time. A singleton would keep the first connection's
    // settings and show stale data after disconnect/reconnect until Load is pressed.
    public void RegisterServices(IServiceCollection services) =>
        services.AddTransient(sp => new GrblSettingsViewModel(
            sp.GetRequiredService<IGrblSettingsProvider>(),
            sp.GetRequiredService<IGrblService>(),
            sp.GetRequiredService<SenderNG.Core.Localization.LocalizationService>(),
            // Nullable: a host without the file-dialog service (headless tests) must still
            // build a view model — the backup/restore commands then act as cancelled.
            sp.GetService<IFileDialogService>()));


    public object CreateViewModel(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<GrblSettingsViewModel>();

    public object CreateView(object viewModel) =>
        new GrblSettingsView { DataContext = viewModel };
}
