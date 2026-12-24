using Mfr.Core.Network;
using Mfr.Protocol.Dto;
using Mfr.Core.Tasks;

namespace Mfr.Core.V2;

public sealed class LauncherServicesV2(LauncherServices core, ApiClientV2 api, HttpFileDownloader downloader)
{
    public LauncherServices Core { get; } = core;
    public ApiClientV2 Api { get; } = api;
    public HttpFileDownloader Downloader { get; } = downloader;
    public Region Region { get; set; }

    private readonly SemaphoreSlim _launcherCheck = new(1, 1);
    internal event Action<string?, bool>? LauncherChecked;

    // БТ-9.1: опрос и повторная проверка по кнопке обновляют одно состояние.
    internal async Task<string?> GetLauncherUpdateAsync(Region region, CancellationToken ct)
    {
        await _launcherCheck.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var version = await Api.GetLauncherVersion(region, ct).ConfigureAwait(false);
            var available = LauncherVersions.IsStrictlyGreater(version, Core.Options.Version);
            LauncherChecked?.Invoke(version, available);
            return available ? version : null;
        }
        finally
        {
            _launcherCheck.Release();
        }
    }
}
