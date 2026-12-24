using System.Diagnostics;
using Mfr.Core.Platform;

namespace Mfr.Platform.Linux;

public sealed class LinuxSelfUpdate : IPlatformSelfUpdate
{
    public void ReplaceAndRestart(string downloadedExePath)
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить путь клиента");
        if (Path.GetFileNameWithoutExtension(executablePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для самообновления нужен самостоятельный лаунчер");

        var oldPath = executablePath + ".old";
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(downloadedExePath, File.GetUnixFileMode(executablePath));
        File.Replace(downloadedExePath, executablePath, oldPath);
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(executablePath)!,
                ArgumentList = { "--after-update" },
            }) ?? throw new InvalidOperationException("Не удалось перезапустить лаунчер");
        }
        catch
        {
            File.Move(oldPath, executablePath, overwrite: true);
            throw;
        }
        Environment.Exit(0);
    }
}
