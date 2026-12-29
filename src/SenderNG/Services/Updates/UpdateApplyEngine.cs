/*
 * UpdateApplyEngine.cs - swaps a prepared portable installation and rolls back on failure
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

using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;

namespace SenderNG.Services.Updates;

internal sealed record UpdateApplyResult(bool Success, string Message);

internal interface ILaunchedUpdateProcess : IDisposable
{
    Task<bool> StaysAliveAsync(TimeSpan grace, CancellationToken ct);
}

/// <summary>Runs in the staged new application after the old instance exits. The target
/// is replaced by a fully constructed sibling folder; the old folder is kept until the
/// new application has survived its startup grace period.</summary>
internal sealed class UpdateApplyEngine
{
    internal delegate Task<bool> WaitForExit(int processId, TimeSpan timeout, CancellationToken ct);
    internal delegate ILaunchedUpdateProcess? LaunchProcess(string executable, string workingDirectory);

    private static readonly JsonSerializerOptions PlanJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly WaitForExit _waitForExit;
    private readonly LaunchProcess _launch;
    private readonly TimeSpan _waitTimeout;
    private readonly TimeSpan _startupGrace;

    internal UpdateApplyEngine(
        WaitForExit waitForExit, LaunchProcess launch, TimeSpan waitTimeout, TimeSpan startupGrace)
    {
        _waitForExit = waitForExit;
        _launch = launch;
        _waitTimeout = waitTimeout;
        _startupGrace = startupGrace;
    }

    public static UpdateApplyEngine CreateDefault() => new(
        WaitForProcessExit,
        LaunchDefault,
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(10));

    public static async Task<UpdateApplyResult> RunAsync(
        string planPath, int waitingProcessId, CancellationToken ct = default)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<UpdatePlan>(await File.ReadAllTextAsync(planPath, ct), PlanJson)
                ?? throw new InvalidDataException("The update plan is empty.");
            return await CreateDefault().ApplyAsync(
                plan, Path.GetDirectoryName(Path.GetFullPath(planPath))!, waitingProcessId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new UpdateApplyResult(false, ex.Message);
        }
    }

    internal async Task<UpdateApplyResult> ApplyAsync(
        UpdatePlan plan, string stagingDirectory, int waitingProcessId, CancellationToken ct = default)
    {
        if (plan.SchemaVersion != 1)
            return new UpdateApplyResult(false, $"Unsupported update plan schema {plan.SchemaVersion}.");
        if (!Path.IsPathFullyQualified(plan.TargetDirectory) ||
            string.IsNullOrWhiteSpace(plan.RunnerFileName) ||
            plan.RunnerFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return new UpdateApplyResult(false, "The update plan does not name a valid installation.");
        foreach (var path in plan.UserData)
        {
            if (!IsSafeRelativePath(path))
                return new UpdateApplyResult(false, $"Unsafe user-data path '{path}'.");
        }

        ct.ThrowIfCancellationRequested();
        if (!await _waitForExit(waitingProcessId, _waitTimeout, ct))
            return new UpdateApplyResult(false, "SenderNG did not exit in time for the update.");

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.TargetDirectory));
        if (!Directory.Exists(target))
            return new UpdateApplyResult(false, $"The installation folder '{target}' does not exist.");

        var parent = Path.GetDirectoryName(target);
        if (string.IsNullOrWhiteSpace(parent))
            return new UpdateApplyResult(false, "The installation folder has no parent folder.");

        var candidate = Path.Combine(parent, ".senderng-update-candidate-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(parent, ".senderng-update-backup-" + Guid.NewGuid().ToString("N"));
        var swapped = false;
        var installed = false;
        try
        {
            BuildCandidate(plan, stagingDirectory, target, candidate);
            Directory.Move(target, backup);
            swapped = true;
            Directory.Move(candidate, target);
            installed = true;

            var launched = _launch(Path.Combine(target, plan.RunnerFileName), target)
                ?? throw new UpdateApplyException("The new version could not be started.");
            bool healthy;
            using (launched)
                healthy = await launched.StaysAliveAsync(_startupGrace, ct);
            if (!healthy)
                throw new UpdateApplyException("The new version exited during startup.");

            UpdateArchive.TryDeleteDirectory(backup);
            swapped = false;
            return new UpdateApplyResult(true, $"Updated to {plan.Version}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       UpdateApplyException or Win32Exception)
        {
            var rollbackProblem = RollBack(plan, target, backup, candidate, ref swapped, ref installed);
            return new UpdateApplyResult(false, ex.Message + rollbackProblem);
        }
        finally
        {
            UpdateArchive.TryDeleteDirectory(candidate);
        }
    }

    private string RollBack(
        UpdatePlan plan, string target, string backup, string candidate, ref bool swapped, ref bool installed)
    {
        try
        {
            if (installed)
            {
                var failed = Path.Combine(
                    Path.GetDirectoryName(target)!, ".senderng-update-failed-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, failed);
                installed = false;
                if (swapped)
                {
                    Directory.Move(backup, target);
                    swapped = false;
                }
                UpdateArchive.TryDeleteDirectory(failed);
                var relaunched = _launch(Path.Combine(target, plan.RunnerFileName), target);
                relaunched?.Dispose();
            }
            else if (swapped)
            {
                Directory.Move(backup, target);
                swapped = false;
            }
            return string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return $" The previous version could not be restored automatically: {ex.Message}";
        }
    }

    /// <summary>Builds the complete next installation without touching the current one.</summary>
    internal static void BuildCandidate(
        UpdatePlan plan, string stagingDirectory, string target, string candidate)
    {
        var payload = Path.Combine(stagingDirectory, "payload");
        UpdateArchive.CopyDirectory(Path.Combine(payload, "core"), candidate);

        foreach (var relative in plan.UserData)
            UpdateArchive.CopyEntry(target, candidate, relative);

        var modules = Path.Combine(candidate, "Modules");
        Directory.CreateDirectory(modules);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in plan.InstalledPlugins)
        {
            var pluginPayload = Path.Combine(payload, "plugins", id);
            if (!Directory.Exists(pluginPayload))
                throw new InvalidDataException($"The staged payload for plugin {id} is missing.");
            foreach (var child in Directory.EnumerateFileSystemEntries(pluginPayload))
                replaced.Add(Path.GetFileName(child));
            UpdateArchive.CopyDirectory(pluginPayload, modules);
        }

        var oldModules = Path.Combine(target, "Modules");
        if (!Directory.Exists(oldModules))
            return;
        foreach (var child in Directory.EnumerateFileSystemEntries(oldModules))
        {
            var name = Path.GetFileName(child);
            if (IsCoreModuleEntry(name) || replaced.Contains(name))
                continue;

            var destination = Path.Combine(modules, name);
            if (Directory.Exists(child))
            {
                if (!Directory.Exists(destination))
                    UpdateArchive.CopyDirectory(child, destination);
            }
            else if (File.Exists(child) && !File.Exists(destination))
            {
                UpdateArchive.CopyFile(child, destination, overwrite: false);
            }
        }
    }

    private static bool IsCoreModuleEntry(string name)
    {
        if (name is "SenderNG.Modules.Common" or "SenderNG.Modules.Common.Render")
            return true;
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
               (name.Equals("SenderNG.Modules.Common.dll", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("SenderNG.Modules.Common.Render.dll", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Silk.NET.", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            return false;
        return !path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or "..");
    }

    private static async Task<bool> WaitForProcessExit(int processId, TimeSpan timeout, CancellationToken ct)
    {
        if (processId <= 0)
            return true;
        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return true;
        }

        using (process)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    private static ILaunchedUpdateProcess? LaunchDefault(string executable, string workingDirectory)
    {
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        });
        return process is null ? null : new LaunchedProcess(process);
    }

    private sealed class LaunchedProcess(Process process) : ILaunchedUpdateProcess
    {
        public async Task<bool> StaysAliveAsync(TimeSpan grace, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(grace);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return true;
            }
        }

        public void Dispose() => process.Dispose();
    }

    private sealed class UpdateApplyException(string message) : Exception(message);
}
