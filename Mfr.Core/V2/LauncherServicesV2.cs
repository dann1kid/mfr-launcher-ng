using Mfr.Core.Network;
using Mfr.Protocol.Dto;
using Mfr.Core.Tasks;

namespace Mfr.Core.V2;

/// <summary>
/// Composition root for the v2 stack: the v1
/// services stay available through Core for option/schema tasks that the dev
/// client also reuses via the schema bridge.
/// </summary>
public sealed class LauncherServicesV2
{
    public LauncherServicesV2(LauncherServices core, ApiClientV2 api, HttpFileDownloader downloader)
    {
        Core = core;
        Api = api;
        Downloader = downloader;
    }

    public LauncherServices Core { get; }

    public ApiClientV2 Api { get; }

    public HttpFileDownloader Downloader { get; }

    public Region Region { get; set; }

    private readonly SemaphoreSlim _launcherCheck = new(1, 1);
    internal event Action<string?>? LauncherChecked;

    // БТ-9.1: опрос и повторная проверка по кнопке обновляют одно состояние.
    internal async Task<string?> CheckLauncherAsync(Region region, CancellationToken ct)
    {
        await _launcherCheck.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var version = await Api.GetLauncherVersion(region, ct).ConfigureAwait(false);
            LauncherChecked?.Invoke(version);
            return version;
        }
        finally
        {
            _launcherCheck.Release();
        }
    }
}
