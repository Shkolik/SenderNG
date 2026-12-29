/*
 * UpdateArchive.cs - safe update archive extraction and file preservation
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

using System.IO.Compression;

namespace SenderNG.Services.Updates;

internal static class UpdateArchive
{
    /// <summary>Extracts a release zip after checking that every entry sits under its
    /// expected top-level directory. The top directory itself is stripped.</summary>
    public static void ExtractZipRoot(string zipPath, string expectedRoot, string destination)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Contains(':'))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' is absolute.");

            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                continue;
            if (segments[0] != expectedRoot)
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' is not under '{expectedRoot}/'.");
            if (segments.Skip(1).Any(s => s is "." or ".."))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' contains a parent path.");
            if (segments.Length == 1)
                continue;

            var destinationPath = Path.GetFullPath(
                Path.Combine([root, .. segments.Skip(1).ToArray()]));
            if (!destinationPath.StartsWith(prefix, comparison))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes its destination.");
            if (!seen.Add(destinationPath))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' appears more than once.");

            var isDirectory = normalized.EndsWith('/');
            if (!OperatingSystem.IsWindows())
            {
                var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixType == 0xA000)
                    throw new InvalidDataException($"Archive entry '{entry.FullName}' is a symbolic link.");
            }

            if (isDirectory)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            using (var input = entry.Open())
            using (var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);

            if (!OperatingSystem.IsWindows())
            {
                var mode = (UnixFileMode)((entry.ExternalAttributes >> 16) & 0x1FF);
                if (mode != 0)
                    File.SetUnixFileMode(destinationPath, mode);
            }
        }
    }

    public static void CopyEntry(string sourceRoot, string destinationRoot, string relative)
    {
        var source = Path.Combine(sourceRoot, relative);
        var destination = Path.Combine(destinationRoot, relative);
        if (Directory.Exists(source))
        {
            CopyDirectory(source, destination);
        }
        else if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CopyFile(source, destination, overwrite: true);
        }
    }

    public static void CopyDirectory(string source, string destination, bool overwrite = true)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destinationFile = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            CopyFile(file, destinationFile, overwrite);
        }
    }

    public static void CopyFile(string source, string destination, bool overwrite)
    {
        File.Copy(source, destination, overwrite);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(source);
            File.SetUnixFileMode(destination, mode);
        }
    }

    public static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;
        File.SetUnixFileMode(path,
            File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
