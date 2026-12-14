/*
 * SdCardViewModel.cs - the SD-card flyout's state and commands
 */

/*

Copyright (c) 2019-2026 Io Engineering (Terje Io)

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

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using CNC.Core.Abstractions;
using SenderNG.Core.Commands;
using SenderNG.Core.Localization;
using SenderNG.Modules.SdCard.Core;
using SenderNG.Modules.SdCard.Localization;
using SenderNG.Modules.SdCard.Settings;

namespace SenderNG.Modules.SdCard.ViewModels;

/// <summary>
/// The SD-card flyout: browse the controller's storage, download a file, load one
/// into the Program tab ("download to run") and delete files. It never starts a
/// controller-side run — with the sender connected, the sender owns the cycle —
/// and every operation is refused unless the controller is idle and no
/// controller-driven job is streaming.
/// </summary>
public sealed class SdCardViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IGrblService _grbl;
    private readonly SdCardClient _client;
    private readonly SdCardSettingsStore _settings;
    private readonly IFileDialogService? _fileDialogs;
    private readonly IDisposable? _stateSubscription;
    private readonly LocalizationService? _localization;
    private readonly EventHandler _connectionHandler;
    private readonly EventHandler _capabilitiesHandler;
    private readonly EventHandler _localeHandler;

    private bool _busy;
    // Serializes every operation (quiet refreshes included); _busy only drives the
    // visual busy panel and is never set by a quiet refresh.
    private bool _operationInFlight;
    private bool _pendingQuietRefresh;
    private bool _showAllFiles;
    private bool _hierarchicalListing = true;
    private string _stateText = string.Empty;
    private string _pathText = "/";
    private string? _freeSpaceAmount;
    private string _busyText = string.Empty;
    private double _progressValue;
    private bool _progressIndeterminate = true;
    private SdCardEntry? _selectedFile;
    private SdCardEntry? _pendingDelete;
    private string? _pendingUploadPath;
    private string? _pendingUploadName;
    private long? _pendingUploadExistingSize;
    private bool _newFolderVisible;
    private string _newFolderName = string.Empty;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public SdCardViewModel(IGrblService grbl, SdCardClient client, SdCardSettingsStore settings,
        IFileDialogService? fileDialogs = null)
    {
        _grbl = grbl ?? throw new ArgumentNullException(nameof(grbl));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _fileDialogs = fileDialogs;

        _showAllFiles = settings.Load().ShowAllFiles;

        RefreshCommand = NewCommand(() => RefreshAsync(), CanRefresh);
        UploadCommand = NewCommand(UploadAsync, CanUpload);
        DownloadCommand = NewCommand(DownloadAsync, CanDownload);
        DownloadToRunCommand = NewCommand(DownloadToRunAsync, CanDownloadToRun);
        DeleteCommand = NewCommand(BeginDelete, CanDelete);
        NewFolderCommand = NewCommand(BeginNewFolder, CanCreateFolder);
        ConfirmNewFolderCommand = NewCommand(ConfirmNewFolderAsync, CanConfirmNewFolder);
        CancelNewFolderCommand = NewCommand(CancelNewFolder, () => _newFolderVisible);
        ConfirmDeleteCommand = NewCommand(ConfirmDeleteAsync, CanConfirmDelete);
        CancelDeleteCommand = NewCommand(CancelDelete, () => _pendingDelete is not null);
        ConfirmUploadCommand = NewCommand(ConfirmUploadAsync,
            () => _pendingUploadPath is not null && !_operationInFlight);
        CancelUploadCommand = NewCommand(CancelUpload, () => _pendingUploadPath is not null);
        CancelOperationCommand = NewCommand(CancelOperation, () => _operationInFlight);

        _stateSubscription = grbl.State.Subscribe(_ => UiThread.Post(OnMachineStateChanged));
        _connectionHandler = (_, _) => OnConnectionChanged();
        grbl.ConnectionChanged += _connectionHandler;
        _capabilitiesHandler = (_, _) => OnCapabilitiesChanged();
        grbl.CapabilitiesChanged += _capabilitiesHandler;
        _settings.Changed += OnSettingsChanged;

        // The app applies the saved language after the UI is built: {Loc} re-renders,
        // but these labels are bound once, so re-raise them on a locale switch.
        _localization = LocText.Service;
        _localeHandler = (_, _) => UiThread.Post(RefreshLocalization);
        if (_localization is not null)
            _localization.Changed += _localeHandler;
    }

    // ---- surface ---------------------------------------------------------

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<SdCardEntry> Files { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand UploadCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand DownloadToRunCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand NewFolderCommand { get; }
    public ICommand ConfirmNewFolderCommand { get; }
    public ICommand CancelNewFolderCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }
    public ICommand ConfirmUploadCommand { get; }
    public ICommand CancelUploadCommand { get; }
    public ICommand CancelOperationCommand { get; }

    /// <summary>Connected controller advertises a browsable file system.</summary>
    public bool IsSupported => _client.IsSupported;

    public bool IsConnected => _grbl.IsConnected;

    public bool IsBusy
    {
        get => _busy;
        private set => Set(ref _busy, value);
    }

    /// <summary>Path line: the controller's current working directory.</summary>
    public string PathText
    {
        get => _pathText;
        private set => Set(ref _pathText, value);
    }

    public string? FreeSpaceText
    {
        get => _freeSpaceAmount is null
            ? null
            : LocText.Format("module.sdcard.free", "{0} free", _freeSpaceAmount);
    }

    public bool HasFreeSpace => !string.IsNullOrEmpty(_freeSpaceAmount);

    /// <summary>Re-reads every localized label (call on a locale switch or when the
    /// view attaches, since the app applies the saved language after the UI exists).</summary>
    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(RefreshLabel));
        OnPropertyChanged(nameof(UploadLabel));
        OnPropertyChanged(nameof(DownloadLabel));
        OnPropertyChanged(nameof(DownloadToRunLabel));
        OnPropertyChanged(nameof(DeleteLabel));
        OnPropertyChanged(nameof(NewFolderLabel));
        OnPropertyChanged(nameof(CreateFolderLabel));
        OnPropertyChanged(nameof(NewFolderPrompt));
        OnPropertyChanged(nameof(ConfirmDeleteLabel));
        OnPropertyChanged(nameof(ConfirmUploadLabel));
        OnPropertyChanged(nameof(CancelLabel));
        OnPropertyChanged(nameof(CancelOperationLabel));
        OnPropertyChanged(nameof(ShowAllLabel));
        OnPropertyChanged(nameof(FoldersLabel));
        OnPropertyChanged(nameof(UploadPromptText));
        OnPropertyChanged(nameof(DeletePromptText));
        OnPropertyChanged(nameof(FreeSpaceText));
        if (_stateRenderer is not null)
            StateText = _stateRenderer();
        if (_busyRenderer is not null)
            BusyText = _busyRenderer();
    }

    /// <summary>Empty-state / error / result line; hidden when empty.</summary>
    public string StateText
    {
        get => _stateText;
        private set
        {
            if (Set(ref _stateText, value))
                OnPropertyChanged(nameof(HasStateText));
        }
    }

    public bool HasStateText => _stateText.Length > 0;

    public string BusyText
    {
        get => _busyText;
        private set => Set(ref _busyText, value);
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => Set(ref _progressValue, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _progressIndeterminate;
        private set => Set(ref _progressIndeterminate, value);
    }

    public SdCardEntry? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (!Set(ref _selectedFile, value))
                return;
            if (_pendingDelete is not null && !ReferenceEquals(_pendingDelete, value))
                CancelDelete();
            RaiseCommandStates();
        }
    }

    public bool ShowAllFiles
    {
        get => _showAllFiles;
        set
        {
            if (!Set(ref _showAllFiles, value))
                return;
            _settings.Update(c => c.ShowAllFiles = value);
            // Quiet: a filter toggle must not flash the busy panel / empty state.
            _ = RefreshAsync(quiet: true);
        }
    }

    /// <summary>Folder rows and folder commands need hierarchical listing
    /// (<c>$650</c> bit 2); with it off the firmware's flat listing emits no
    /// directories at all. The checkbox writes that bit so the two views agree.</summary>
    public bool FoldersVisible
    {
        get => _hierarchicalListing;
        set
        {
            if (_hierarchicalListing == value)
                return;
            _ = SetFoldersVisibleAsync(value);
        }
    }

    public string FoldersLabel => LocText.Resolve("module.sdcard.folders", "Folders");

    // ---- delete confirmation --------------------------------------------

    public bool IsDeleteConfirmVisible => _pendingDelete is not null;

    public string DeletePromptText => _pendingDelete is null
        ? string.Empty
        : _pendingDelete.IsDirectory
            ? LocText.Format("module.sdcard.deleteFolderPrompt",
                "Delete folder {0}? The folder must be empty.", _pendingDelete.Path)
            : LocText.Format("module.sdcard.deletePrompt",
                "Delete {0}? This cannot be undone.", _pendingDelete.Path);

    // ---- upload overwrite confirmation ----------------------------------

    /// <summary>An upload that would replace an existing file asks first: YModem
    /// opens the name with truncation, so a silent overwrite is data loss.</summary>
    public bool IsUploadConfirmVisible => _pendingUploadPath is not null;

    public string UploadPromptText => _pendingUploadName is null
        ? string.Empty
        : LocText.Format("module.sdcard.uploadPrompt",
            "A file named {0} already exists on the controller. Replace it?", _pendingUploadName);

    // ---- new folder ------------------------------------------------------

    /// <summary>Inline name entry for <c>$FMD=</c> (the firmware supports it).</summary>
    public bool IsNewFolderVisible
    {
        get => _newFolderVisible;
        private set
        {
            if (Set(ref _newFolderVisible, value))
                RaiseCommandStates();
        }
    }

    public string NewFolderName
    {
        get => _newFolderName;
        set
        {
            if (Set(ref _newFolderName, value))
                RaiseCommandStates();
        }
    }

    // ---- localized labels (plugin views cannot use the {Loc} markup) ------

    public string RefreshLabel => LocText.Resolve("module.sdcard.refresh", "Refresh");
    public string UploadLabel => LocText.Resolve("module.sdcard.upload", "Upload");
    public string DownloadLabel => LocText.Resolve("module.sdcard.download", "Download");
    public string DownloadToRunLabel => LocText.Resolve("module.sdcard.downloadToRun", "Download to run");
    public string DeleteLabel => LocText.Resolve("module.sdcard.delete", "Delete");
    public string NewFolderLabel => LocText.Resolve("module.sdcard.newFolder", "New folder");
    public string CreateFolderLabel => LocText.Resolve("module.sdcard.create", "Create");
    public string NewFolderPrompt => LocText.Resolve("module.sdcard.newFolderPrompt", "Folder name");
    public string ConfirmDeleteLabel => LocText.Resolve("module.sdcard.confirmDelete", "Delete");
    public string ConfirmUploadLabel => LocText.Resolve("module.sdcard.confirmUpload", "Upload");
    public string CancelLabel => LocText.Resolve("module.sdcard.cancel", "Cancel");
    public string CancelOperationLabel => LocText.Resolve("module.sdcard.cancelOperation", "Cancel");
    public string ShowAllLabel => LocText.Resolve("module.sdcard.showAll", "Show all file types");
    // ---- lifecycle -------------------------------------------------------

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _stateSubscription?.Dispose();
        _grbl.ConnectionChanged -= _connectionHandler;
        _grbl.CapabilitiesChanged -= _capabilitiesHandler;
        if (_localization is not null)
            _localization.Changed -= _localeHandler;
        _settings.Changed -= OnSettingsChanged;
    }

    // ---- operations ------------------------------------------------------

    /// <summary>Re-reads mount info and the listing (mounting on demand).</summary>
    public async Task RefreshAsync(bool quiet = false)
    {
        if (!CanRefresh())
        {
            if (!_operationInFlight)
                UpdateAvailabilityState();
            return;
        }

        await RunAsync(() => LocText.Resolve("module.sdcard.reading", "Reading storage…"),
            RefreshCoreAsync, quiet);
    }

    /// <summary>Writes <c>$650</c> bit 2 (hierarchical listing) and re-reads the listing.</summary>
    private async Task SetFoldersVisibleAsync(bool enabled)
    {
        if (!CanRefresh())
        {
            OnPropertyChanged(nameof(FoldersVisible));
            return;
        }

        await RunAsync(() => LocText.Resolve("module.sdcard.reading", "Reading storage…"), async ct =>
        {
            var current = await _client.ReadFileSystemOptionsAsync(ct).ConfigureAwait(false) ?? 0;
            var updated = enabled ? (current | 4) : (current & ~4);
            if (updated != current)
                await _client.WriteFileSystemOptionsAsync(updated, ct).ConfigureAwait(false);
            await RefreshCoreAsync(ct).ConfigureAwait(false);
        }, quiet: true);
    }

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        var info = await _client.ReadMountInfoAsync(ct).ConfigureAwait(false);
        if (info is null)
        {
            // No mounted drive: the card is fixed storage but the firmware may not
            // auto-mount at boot ($650 bit 0), so mount explicitly and re-read.
            await _client.MountAsync(ct).ConfigureAwait(false);
            info = await _client.ReadMountInfoAsync(ct).ConfigureAwait(false);
        }

        var options = await _client.ReadFileSystemOptionsAsync(ct).ConfigureAwait(false);
        var hierarchical = options is null || (options.Value & 4) != 0;
        var cwd = await _client.ReadWorkingDirectoryAsync(ct).ConfigureAwait(false);
        var entries = await _client.ListAsync(_showAllFiles, ct).ConfigureAwait(false);

        UiThread.Post(() =>
        {
            if (_hierarchicalListing != hierarchical)
            {
                _hierarchicalListing = hierarchical;
                OnPropertyChanged(nameof(FoldersVisible));
            }
            _freeSpaceAmount = info?.FreeText;
            OnPropertyChanged(nameof(FreeSpaceText));
            OnPropertyChanged(nameof(HasFreeSpace));
            PathText = string.IsNullOrEmpty(cwd) ? "/" : cwd;

            Files.Clear();
            foreach (var entry in entries)
                Files.Add(entry);

            if (!ReferenceEquals(_selectedFile, null) && !Files.Contains(_selectedFile))
                SelectedFile = null;

            _stateRenderer = null;
            StateText = entries.Count == 0
                ? LocText.Resolve("module.sdcard.empty", "No files on the controller's storage.")
                : !_hierarchicalListing
                    ? LocText.Resolve("module.sdcard.foldersHidden",
                        "Folders are hidden — tick Folders to enable hierarchical listing ($650 bit 2).")
                    : string.Empty;
            RaiseCommandStates();
        });
    }

    private async Task DownloadAsync()
    {
        if (_selectedFile is not { IsDirectory: false } file || _fileDialogs is null)
            return;

        var target = await _fileDialogs.SaveFileAsync(
            LocText.Resolve("module.sdcard.saveTitle", "Save file from controller"),
            file.Name, "All files (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(target))
            return;

        var total = file.Size;
        await RunAsync(
            () => LocText.Format("module.sdcard.downloading", "Downloading {0}…", file.Name),
            async ct =>
            {
                var progress = MakeProgress(total);
                var text = await _client.ReadFileTextAsync(file.Path, progress, ct, file.Size)
                    .ConfigureAwait(false);
                await File.WriteAllTextAsync(target, text, ct).ConfigureAwait(false);
                SetState(() => LocText.Format("module.sdcard.saved", "Saved {0}.", file.Name));
            });
    }

    private async Task DownloadToRunAsync()
    {
        if (_selectedFile is not { IsRunnable: true } file)
            return;

        var total = file.Size;
        await RunAsync(
            () => LocText.Format("module.sdcard.readingFile", "Reading {0}…", file.Name),
            async ct =>
            {
                var progress = MakeProgress(total);
                var loaded = await _client
                    .LoadToRunAsync(file.Path, file.Name, progress, ct, file.Size)
                    .ConfigureAwait(false);
                SetState(() => loaded
                    ? LocText.Format("module.sdcard.loadedToRun",
                        "Loaded {0} — press Start to run.", file.Name)
                    : LocText.Resolve("module.sdcard.loadCancelled",
                        "Not loaded — the program is unchanged."));
            });
    }

    /// <summary>Opens a directory row (double-click), including the <c>..</c> parent.</summary>
    public async Task NavigateAsync(SdCardEntry entry)
    {
        if (entry is not { IsDirectory: true })
            return;

        // Literal ".." works on every build ($CWD= and the legacy $F= alike);
        // deriving the parent from PathText would be wrong while $PWD is missing.
        var target = entry.Name == ".." ? ".." : entry.Path;
        await RunAsync(
            () => LocText.Format("module.sdcard.opening", "Opening {0}…", entry.DisplayName),
            async ct =>
            {
                await _client.ChangeDirectoryAsync(target, ct).ConfigureAwait(false);
                await RefreshCoreAsync(ct).ConfigureAwait(false);
            });
    }

    private void BeginDelete()
    {
        if (_selectedFile is not { IsParent: false, IsUnusable: false } file)
            return;
        _pendingDelete = file;
        OnPropertyChanged(nameof(IsDeleteConfirmVisible));
        OnPropertyChanged(nameof(DeletePromptText));
        RaiseCommandStates();
    }

    // ---- new folder ------------------------------------------------------

    private bool CanCreateFolder() =>
        !_operationInFlight && _grbl.IsConnected && _client.IsSupported && _client.IsMachineReady &&
        _hierarchicalListing && _client.CanManageFolders;

    private void BeginNewFolder()
    {
        NewFolderName = string.Empty;
        IsNewFolderVisible = true;
    }

    private void CancelNewFolder()
    {
        NewFolderName = string.Empty;
        IsNewFolderVisible = false;
    }

    private bool CanConfirmNewFolder() =>
        _newFolderVisible && !_operationInFlight && _newFolderName.Trim().Length > 0;

    private async Task ConfirmNewFolderAsync()
    {
        var name = NewFolderName.Trim();
        if (name is "." or ".." || !SdCardProtocol.IsValidUploadName(name))
        {
            SetState(() => LocText.Resolve("module.sdcard.invalidFolderName",
                "Folder names are limited to 40 ASCII characters and cannot contain ? ~ ! | : / \\."));
            return;
        }

        var parent = PathText.TrimEnd('/');
        var path = parent + "/" + name;
        CancelNewFolder();

        await RunAsync(
            () => LocText.Format("module.sdcard.creatingFolder", "Creating {0}…", name),
            async ct =>
            {
                try
                {
                    await _client.CreateDirectoryAsync(path, ct).ConfigureAwait(false);
                }
                catch (SdCardCommandException ex) when (ex.ErrorCode == 3)
                {
                    SetState(() => LocText.Resolve("module.sdcard.err.folderUnsupported",
                        "This controller build does not support folder commands."));
                    return;
                }
                catch (SdCardCommandException ex) when (ex.ErrorCode == 84)
                {
                    SetState(() => LocText.Resolve("module.sdcard.err.createFolder",
                        "The folder could not be created."));
                    return;
                }
                await RefreshCoreAsync(ct).ConfigureAwait(false);
                SetState(() => LocText.Format("module.sdcard.folderCreated", "Created folder {0}.", name));
            });
    }

    // ---- upload ----------------------------------------------------------

    private async Task UploadAsync()
    {
        if (_fileDialogs is null)
        {
            SetState(() => LocText.Resolve("module.sdcard.uploadNoDialog",
                "Upload: no file dialog service available."));
            return;
        }

        string? path;
        try
        {
            path = await _fileDialogs.OpenFileAsync(
                LocText.Resolve("module.sdcard.uploadTitle", "Upload file to controller"),
                "G-code (*.nc;*.ngc;*.gcode;*.gco;*.tap;*.txt)|*.nc;*.ngc;*.gcode;*.gco;*.tap;*.txt",
                "All files (*.*)|*.*");
        }
        catch (Exception ex)
        {
            SetState(Describe(ex));
            return;
        }
        if (string.IsNullOrWhiteSpace(path))
            return;

        var name = Path.GetFileName(path);
        if (!SdCardProtocol.IsValidUploadName(name))
        {
            SetState(() => LocText.Format("module.sdcard.uploadInvalidName",
                "{0} cannot be written to the controller: names are limited to 40 ASCII characters and cannot contain ? ~ ! | : / \\.",
                name));
            return;
        }

        // YModem truncates an existing name, so an overwrite is confirmed first.
        // The check must see every file: the filtered $F listing hides types the
        // firmware's whitelist does not know (e.g. .gco), which would be replaced
        // silently. Fall back to the visible list only if the full listing fails.
        long? existingSize;
        try
        {
            var all = await _client.ListAsync(true, CancellationToken.None).ConfigureAwait(false);
            existingSize = all.FirstOrDefault(file => !file.IsDirectory &&
                file.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                IsInCurrentDirectory(file.Path))?.Size;
        }
        catch (Exception)
        {
            existingSize = Files.FirstOrDefault(file => !file.IsDirectory &&
                file.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                IsInCurrentDirectory(file.Path))?.Size;
        }

        if (existingSize is not null)
        {
            BeginUploadConfirm(path, name, existingSize);
            return;
        }

        await RunUploadAsync(path, name, null);
    }

    /// <summary>
    /// True when a listing row belongs to the controller's current working
    /// directory. Hierarchical rows are leaf-relative; with the flat recursive
    /// listing a row carries a path, compared here against <c>$PWD</c> so a
    /// same-named file in another folder does not trigger a false overwrite prompt.
    /// </summary>
    private bool IsInCurrentDirectory(string entryPath)
    {
        var slash = entryPath.LastIndexOf('/');
        if (slash < 0)
            return true;
        var cwd = PathText.TrimEnd('/');
        var directory = entryPath[..slash].TrimEnd('/');
        if (!entryPath.StartsWith('/'))
            directory = cwd + "/" + directory; // relative flat row under the cwd
        return string.Equals(directory, cwd, StringComparison.OrdinalIgnoreCase);
    }

    private void BeginUploadConfirm(string path, string name, long? existingSize)
    {
        _pendingUploadPath = path;
        _pendingUploadName = name;
        _pendingUploadExistingSize = existingSize;
        OnPropertyChanged(nameof(IsUploadConfirmVisible));
        OnPropertyChanged(nameof(UploadPromptText));
        RaiseCommandStates();
    }

    private void CancelUpload()
    {
        if (_pendingUploadPath is null)
            return;
        _pendingUploadPath = null;
        _pendingUploadName = null;
        _pendingUploadExistingSize = null;
        OnPropertyChanged(nameof(IsUploadConfirmVisible));
        OnPropertyChanged(nameof(UploadPromptText));
        RaiseCommandStates();
    }

    private async Task ConfirmUploadAsync()
    {
        var path = _pendingUploadPath;
        var name = _pendingUploadName;
        var existingSize = _pendingUploadExistingSize;
        _pendingUploadPath = null;
        _pendingUploadName = null;
        _pendingUploadExistingSize = null;
        OnPropertyChanged(nameof(IsUploadConfirmVisible));
        OnPropertyChanged(nameof(UploadPromptText));
        RaiseCommandStates();

        if (path is not null && name is not null)
            await RunUploadAsync(path, name, existingSize);
    }

    private async Task RunUploadAsync(string path, string name, long? existingSize)
    {
        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (Exception ex)
        {
            SetState(Describe(ex));
            return;
        }

        await RunAsync(
            () => LocText.Format("module.sdcard.uploading", "Uploading {0}…", name),
            async ct =>
            {
                try
                {
                    var progress = MakeUploadProgress(length);
                    await _client.UploadAsync(path, name, progress, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await CleanUpFailedUploadAsync(name, existingSize).ConfigureAwait(false);
                    throw;
                }
                await RefreshCoreAsync(ct).ConfigureAwait(false);

                // A file outside the firmware's CNC whitelist exists on the card but
                // the filtered listing hides it — say so instead of looking failed.
                SetState(() => !_showAllFiles && !SdCardProtocol.IsListedFileType(name)
                    ? LocText.Format("module.sdcard.uploadedHidden",
                        "Uploaded {0}. The filtered list hides its file type — enable \"Show all file types\" to see it.",
                        name)
                    : LocText.Format("module.sdcard.uploaded", "Uploaded {0}.", name));
            });
    }

    /// <summary>
    /// A header-accepted upload that fails or is cancelled leaves a zero-length
    /// file on the card. Remove that stub and refresh the list; an untouched
    /// pre-existing empty file (or a non-empty one) is left alone.
    /// </summary>
    private async Task CleanUpFailedUploadAsync(string name, long? existingSize)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var all = await _client.ListAsync(true, cleanup.Token).ConfigureAwait(false);
            var stub = all.FirstOrDefault(file => !file.IsDirectory &&
                file.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && file.Size == 0);
            if (stub is not null && (existingSize is null || existingSize > 0))
                await _client.DeleteAsync(stub.Path, cleanup.Token).ConfigureAwait(false);
            await RefreshCoreAsync(cleanup.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort: the upload error is what the operator needs to see.
        }
    }

    private Progress<double> MakeUploadProgress(long totalBytes) =>
        new(fraction => UiThread.Post(() =>
        {
            IsProgressIndeterminate = false;
            ProgressValue = Math.Clamp(fraction * 100, 0, 100);
        }));

    private void CancelDelete()
    {
        if (_pendingDelete is null)
            return;
        _pendingDelete = null;
        OnPropertyChanged(nameof(IsDeleteConfirmVisible));
        OnPropertyChanged(nameof(DeletePromptText));
        RaiseCommandStates();
    }

    private async Task ConfirmDeleteAsync()
    {
        var file = _pendingDelete;
        if (file is null)
            return;
        _pendingDelete = null;
        OnPropertyChanged(nameof(IsDeleteConfirmVisible));
        OnPropertyChanged(nameof(DeletePromptText));

        var isDirectory = file.IsDirectory;
        await RunAsync(
            () => LocText.Format("module.sdcard.deleting", "Deleting {0}…", file.Name),
            async ct =>
            {
                try
                {
                    if (isDirectory)
                        await _client.RemoveDirectoryAsync(file.Path, ct).ConfigureAwait(false);
                    else
                        await _client.DeleteAsync(file.Path, ct).ConfigureAwait(false);
                }
                catch (SdCardCommandException ex) when (isDirectory && ex.ErrorCode == 89)
                {
                    // $FRD on a non-empty folder answers with the generic delete error.
                    SetState(() => LocText.Resolve("module.sdcard.err.deleteFolder",
                        "The folder could not be removed — it must be empty."));
                    return;
                }
                catch (SdCardCommandException ex) when (isDirectory && ex.ErrorCode == 3)
                {
                    SetState(() => LocText.Resolve("module.sdcard.err.folderUnsupported",
                        "This controller build does not support folder commands."));
                    return;
                }
                await RefreshCoreAsync(ct).ConfigureAwait(false);
                SetState(() => LocText.Format("module.sdcard.deleted", "Deleted {0}.", file.Name));
            });
    }

    private void CancelOperation() => _cts?.Cancel();

    // ---- command plumbing -------------------------------------------------

    private DelegateCommand NewCommand(Func<Task> action, Func<bool> can) =>
        new(_ => _ = action(), _ => can());

    private DelegateCommand NewCommand(Action action, Func<bool> can) =>
        new(_ => action(), _ => can());

    private bool CanRefresh() =>
        !_operationInFlight && _grbl.IsConnected && _client.IsSupported && _client.IsMachineReady;

    private bool CanDownload() =>
        !_operationInFlight && _client.IsMachineReady &&
        _selectedFile is { IsDirectory: false, IsUnusable: false } file &&
        !SdCardProtocol.IsBinaryFile(file.Name);

    private bool CanUpload() =>
        !_operationInFlight && _client.IsMachineReady && _client.CanUpload;

    private bool CanDownloadToRun() =>
        !_operationInFlight && _client.IsMachineReady && _selectedFile is { IsRunnable: true };

    private bool CanDelete() =>
        !_operationInFlight && _client.IsMachineReady &&
        _selectedFile is { IsParent: false, IsUnusable: false } file &&
        (!file.IsDirectory || _client.CanManageFolders);

    private bool CanConfirmDelete() => CanDelete() && _pendingDelete is not null;

    private void RaiseCommandStates()
    {
        (RefreshCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (UploadCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (DownloadCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (DownloadToRunCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (DeleteCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (NewFolderCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (ConfirmNewFolderCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CancelNewFolderCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (ConfirmDeleteCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CancelDeleteCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (ConfirmUploadCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CancelUploadCommand as DelegateCommand)?.RaiseCanExecuteChanged();
        (CancelOperationCommand as DelegateCommand)?.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Runs one serialized operation with the busy/progress UI and a single error
    /// surface. Continuations may resume on a pool thread, so every UI mutation
    /// goes through <see cref="UiThread"/>.
    /// </summary>
    private async Task RunAsync(Func<string> busyText, Func<CancellationToken, Task> operation, bool quiet = false)
    {
        if (_operationInFlight)
        {
            // A quiet refresh requested during an operation runs right after it.
            if (quiet)
                _pendingQuietRefresh = true;
            return;
        }

        _operationInFlight = true;
        _busyRenderer = quiet ? null : busyText;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        UiThread.Post(() =>
        {
            if (!quiet)
            {
                BusyText = busyText();
                ProgressValue = 0;
                IsProgressIndeterminate = true;
                IsBusy = true;
                StateText = string.Empty;
            }
            RaiseCommandStates();
        });

        try
        {
            await operation(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetState(() => LocText.Resolve("module.sdcard.cancelled", "Cancelled."));
        }
        catch (Exception ex)
        {
            SetState(Describe(ex));
        }
        finally
        {
            _operationInFlight = false;
            _busyRenderer = null;
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            cts.Dispose();
            UiThread.Post(() =>
            {
                if (!quiet)
                {
                    IsBusy = false;
                    BusyText = string.Empty;
                    ProgressValue = 0;
                }
                RaiseCommandStates();
            });
            if (_pendingQuietRefresh)
            {
                _pendingQuietRefresh = false;
                _ = RefreshAsync(quiet: true);
            }
        }
    }

    private void UpdateAvailabilityState()
    {
        if (!_grbl.IsConnected)
        {
            SetState(() => LocText.Resolve("module.sdcard.notConnected", "Not connected."));
            return;
        }
        if (!_grbl.Capabilities.IsKnown)
        {
            SetState(() => LocText.Resolve("module.sdcard.unknownController",
                "The controller has not identified itself yet — reconnect to read its capabilities."));
            return;
        }
        if (!_client.IsSupported)
        {
            SetState(() => LocText.Resolve("module.sdcard.notSupported",
                "SD card not supported by controller."));
            return;
        }
        if (!_client.IsMachineReady)
        {
            SetState(() => LocText.Resolve("module.sdcard.busy",
                "The controller is busy — file operations need an idle machine."));
            return;
        }
        SetState(string.Empty);
    }

    private Progress<long> MakeProgress(long totalBytes)
    {
        var known = totalBytes > 0;
        return new Progress<long>(bytes => UiThread.Post(() =>
        {
            if (known)
            {
                IsProgressIndeterminate = false;
                ProgressValue = Math.Clamp(bytes * 100.0 / totalBytes, 0, 100);
            }
            else
            {
                IsProgressIndeterminate = true;
            }
        }));
    }

    private string Describe(Exception ex) => ex switch
    {
        SdCardBusyException => LocText.Resolve("module.sdcard.err.busy",
            "The controller is busy; file operations need an idle machine."),
        SdCardCommandException command => DescribeErrorCode(command.ErrorCode),
        TimeoutException => LocText.Resolve("module.sdcard.err.timeout",
            "The controller did not answer in time."),
        InvalidOperationException => ex.Message,
        IOException io => LocText.Format("module.sdcard.err.file", "File error: {0}", io.Message),
        _ => LocText.Format("module.sdcard.err.generic", "File operation failed: {0}", ex.Message),
    };

    private static string DescribeErrorCode(int? code) => code switch
    {
        9 => LocText.Resolve("module.sdcard.err.notIdle", "The controller is not idle."),
        60 => LocText.Resolve("module.sdcard.err.mount", "SD card mount failed."),
        62 => LocText.Resolve("module.sdcard.err.list", "The controller could not list the directory."),
        63 => LocText.Resolve("module.sdcard.err.noDirectory", "Directory not found."),
        64 or 65 => LocText.Resolve("module.sdcard.err.unavailable",
            "Storage unavailable — the card is not mounted."),
        66 => LocText.Resolve("module.sdcard.err.readOnly", "The file system is read-only."),
        84 => LocText.Resolve("module.sdcard.err.open", "The controller could not open the file."),
        89 => LocText.Resolve("module.sdcard.err.delete", "The controller could not delete the file."),
        _ => LocText.Format("module.sdcard.err.code", "The controller rejected the request (error {0}).",
            code?.ToString() ?? "?"),
    };

    private void OnConnectionChanged()
    {
        UiThread.Post(() =>
        {
            if (!_grbl.IsConnected)
            {
                Files.Clear();
                SelectedFile = null;
                CancelDelete();
                _freeSpaceAmount = null;
                OnPropertyChanged(nameof(FreeSpaceText));
                OnPropertyChanged(nameof(HasFreeSpace));
                SetState(string.Empty);
            }
            RaiseCommandStates();
            OnPropertyChanged(nameof(IsConnected));
            OnPropertyChanged(nameof(IsSupported));
            if (_grbl.IsConnected)
                _ = RefreshAsync();
            else
                UpdateAvailabilityState();
        });
    }

    private void OnCapabilitiesChanged()
    {
        UiThread.Post(() =>
        {
            OnPropertyChanged(nameof(IsSupported));
            RaiseCommandStates();
            if (_client.IsSupported)
                _ = RefreshAsync();
            else
                UpdateAvailabilityState();
        });
    }

    private void OnSettingsChanged()
    {
        var showAll = _settings.Load().ShowAllFiles;
        UiThread.Post(() =>
        {
            if (showAll == _showAllFiles)
                return;
            _showAllFiles = showAll;
            OnPropertyChanged(nameof(ShowAllFiles));
            _ = RefreshAsync(quiet: true);
        });
    }

    private void OnMachineStateChanged()
    {
        // Status reports arrive a few times a second: cheap enough to re-evaluate
        // the command gates every time (the readiness check is two string compares),
        // and it keeps the buttons honest the moment a job starts or ends.
        RaiseCommandStates();
    }

    private Func<string>? _stateRenderer;
    private Func<string>? _busyRenderer;

    private void SetState(string text)
    {
        _stateRenderer = null;
        UiThread.Post(() => StateText = text);
    }

    /// <summary>Stores a renderer instead of a string so the message re-translates
    /// when the language changes (a raw string is one-shot).</summary>
    private void SetState(Func<string> render)
    {
        _stateRenderer = render;
        UiThread.Post(() => StateText = render());
    }

    // ---- INotifyPropertyChanged -----------------------------------------

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
