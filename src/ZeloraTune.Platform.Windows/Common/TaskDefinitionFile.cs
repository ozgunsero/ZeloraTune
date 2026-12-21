// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// Temporary Task Scheduler XML for <c>schtasks /Create /XML</c>. The file is written into the admin-only protected
/// data folder, never <c>%TEMP%</c>: between writing and <c>schtasks</c> reading it, a non-elevated process could
/// otherwise swap in its own definition and get a task registered that runs with highest privileges.
/// </summary>
internal sealed class TaskDefinitionFile : IAsyncDisposable
{
    private TaskDefinitionFile(string path) => Path = path;

    public string Path { get; }

    public static async Task<TaskDefinitionFile> CreateAsync(string protectedRoot, string xml, CancellationToken cancellationToken)
    {
        var directory = System.IO.Path.Combine(protectedRoot, "Temp");
        Directory.CreateDirectory(directory); // inherits the protected ACL of the root
        var path = System.IO.Path.Combine(directory, $"task-{Guid.NewGuid():N}.xml");

        // CreateNew: never reuse a file that already exists. Task Scheduler expects UTF-16 for /XML imports.
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using (stream.ConfigureAwait(false))
        {
            var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray();
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        return new TaskDefinitionFile(path);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            File.Delete(Path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }
}
