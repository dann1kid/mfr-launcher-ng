using System.Diagnostics;
using Mfr.Core.Platform;

namespace Mfr.Platform.Windows;

public sealed class WindowsSelfUpdate : IPlatformSelfUpdate
{
    public void ReplaceAndRestart(string downloadedExePath)
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить путь клиента");
        if (Path.GetFileNameWithoutExtension(executablePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для самообновления нужен самостоятельный лаунчер");

        var oldPath = executablePath + ".old";
        File.Move(executablePath, oldPath, overwrite: true);
        try
        {
            File.Move(downloadedExePath, executablePath);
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
