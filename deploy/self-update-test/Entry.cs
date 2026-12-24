using System.Security.Cryptography;
using Mfr.Launcher;

internal static class Entry
{
    // БТ-9.4: вместо окна запускаем установку. Процессы и блокировка папки настоящие.
    public static void Main(string[] args)
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        Program.Run(args, () =>
        {
            if (App.UpdateError is { } error)
            {
                File.WriteAllText("failure", error);
                return;
            }
            if (args.Contains("--after-update"))
            {
                if (File.Exists("fail-start")) Environment.Exit(7);
                if (File.Exists("delay-start"))
                {
                    if (SpinWait.SpinUntil(() => File.Exists("failure"), TimeSpan.FromSeconds(90)))
                        File.WriteAllText("late", App.BuildVersion);
                    return;
                }
                PlatformServices.SelfUpdate.ConfirmStartupAsync().GetAwaiter().GetResult();
                File.WriteAllText("started", App.BuildVersion);
                return;
            }

            PlatformServices.SelfUpdate.ConfirmStartupAsync().GetAwaiter().GetResult();
            var path = Environment.ProcessPath!;
            var original = SHA256.HashData(File.ReadAllBytes(path));
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                if (!SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(original))
                    File.WriteAllText("replaced-before-exit", "Ошибка БТ-9.4");
            };
            var staged = Path.GetFullPath("launcher-0123456789abcdef0123456789abcdef.tmp");
            File.Move("next", staged);
            PlatformServices.SelfUpdate.ReplaceAndRestart(staged, SHA256.HashData(File.ReadAllBytes(staged)), CancellationToken.None);
            throw new InvalidOperationException("Процесс не завершился");
        });
    }
}
