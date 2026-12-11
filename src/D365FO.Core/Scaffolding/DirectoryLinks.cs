using System.Diagnostics;

namespace D365FO.Core.Scaffolding;

/// <summary>Directory links: how a model kept in a source folder is made visible in PackagesLocalDirectory.</summary>
public static class DirectoryLinks
{
    /// <summary>
    /// Make <paramref name="link"/> point at <paramref name="target"/>. On Windows a junction, which
    /// needs no privilege (a symbolic link needs Developer Mode or an elevated shell); elsewhere a
    /// symbolic link. Null on success, or the reason it failed.
    /// </summary>
    public static string? Create(string link, string target)
    {
        if (Directory.Exists(link) || File.Exists(link)) return $"{link} exists already.";
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(link, target);
                return null;
            }
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/c", "mklink", "/J", link, target },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            var error = mklink.StandardError.ReadToEnd();
            mklink.WaitForExit();
            return mklink.ExitCode == 0 && Directory.Exists(link) ? null : $"mklink /J failed: {error.Trim()}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return ex.Message;
        }
    }
}
