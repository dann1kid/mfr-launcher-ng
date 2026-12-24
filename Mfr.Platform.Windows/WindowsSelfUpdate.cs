namespace Mfr.Platform.Windows;

public sealed class WindowsSelfUpdate : LauncherProcess
{
    protected override void PrepareExecutable(string path, string original)
    {
        // На Windows файл запускается без изменения режима доступа.
    }
}
