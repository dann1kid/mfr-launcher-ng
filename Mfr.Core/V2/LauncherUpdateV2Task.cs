using Mfr.Core.Platform;
using Mfr.Core.Tasks;
using Mfr.Protocol.Dto;

namespace Mfr.Core.V2;

public sealed class LauncherUpdateV2Task(LauncherServicesV2 services, IPlatformSelfUpdate installer)
    : LauncherTask<object?, object?>(services.Core)
{
    protected override async Task<object?> Action(object? parameters, CancellationToken ct)
    {
        Describe("Подготовка к обновлению клиента");
        var region = services.Region;
        var version = await services.GetLauncherUpdateAsync(region, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Новая версия лаунчера больше недоступна");

        var files = await services.Api.GetLauncherFiles(version, region, ct).ConfigureAwait(false);
        var hash = ValidateDistribution(files);

        var tempFile = Path.Combine(AppContext.BaseDirectory, $"launcher-{Guid.NewGuid():N}.tmp");
        try
        {
            Describe("Скачивание обновления");
            await services.Downloader.DownloadToFileAsync(files.Host, files.LauncherStorage, tempFile, ct, hash).ConfigureAwait(false);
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
            TryDelete(tempFile);
            TryDelete(tempFile + ".part");
        }
    }

    private static byte[] ValidateDistribution(LauncherDistributionResponse files)
    {
        if (files.Size <= 0 || string.IsNullOrWhiteSpace(files.LauncherStorage)
            || !Uri.TryCreate(files.Host, UriKind.Absolute, out var host) || host.Scheme != Uri.UriSchemeHttps
            || files.Sha256 is not { Length: 64 } || !files.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Некорректное описание обновления лаунчера");

        return Convert.FromHexString(files.Sha256);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
