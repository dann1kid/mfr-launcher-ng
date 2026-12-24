using Mfr.Core.Platform;

namespace Mfr.Platform.Windows;

public sealed class WindowsSelfUpdate : IPlatformSelfUpdate
{
    public void ReplaceAndRestart(string downloadedExePath)
    {
        var executablePath = LauncherProcess.GetExecutablePath();
        var oldPath = executablePath + ".old";
        File.Move(executablePath, oldPath, overwrite: true);
        try
        {
            File.Move(downloadedExePath, executablePath);
            LauncherProcess.Restart(executablePath);
        }
        catch
        {
            File.Move(oldPath, executablePath, overwrite: true);
            throw;
        }
    }
}
