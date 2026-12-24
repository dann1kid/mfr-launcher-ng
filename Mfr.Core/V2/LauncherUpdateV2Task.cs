using Mfr.Core.Exceptions;
using Mfr.Core.Network;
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
            await DownloadAsync(files, tempFile, hash, ct).ConfigureAwait(false);
            if (new FileInfo(tempFile).Length != files.Size)
                throw new InvalidOperationException("Размер обновления лаунчера не совпадает");

            Describe("Установка обновления");
            Report(100);
            ct.ThrowIfCancellationRequested();
            installer.ReplaceAndRestart(tempFile, hash, ct);
            return null;
        }
        finally
        {
            TryDelete(tempFile);
            TryDelete(tempFile + ".part");
        }
    }

    private async Task DownloadAsync(LauncherDistributionResponse files, string path, byte[] hash, CancellationToken ct)
    {
        const int maxAttempts = 5;
        long received = 0;
        void OnBytes(long count)
        {
            received += count;
            int percent = (int)Math.Min(99, received * 100.0 / files.Size);
            if (percent != Progress) Report(percent);
        }

        for (var attempt = 1; ; attempt++)
        {
            // При ответе 206 загрузчик сам сообщает смещение, при 200 начинает с нуля.
            received = 0;
            services.Downloader.ProgressBytes += OnBytes;
            try
            {
                await services.Downloader.DownloadToFileAsync(files.Host, files.LauncherStorage, path, ct, hash)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (IsTransient(error))
            {
                ct.ThrowIfCancellationRequested();
                if (attempt == maxAttempts)
                    throw new DownloadFileException("Не удалось скачать обновление. Проверьте соединение и повторите попытку.", error);
            }
            finally
            {
                services.Downloader.ProgressBytes -= OnBytes;
            }
            await Task.Delay(Backoff.Delay(attempt), ct).ConfigureAwait(false);
        }
    }

    private static bool IsTransient(Exception error) => error is
        DownloadFileException { StatusCode: >= 500 and <= 599 } or
        HttpRequestException or IOException or DownloadStalledException or
        OperationCanceledException { InnerException: TimeoutException };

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
