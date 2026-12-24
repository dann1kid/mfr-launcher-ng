using Mfr.Core.Platform;

namespace Mfr.Platform.Linux;

public sealed class LinuxSelfUpdate : IPlatformSelfUpdate
{
    public void ReplaceAndRestart(string downloadedExePath)
    {
        var executablePath = LauncherProcess.GetExecutablePath();
        var oldPath = executablePath + ".old";
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(downloadedExePath, File.GetUnixFileMode(executablePath));
        File.Replace(downloadedExePath, executablePath, oldPath);
        try
        {
            LauncherProcess.Restart(executablePath);
        }
        catch
        {
            File.Move(oldPath, executablePath, overwrite: true);
            throw;
        }
    }
}
