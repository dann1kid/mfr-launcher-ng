namespace Mfr.Platform.Linux;

public sealed class LinuxSelfUpdate : LauncherProcess
{
    protected override void PrepareExecutable(string path, string original)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(path, File.GetUnixFileMode(original));
    }
}
