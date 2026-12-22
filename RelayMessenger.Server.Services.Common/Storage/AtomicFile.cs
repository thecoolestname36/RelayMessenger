using System.Text;

namespace RelayMessenger.Server.Services.Common.Storage;

/// <summary>How every state file is written: whole or not at all, also when the machine stops halfway.</summary>
public static class AtomicFile
{
    /// <summary>
    /// Replaces the file through a temporary file and a rename. A new file is readable by its owner only; an existing one
    /// keeps its mode, and one that is not writable is left alone.
    /// </summary>
    public static void Write(string path, string text)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        var exists = File.Exists(path);
        if (exists) new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose(); // a rename would replace a read-only file
        var temp = path + ".tmp";
        File.Delete(temp); // a leftover would keep its own mode
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            if (exists && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
