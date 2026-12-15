/*
 * SdCardView.axaml.cs - code-behind for the SD-card flyout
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

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using SenderNG.Modules.SdCard.Core;
using SenderNG.Modules.SdCard.ViewModels;

namespace SenderNG.Modules.SdCard;

public partial class SdCardView : UserControl
{
    private SdCardViewModel? _vm;

    public SdCardView()
    {
        InitializeComponent();
        // The host swaps the drawer's content on open/close, so attachment happens
        // once per open: re-read the labels (the app applies the saved language after
        // the UI is built) and refresh the browser so a card changed elsewhere shows.
        AttachedToVisualTree += (_, _) => OnOpened();
        DataContextChanged += (_, _) => OnOpened();
        DetachedFromVisualTree += (_, _) => Detach();
    }

    private void OnOpened()
    {
        if (DataContext is not SdCardViewModel vm)
            return;
        Attach(vm);
        vm.RefreshLocalization();
        // Quiet: opening the drawer should not flash the busy panel for a listing
        // that usually takes well under a second.
        if (vm.RefreshCommand.CanExecute(null))
            _ = vm.RefreshAsync(quiet: true);
    }

    private void Attach(SdCardViewModel vm)
    {
        if (ReferenceEquals(_vm, vm))
            return;
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = vm;
        vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void Detach()
    {
        if (_vm is null)
            return;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = null;
    }

    /// <summary>The inline entry takes focus as it opens, so the operator can just type.</summary>
    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SdCardViewModel.IsNewFolderVisible) && _vm is { IsNewFolderVisible: true })
            Dispatcher.UIThread.Post(() => NewFolderEntry.Focus(), DispatcherPriority.Input);
    }

    /// <summary>Enter creates the folder (the inline entry's default action), Escape cancels.</summary>
    private void OnNewFolderKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not SdCardViewModel vm)
            return;
        if (e.Key == Key.Enter && vm.ConfirmNewFolderCommand.CanExecute(null))
        {
            vm.ConfirmNewFolderCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.CancelNewFolderCommand.CanExecute(null))
        {
            vm.CancelNewFolderCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>A double-click opens a folder (or "..") and, for a file, downloads it
    /// into the Program tab (the operator still presses Start — the sender owns the cycle).</summary>
    private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not SdCardViewModel vm)
            return;

        // Only a row: a double-click on blank list space must not act on whatever
        // happened to be selected before.
        var entry = (e.Source as Control)?.DataContext as SdCardEntry;
        if (entry is null)
            return;
        if (entry is { IsDirectory: true })
        {
            _ = vm.NavigateAsync(entry);
            return;
        }
        if (vm.DownloadToRunCommand.CanExecute(null))
            vm.DownloadToRunCommand.Execute(null);
    }
}
