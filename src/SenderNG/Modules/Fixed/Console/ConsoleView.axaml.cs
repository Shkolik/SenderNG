/*
 * ConsoleView.axaml.cs - Console view
 */

/*

Copyright (c) 2018-2022 Io Engineering (Terje Io)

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

using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SenderNG.Modules.Fixed;

namespace SenderNG.Modules.Fixed;

public partial class ConsoleView : UserControl
{
    private ScrollViewer? _scrollViewer;
    private ConsoleViewModel? _viewModel;
    private INotifyCollectionChanged? _lines;
    private bool _pinQueued;

    internal ScrollViewer? WiredScrollViewer => _scrollViewer;
    internal bool ScrollChangedHooked { get; private set; }

    public ConsoleView()
    {
        InitializeComponent();

        // The console is a virtualized list of selectable lines: only the visible
        // rows exist as controls, so the history can grow without the whole log
        // being re-laid-out on every line. The single outer ScrollViewer owns both
        // offsets — the vertical pin below must never move the horizontal one, or
        // a long line would hide the start of every line.
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Auto-scroll is a view-model preference so it can be persisted and toggled from the toolbar.</summary>
    private bool AutoScrollEnabled => _viewModel?.AutoScroll ?? true;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_lines is not null)
            _lines.CollectionChanged -= OnLinesChanged;

        _viewModel = DataContext as ConsoleViewModel;
        _lines = _viewModel?.ConsoleLines;

        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_lines is not null)
            _lines.CollectionChanged += OnLinesChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_scrollViewer is not null)
            return;

        _scrollViewer = ConsoleScroll;
        _scrollViewer.ScrollChanged += OnScrollChanged;
        ScrollChangedHooked = true;

        if (AutoScrollEnabled)
            QueuePinToEnd(); // land at the bottom when the view (re)opens
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && AutoScrollEnabled)
            QueuePinToEnd();
    }

    /// <summary>
    /// Defer the pin until the freshly appended row is measured: an immediate
    /// ScrollToEnd targets the pre-append extent, and the virtualized panel only
    /// knows the new end after its next layout pass. Coalesced — a burst of lines
    /// (or a whole replay) needs one pin, not one per line.
    /// </summary>
    private void QueuePinToEnd()
    {
        if (_pinQueued)
            return;
        _pinQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pinQueued = false;
            PinToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void PinToEnd()
    {
        if (_scrollViewer is null || !AutoScrollEnabled)
            return; // a queued pin must not yank the view after the user switched it off

        // ScrollToEnd is vertical-only, but the virtualized panel can adjust the
        // offset while realizing rows; keep the user's horizontal position.
        var horizontal = _scrollViewer.Offset.X;
        _scrollViewer.ScrollToEnd();
        if (Math.Abs(_scrollViewer.Offset.X - horizontal) > 0.5)
            _scrollViewer.Offset = new Vector(horizontal, _scrollViewer.Offset.Y);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Turning auto-scroll back on reveals the newest output immediately;
        // turning it off leaves the viewport where the user is reading.
        if ((e.PropertyName is null or nameof(ConsoleViewModel.AutoScroll)) && AutoScrollEnabled)
            QueuePinToEnd();
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!AutoScrollEnabled)
            return;

        // Content grew (a new console line was measured, or more rows were
        // realised while pinning) — follow it to the end. Offset-only changes
        // (user scrolling, PinToEnd itself) are ignored, so there is no loop.
        if (e.ExtentDelta.Y > 0)
            PinToEnd();
    }

    private async void OnCopyAllClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(_viewModel?.ConsoleText ?? string.Empty);
        }
        catch
        {
            // Clipboard unavailable — the individual lines stay selectable.
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged -= OnScrollChanged;
            ScrollChangedHooked = false;
            _scrollViewer = null;
        }
    }
}
