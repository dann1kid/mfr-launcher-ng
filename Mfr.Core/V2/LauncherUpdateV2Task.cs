using Mfr.Core.Platform;
using Mfr.Core.Tasks;

namespace Mfr.Core.V2;

/// <summary>
/// Сравнение версий по числовым октетам (БТ-9, правило 2): обновление предлагается,
/// только когда версия сервера СТРОГО больше своей. Неразборчивая строка не предлагается.
/// </summary>
public static class LauncherVersions
{
    public static bool IsStrictlyGreater(string? server, string? current)
    {
        const string snapshot = "-SNAPSHOT";
        if (current?.EndsWith(snapshot, StringComparison.Ordinal) == true)
            current = current[..^snapshot.Length];
        if (TryParse(server, out var serverParts) && TryParse(current, out var currentParts))
        {
            for (var i = 0; i < Math.Max(serverParts.Length, currentParts.Length); i++)
            {
                var serverPart = i < serverParts.Length ? serverParts[i] : 0;
                var currentPart = i < currentParts.Length ? currentParts[i] : 0;
                if (serverPart != currentPart)
                {
                    return serverPart > currentPart;
                }
            }
        }
        return false;
    }

    private static bool TryParse(string? version, out int[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(version)) return false;
        var pieces = version.Split('.');
        if (pieces.Length < 2) return false;
        var parsed = new int[pieces.Length];
        for (var i = 0; i < pieces.Length; i++)
        {
            if (!int.TryParse(pieces[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out parsed[i])) return false;
        }
        parts = parsed;
        return true;
    }
}

/// <summary>
/// Самообновление по БТ-9.2 и БТ-9.3.
/// </summary>
public sealed class LauncherUpdateV2Task(LauncherServicesV2 services, IPlatformSelfUpdate installer)
    : LauncherTask<object?, object?>(services.Core)
{
    protected override async Task<object?> Action(object? parameters, CancellationToken ct)
    {
        Describe("Подготовка к обновлению клиента");
        var region = services.Region;
        var version = await services.CheckLauncherAsync(region, ct).ConfigureAwait(false);
        if (version is null || !LauncherVersions.IsStrictlyGreater(version, Services.Options.Version))
            throw new InvalidOperationException("Новая версия лаунчера больше недоступна");

        var files = await services.Api.GetLauncherFiles(version, region, ct).ConfigureAwait(false);
        if (files.Size <= 0 || files.Sha256 is not { Length: 64 } || !files.Sha256.All(char.IsAsciiHexDigit)
            || !Uri.TryCreate(files.Host, UriKind.Absolute, out var host) || host.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(files.LauncherStorage))
            throw new InvalidOperationException("Некорректное описание обновления лаунчера");

        var tempFile = Path.Combine(AppContext.BaseDirectory, $"launcher-{Guid.NewGuid():N}.tmp");
        try
        {
            Describe("Скачивание обновления");
            await services.Downloader.DownloadToFileAsync(files.Host, files.LauncherStorage, tempFile, ct,
                Convert.FromHexString(files.Sha256)).ConfigureAwait(false);
            if (new FileInfo(tempFile).Length != files.Size)
                throw new InvalidOperationException("Размер обновления лаунчера не совпадает");

            Describe("Установка обновления");
            Report(100);
            ct.ThrowIfCancellationRequested();
            installer.ReplaceAndRestart(tempFile);
            return null;
        }
        finally
        {
            foreach (var path in new[] { tempFile, tempFile + ".part" })
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
