using System.Diagnostics;

namespace Mfr.Platform;

internal static class LauncherProcess
{
    internal static string GetExecutablePath()
    {
        var path = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить путь клиента");
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для самообновления нужен самостоятельный лаунчер");

        return path;
    }

    internal static void Restart(string executablePath)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            ArgumentList = { "--after-update" },
        }) ?? throw new InvalidOperationException("Не удалось перезапустить лаунчер");

        Environment.Exit(0);
    }
}
