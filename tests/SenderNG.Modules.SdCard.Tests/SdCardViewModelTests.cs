/*
 * SdCardViewModelTests.cs - flyout state machine against a scripted controller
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
using SenderNG.Core.Localization;
using SenderNG.Modules.SdCard.Core;
using SenderNG.Modules.SdCard.Settings;
using SenderNG.Modules.SdCard.ViewModels;

namespace SenderNG.Modules.SdCard.Tests;

public class SdCardViewModelTests : IDisposable
{
    private readonly string _settingsDir =
        Path.Combine(Path.GetTempPath(), "senderng-sdcard-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_settingsDir, recursive: true); } catch { /* best effort */ }
    }

    private (FakeGrblService Grbl, FakeProgramHost Host, SdCardClient Client,
        SdCardSettingsStore Settings, SdCardViewModel Vm) Make(IFileDialogService? dialogs = null)
    {
        var grbl = new FakeGrblService();
        var host = new FakeProgramHost();
        var client = new SdCardClient(grbl, host);
        var settings = new SdCardSettingsStore(new SettingsService(_settingsDir));
        var vm = new SdCardViewModel(grbl, client, settings, dialogs);
        return (grbl, host, client, settings, vm);
    }

    private static Func<string, GrblExchangeResult?> Storage(
        string[] entries, string mountInfo = "[FS:FatFs@/ size 3.72 GB, free 2.10 GB]")
        => command => command switch
        {
            "$FI" => new GrblExchangeResult([mountInfo], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" or "$F+" => new GrblExchangeResult(entries, "ok"),
            _ => null,
        };

    [Fact]
    public async Task Refresh_lists_files_and_reports_free_space()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1234]", "[FILE:/sub|SIZE:-1]"]);

        await vm.RefreshAsync();

        Assert.Equal(2, vm.Files.Count);
        // Directories sort first.
        Assert.True(vm.Files[0].IsDirectory);
        Assert.Equal("sub", vm.Files[0].Name);
        Assert.Equal("job.nc", vm.Files[1].Name);
        Assert.Equal("2.10 GB free", vm.FreeSpaceText);
        Assert.Equal("/", vm.PathText);
        Assert.False(vm.HasStateText);
    }

    [Fact]
    public async Task Refresh_mounts_on_demand_when_no_drive_is_reported()
    {
        var (grbl, _, _, _, vm) = Make();
        var infoCalls = 0;
        grbl.Responder = command => command switch
        {
            "$FI" => ++infoCalls == 1
                ? new GrblExchangeResult([], "ok")
                : new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]"], "ok"),
            _ => null,
        };

        await vm.RefreshAsync();

        Assert.Contains("$FM", grbl.Sent);
        Assert.Single(vm.Files);
    }

    [Fact]
    public async Task Navigating_into_a_folder_and_back_sends_the_working_directory()
    {
        var (grbl, _, _, _, vm) = Make();
        var pwdCalls = 0;
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$PWD" => new GrblExchangeResult(
                [pwdCalls++ == 0 ? "[CWD:/]" : "[CWD:/sub]"], "ok"),
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/sub|SIZE:-1]"], "ok"),
            _ => null,
        };

        await vm.RefreshAsync();
        var folder = Assert.Single(vm.Files, entry => entry.IsDirectory);
        await vm.NavigateAsync(folder);
        Assert.Contains("$CWD=/sub", grbl.Sent);

        await vm.NavigateAsync(new SdCardEntry("..", "..", -1, false));
        Assert.Contains("$CWD=..", grbl.Sent);
    }

    [Fact]
    public async Task Labels_follow_a_locale_change()
    {
        const string en = """{"strings":{"module.sdcard.upload":"Upload","module.sdcard.free":"{0} free"}}""";
        const string ru = """{"strings":{"module.sdcard.upload":"Загрузить","module.sdcard.free":"свободно {0}"}}""";
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage([]);
        await vm.RefreshAsync();
        var previous = LocalizationService.Current;

        try
        {
            Assert.Equal("Upload", vm.UploadLabel);
            LocalizationService.Current = new LocalizationService(
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(en)), "ru",
                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ru)));
            vm.RefreshLocalization();

            Assert.Equal("Загрузить", vm.UploadLabel);
            Assert.Equal("свободно 2.10 GB", vm.FreeSpaceText);
        }
        finally
        {
            LocalizationService.Current = previous;
            vm.RefreshLocalization();
        }
    }

    [Fact]
    public async Task Creating_a_folder_sends_mkdir_and_refreshes()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage([]);
        await vm.RefreshAsync();

        vm.NewFolderCommand.Execute(null);
        Assert.True(vm.IsNewFolderVisible);
        vm.NewFolderName = "jobs";
        vm.ConfirmNewFolderCommand.Execute(null);

        await WaitUntil(() => grbl.Sent.Contains("$FMD=/jobs"));
        await WaitUntil(() => vm.StateText.Contains("Created folder", StringComparison.Ordinal));

        Assert.False(vm.IsNewFolderVisible);
        Assert.Equal(string.Empty, vm.NewFolderName);
    }

    [Fact]
    public async Task An_invalid_folder_name_is_refused_before_it_reaches_the_controller()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage([]);
        await vm.RefreshAsync();
        var sent = grbl.Sent.Count;

        vm.NewFolderCommand.Execute(null);
        vm.NewFolderName = "bad:name";
        vm.ConfirmNewFolderCommand.Execute(null);

        await WaitUntil(() => vm.StateText.Contains("40 ASCII", StringComparison.Ordinal));
        Assert.True(vm.IsNewFolderVisible); // stays open for a correction
        Assert.DoesNotContain(grbl.Sent.Skip(sent), command => command.StartsWith("$FMD=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_quiet_refresh_does_not_flash_the_busy_panel()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage([]);
        var busyShown = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy)
                busyShown = true;
        };

        await vm.RefreshAsync(quiet: true);

        Assert.False(busyShown);
        Assert.Empty(vm.Files);
    }

    [Fact]
    public async Task An_empty_card_reports_the_empty_state()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage([]);

        await vm.RefreshAsync();

        Assert.Empty(vm.Files);
        Assert.Contains("No files", vm.StateText);
    }

    [Fact]
    public async Task An_unsupported_controller_explains_itself()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Capabilities = grbl.Capabilities with { HasFileSystem = false, HasSdCard = false };

        await vm.RefreshAsync();

        Assert.Contains("not supported", vm.StateText);
        Assert.False(vm.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_disconnected_sender_says_so()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.IsConnected = false;

        await vm.RefreshAsync();

        Assert.Contains("Not connected", vm.StateText);
    }

    [Fact]
    public async Task A_busy_controller_disables_the_operations()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();
        Assert.True(vm.Files.Count > 0, $"refresh produced no files: '{vm.StateText}'");
        vm.SelectedFile = vm.Files.Single(f => f.Name == "job.nc");

        grbl.PushState(state => state.Status = "Run");

        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.DownloadCommand.CanExecute(null));
        Assert.False(vm.DeleteCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_controller_driven_job_blocks_file_operations()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();
        vm.SelectedFile = vm.Files.Single(f => f.Name == "job.nc");

        grbl.PushState(state => state.SdStreamFile = "job.nc");

        Assert.False(vm.DeleteCommand.CanExecute(null));
    }

    [Fact]
    public async Task Download_to_run_hands_the_file_to_the_program_tab()
    {
        var (grbl, host, _, _, vm) = Make();
        grbl.Responder = command => command switch
        {
            "$F<=/job.nc" => new GrblExchangeResult(["G21", "G0 X1", "M2"], "ok"),
            _ => Storage(["[FILE:/job.nc|SIZE:12]"])(command),
        };
        await vm.RefreshAsync();
        vm.SelectedFile = vm.Files[0];

        vm.DownloadToRunCommand.Execute(null);

        await WaitUntil(() => host.LoadedName == "job.nc");
        Assert.Equal("G21\nG0 X1\nM2\n", host.LoadedText);
        Assert.Contains("Loaded job.nc", vm.StateText);
        Assert.Contains("press Start", vm.StateText);
    }

    [Fact]
    public async Task Download_to_run_is_refused_for_directories_and_macros()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/sub|SIZE:-1]", "[FILE:/P100.macro|SIZE:3]", "[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        vm.SelectedFile = vm.Files.Single(f => f.IsDirectory);
        Assert.False(vm.DownloadToRunCommand.CanExecute(null));

        vm.SelectedFile = vm.Files.Single(f => f.Name.EndsWith(".macro", StringComparison.Ordinal));
        Assert.False(vm.DownloadToRunCommand.CanExecute(null));
        Assert.True(vm.DownloadCommand.CanExecute(null)); // a macro can still be saved

        vm.SelectedFile = vm.Files.Single(f => f.Name == "job.nc");
        Assert.True(vm.DownloadToRunCommand.CanExecute(null));
    }

    [Fact]
    public async Task Deleting_a_folder_sends_the_rmdir_command()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/olddir|SIZE:-1]", "[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();
        vm.SelectedFile = vm.Files.Single(entry => entry.IsDirectory);

        Assert.True(vm.DeleteCommand.CanExecute(null));
        vm.DeleteCommand.Execute(null);
        Assert.Contains("folder", vm.DeletePromptText, StringComparison.OrdinalIgnoreCase);

        vm.ConfirmDeleteCommand.Execute(null);
        await WaitUntil(() => grbl.Sent.Contains("$FRD=/olddir"));
        await WaitUntil(() => vm.StateText.Contains("Deleted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_parent_row_cannot_be_deleted()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:..|SIZE:-1]", "[FILE:/sub|SIZE:-1]"]);
        await vm.RefreshAsync();

        vm.SelectedFile = vm.Files.Single(entry => entry.Name == "..");
        Assert.False(vm.DeleteCommand.CanExecute(null));

        vm.SelectedFile = vm.Files.Single(entry => entry.Name == "sub");
        Assert.True(vm.DeleteCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_non_empty_folder_reports_that_it_must_be_empty()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/full|SIZE:-1]"], "ok"),
            "$FRD=/full" => new GrblExchangeResult([], "error:89"),
            _ => null,
        };
        await vm.RefreshAsync();
        vm.SelectedFile = vm.Files.Single(entry => entry.IsDirectory);

        vm.DeleteCommand.Execute(null);
        vm.ConfirmDeleteCommand.Execute(null);

        await WaitUntil(() => vm.StateText.Contains("empty", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Delete_is_two_step_and_only_then_sends_the_command()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/old.nc|SIZE:1]"]);
        await vm.RefreshAsync();
        vm.SelectedFile = vm.Files[0];

        vm.DeleteCommand.Execute(null);
        Assert.True(vm.IsDeleteConfirmVisible);
        Assert.Contains("/old.nc", vm.DeletePromptText);
        Assert.DoesNotContain(grbl.Sent, command => command.StartsWith("$FD=", StringComparison.Ordinal));

        vm.ConfirmDeleteCommand.Execute(null);
        await WaitUntil(() => grbl.Sent.Contains("$FD=/old.nc"));
        await WaitUntil(() => !vm.IsDeleteConfirmVisible);
    }

    [Fact]
    public async Task Cancelling_the_delete_prompt_never_sends_anything()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/old.nc|SIZE:1]"]);
        await vm.RefreshAsync();
        vm.SelectedFile = vm.Files[0];

        vm.DeleteCommand.Execute(null);
        vm.CancelDeleteCommand.Execute(null);

        Assert.False(vm.IsDeleteConfirmVisible);
        Assert.DoesNotContain(grbl.Sent, command => command.StartsWith("$FD=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Show_all_switches_the_listing_command_and_persists()
    {
        var (grbl, _, _, settings, vm) = Make();
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        vm.ShowAllFiles = true;
        await WaitUntil(() => grbl.Sent.Contains("$F+"));

        Assert.True(settings.Load().ShowAllFiles);
    }

    [Fact]
    public async Task A_listing_error_is_surfaced_with_its_meaning()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 1 GB]"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" => new GrblExchangeResult([], "error:65"),
            _ => null,
        };

        await vm.RefreshAsync();

        Assert.Contains("Storage unavailable", vm.StateText);
    }

    [Fact]
    public async Task Uploading_onto_an_existing_name_asks_before_overwriting()
    {
        var dialogs = new FakeFileDialogs();
        var (grbl, _, _, _, vm) = Make(dialogs);
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(0x06, 0x43, 0x06, 0x06, 0x43);
        grbl.ByteChannel = channel;
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        var directory = TempDirectory();
        var path = Path.Combine(directory, "job.nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", TestContext.Current.CancellationToken);
        dialogs.OpenPath = path;

        try
        {
            vm.UploadCommand.Execute(null);
            await WaitUntil(() => vm.IsUploadConfirmVisible);

            Assert.Contains("already exists", vm.UploadPromptText);
            Assert.Equal(0, grbl.ByteChannelsOpened); // nothing written before the answer

            vm.ConfirmUploadCommand.Execute(null);
            await WaitUntil(() => vm.StateText.Contains("Uploaded", StringComparison.Ordinal));

            Assert.Equal(1, grbl.ByteChannelsOpened);
            Assert.False(vm.IsUploadConfirmVisible);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Cancelling_the_overwrite_prompt_never_uploads()
    {
        var dialogs = new FakeFileDialogs();
        var (grbl, _, _, _, vm) = Make(dialogs);
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        var directory = TempDirectory();
        var path = Path.Combine(directory, "job.nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", TestContext.Current.CancellationToken);
        dialogs.OpenPath = path;

        try
        {
            vm.UploadCommand.Execute(null);
            await WaitUntil(() => vm.IsUploadConfirmVisible);
            vm.CancelUploadCommand.Execute(null);

            Assert.False(vm.IsUploadConfirmVisible);
            Assert.Equal(0, grbl.ByteChannelsOpened);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_new_name_uploads_without_a_prompt()
    {
        var dialogs = new FakeFileDialogs();
        var (grbl, _, _, _, vm) = Make(dialogs);
        var channel = new ScriptedByteChannel();
        channel.EnqueueReply(0x06, 0x43, 0x06, 0x06, 0x43);
        grbl.ByteChannel = channel;
        grbl.Responder = Storage([]);
        await vm.RefreshAsync();

        var directory = TempDirectory();
        var path = Path.Combine(directory, "fresh.nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", TestContext.Current.CancellationToken);
        dialogs.OpenPath = path;

        try
        {
            vm.UploadCommand.Execute(null);
            await WaitUntil(() => vm.StateText.Contains("Uploaded", StringComparison.Ordinal));

            Assert.False(vm.IsUploadConfirmVisible);
            Assert.Equal(1, grbl.ByteChannelsOpened);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task An_unsafe_upload_name_is_refused_before_any_transfer()
    {
        var dialogs = new FakeFileDialogs();
        var (grbl, _, _, _, vm) = Make(dialogs);
        grbl.Responder = Storage([]);
        await vm.RefreshAsync();

        var directory = TempDirectory();
        var path = Path.Combine(directory, new string('a', 45) + ".nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", TestContext.Current.CancellationToken);
        dialogs.OpenPath = path;

        try
        {
            vm.UploadCommand.Execute(null);
            await WaitUntil(() => vm.StateText.Contains("cannot be written", StringComparison.Ordinal));

            Assert.Equal(0, grbl.ByteChannelsOpened);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sdcard-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public async Task An_unusable_name_cannot_be_deleted()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/bad?name.nc|SIZE:3|UNUSABLE]", "[FILE:/ok.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        vm.SelectedFile = vm.Files.Single(entry => entry.Name == "bad?name.nc");
        Assert.False(vm.DeleteCommand.CanExecute(null));

        vm.SelectedFile = vm.Files.Single(entry => entry.Name == "ok.nc");
        Assert.True(vm.DeleteCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_listing_without_folders_reports_them_hidden()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$650" => new GrblExchangeResult(["$650=0"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]"], "ok"),
            _ => null,
        };

        await vm.RefreshAsync();

        Assert.False(vm.IsHierarchicalListing);
        Assert.False(vm.HasPath);
        Assert.Contains("Folders are hidden", vm.StateText);
        Assert.False(vm.NewFolderCommand.CanExecute(null));
    }

    [Fact]
    public async Task Hierarchical_listing_enables_the_new_folder_command_without_writing_650()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$650" => new GrblExchangeResult(["$650=4"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]", "[FILE:/sub|SIZE:-1]"], "ok"),
            _ => null,
        };
        await vm.RefreshAsync();

        Assert.True(vm.IsHierarchicalListing);
        Assert.True(vm.HasPath);
        Assert.True(vm.NewFolderCommand.CanExecute(null));
        Assert.Empty(vm.StateText);
        // The controller owns $650: the module reads it and never writes it.
        Assert.DoesNotContain(grbl.Sent, command => command.StartsWith("$650=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_survives_a_controller_without_fi()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult([], "error:3"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]"], "ok"),
            _ => null,
        };

        await vm.RefreshAsync();

        Assert.Single(vm.Files);
        Assert.Equal("job.nc", vm.Files[0].Name);
    }

    [Fact]
    public async Task A_hidden_file_type_still_triggers_the_overwrite_prompt()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "job.gco");
        await File.WriteAllTextAsync(path, "G0 X1\n", TestContext.Current.CancellationToken);
        var dialogs = new FakeFileDialogs { OpenPath = path };
        var (grbl2, _, _, _, vm2) = Make(dialogs);
        grbl2.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            // The filtered $F hides the .gco file; $F+ (the overwrite check) sees it.
            "$F" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]"], "ok"),
            "$F+" => new GrblExchangeResult(["[FILE:/job.nc|SIZE:1]", "[FILE:/job.gco|SIZE:5]"], "ok"),
            _ => null,
        };
        await vm2.RefreshAsync();
        Assert.DoesNotContain(vm2.Files, entry => entry.Name == "job.gco");

        vm2.UploadCommand.Execute(null);
        await WaitUntil(() => vm2.IsUploadConfirmVisible);

        Assert.Equal(0, grbl2.ByteChannelsOpened);
        Assert.Contains("job.gco", vm2.UploadPromptText);
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void Nothing_is_ready_while_disconnected()
    {
        var (grbl, _, client, _, vm) = Make();
        grbl.Disconnect();

        Assert.False(client.IsMachineReady);
        Assert.False(vm.RefreshCommand.CanExecute(null));
        Assert.False(vm.UploadCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_folder_cannot_be_named_dot_or_dotdot()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        vm.NewFolderCommand.Execute(null);
        vm.NewFolderName = "..";
        Assert.True(vm.IsNewFolderVisible);
        vm.ConfirmNewFolderCommand.Execute(null);
        await WaitUntil(() => vm.StateText.Contains("cannot contain", StringComparison.Ordinal));
        Assert.DoesNotContain(grbl.Sent, command => command.StartsWith("$FMD=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Folder_commands_are_offered_only_on_a_build_that_has_them()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Capabilities = grbl.Capabilities with { Build = 20250101 };
        grbl.Responder = Storage(["[FILE:/sub|SIZE:-1]", "[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        Assert.False(vm.NewFolderCommand.CanExecute(null));
        vm.SelectedFile = vm.Files.Single(entry => entry.IsDirectory);
        Assert.False(vm.DeleteCommand.CanExecute(null));
        vm.SelectedFile = vm.Files.Single(entry => !entry.IsDirectory);
        Assert.True(vm.DeleteCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_binary_file_is_not_offered_for_download_or_run()
    {
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/image.png|SIZE:100]", "[FILE:/job.nc|SIZE:1]"]);
        await vm.RefreshAsync();

        vm.SelectedFile = vm.Files.Single(entry => entry.Name == "image.png");
        Assert.False(vm.DownloadCommand.CanExecute(null));
        Assert.False(vm.DownloadToRunCommand.CanExecute(null));
        Assert.True(vm.DeleteCommand.CanExecute(null));

        vm.SelectedFile = vm.Files.Single(entry => entry.Name == "job.nc");
        Assert.True(vm.DownloadCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_status_message_follows_a_locale_change()
    {
        const string en = """{"strings":{"module.sdcard.deleted":"Deleted {0}."}}""";
        const string ru = """{"strings":{"module.sdcard.deleted":"Удалено {0}."}}""";
        var (grbl, _, _, _, vm) = Make();
        grbl.Responder = Storage(["[FILE:/old.nc|SIZE:1]"]);
        await vm.RefreshAsync();
        var previous = LocalizationService.Current;

        try
        {
            LocalizationService.Current = new LocalizationService(
                new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(en)), "en");
            vm.SelectedFile = vm.Files[0];
            vm.DeleteCommand.Execute(null);
            vm.ConfirmDeleteCommand.Execute(null);
            await WaitUntil(() => vm.StateText == "Deleted old.nc.");

            LocalizationService.Current = new LocalizationService(
                new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(en)), "ru",
                new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(ru)));
            vm.RefreshLocalization();

            Assert.Equal("Удалено old.nc.", vm.StateText);
        }
        finally
        {
            LocalizationService.Current = previous;
            vm.RefreshLocalization();
        }
    }

    [Fact]
    public async Task A_same_named_file_in_another_folder_does_not_prompt_for_overwrite()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "job.nc");
        await File.WriteAllTextAsync(path, "G0 X1\n", TestContext.Current.CancellationToken);
        var dialogs = new FakeFileDialogs { OpenPath = path };
        var (grbl, _, _, _, vm) = Make(dialogs);
        grbl.Responder = command => command switch
        {
            "$FI" => new GrblExchangeResult(["[FS:FatFs@/ size 3.72 GB, free 2.10 GB]"], "ok"),
            "$PWD" => new GrblExchangeResult(["[CWD:/]"], "ok"),
            // Flat listing: the only job.nc lives under /sub, while the cwd is /.
            "$F" or "$F+" => new GrblExchangeResult(["[FILE:/sub/job.nc|SIZE:5]"], "ok"),
            _ => null,
        };
        await vm.RefreshAsync();

        vm.UploadCommand.Execute(null);

        // No prompt: the upload starts (and then fails on the stub transport, which
        // is fine — the overwrite question is what this test is about).
        await WaitUntil(() => grbl.ByteChannelsOpened == 1);
        Assert.False(vm.IsUploadConfirmVisible);
        Directory.Delete(directory, recursive: true);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met within the test window");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
