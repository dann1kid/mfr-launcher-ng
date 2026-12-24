using System.Diagnostics;
using System.Security.Cryptography;
using Mfr.Core.Platform;

namespace Mfr.Platform;

public abstract class LauncherProcess : IPlatformUpdateHost
{
    private static string Executable => Environment.ProcessPath
        ?? throw new InvalidOperationException("Не удалось определить путь клиента");

    protected abstract void PrepareExecutable(string path, string original);

    // Исполняемый файл single-file остаётся источником библиотек до выхода процесса.
    // Копия текущей версии умеет завершить установку даже при смене формата аргументов в новой.
    public void ReplaceAndRestart(string downloadedExePath, byte[] sha256, CancellationToken ct)
    {
        var target = Executable;
        if (Path.GetFileNameWithoutExtension(target).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Для самообновления нужен самостоятельный лаунчер");

        var helper = downloadedExePath + ".helper.exe";
        var ready = downloadedExePath + ".ready";
        ct.ThrowIfCancellationRequested();
        try
        {
            File.Copy(target, helper);
            ct.ThrowIfCancellationRequested();
            PrepareExecutable(helper, target);
            using var child = Start(helper, "--apply-update", Environment.ProcessId.ToString(),
                Path.GetFileName(target), Convert.ToHexString(sha256));

            var watch = Stopwatch.StartNew();
            while (!File.Exists(ready))
            {
                ct.ThrowIfCancellationRequested();
                if (child.WaitForExit(50) || watch.Elapsed > TimeSpan.FromSeconds(30))
                    throw new InvalidOperationException("Не удалось запустить установщик обновления");
            }
            ct.ThrowIfCancellationRequested();
            File.WriteAllText(downloadedExePath + ".commit", "");
        }
        catch
        {
            TryDelete(ready);
            TryDelete(helper);
            throw;
        }
        Environment.Exit(0);
    }

    public void ApplyUpdate(string[] args, Func<bool> acquireInstance, Action releaseInstance)
    {
        const string suffix = ".helper.exe";
        var helper = Executable;
        if (args is not ["--apply-update", var pid, var name, var hash] ||
            !int.TryParse(pid, out int parentId) || !helper.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            !IsStagedFile(Path.GetFileName(helper)[..^suffix.Length]) ||
            string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or ".." ||
            name.Contains(':') || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Неверные параметры обновления");

        var staged = helper[..^suffix.Length];
        var target = Path.Combine(AppContext.BaseDirectory, name);
        using var parent = Process.GetProcessById(parentId);
        var ready = staged + ".ready";
        var commit = staged + ".commit";
        File.WriteAllText(ready, "");
        var waiting = Stopwatch.StartNew();
        while (!parent.WaitForExit(100))
        {
            if (!File.Exists(ready) || !File.Exists(staged)) return;
            if (waiting.Elapsed > TimeSpan.FromSeconds(60))
                throw new TimeoutException("Лаунчер не завершился. Повторите обновление.");
        }
        if (!File.Exists(commit)) return;
        File.Delete(commit);
        if (!acquireInstance())
            throw new InvalidOperationException("Лаунчер ещё работает. Закройте его и повторите обновление.");

        // Пока ждали, пользователь мог запустить другую копию или изменить файлы.
        if (!Digest(target).Equals(Digest(helper)) || !Digest(staged).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Файлы изменились во время обновления");

        PrepareExecutable(staged, target);
        var backup = staged + ".backup";
        File.Replace(staged, target, backup);
        Process launched;
        try
        {
            launched = Start(target, "--after-update", Path.GetFileName(staged));
        }
        catch
        {
            File.Move(backup, target, overwrite: true);
            throw;
        }

        using (launched)
        {
            releaseInstance();
            // До появления окна запуск может сорваться при распаковке single-file.
            // Не подменяем файл живого процесса даже при долгом старте.
            var startup = Stopwatch.StartNew();
            while (File.Exists(ready))
            {
                if (launched.WaitForExit(100) && File.Exists(ready))
                {
                    if (acquireInstance())
                        File.Move(backup, target, overwrite: true);
                    throw new InvalidOperationException("Новая версия завершилась до открытия окна.");
                }
                if (startup.Elapsed > TimeSpan.FromSeconds(60) && File.Exists(ready))
                    throw new TimeoutException("Новая версия не подтвердила запуск за минуту. " +
                        "Проверьте, открылось ли окно лаунчера. Если процесс завис, завершите его. " +
                        $"Копия прежнего файла сохранена рядом с лаунчером под именем {Path.GetFileName(backup)}.");
            }
        }
        TryDelete(backup);
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static Process Start(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path) { WorkingDirectory = AppContext.BaseDirectory };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить лаунчер");
    }

    private static bool IsStagedFile(string name) =>
        name.StartsWith("launcher-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
        name.Length == 45 && Guid.TryParseExact(name.AsSpan(9, 32), "N", out _);

    public async Task ConfirmStartupAsync()
    {
        try
        {
            if (Environment.GetCommandLineArgs() is [_, "--after-update", var name] && IsStagedFile(name))
            {
                var ready = Path.Combine(AppContext.BaseDirectory, name + ".ready");
                File.Delete(ready);
            }

            foreach (var path in Directory.GetFiles(AppContext.BaseDirectory, "launcher-*.tmp*"))
            {
                var file = Path.GetFileName(path);
                if (file.Length < 45 || !IsStagedFile(file[..45])) continue;
                if (file[45..] is ".helper.exe")
                {
                    // На Windows установщик может ещё завершать работу.
                    for (int i = 0; i < 10 && File.Exists(path); i++)
                    {
                        TryDelete(path);
                        if (File.Exists(path)) await Task.Delay(50).ConfigureAwait(false);
                    }
                }
                else if (file[45..] is "" or ".part" or ".ready" or ".commit" or ".backup")
                    TryDelete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
