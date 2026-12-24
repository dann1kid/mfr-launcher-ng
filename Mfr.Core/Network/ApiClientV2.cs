using System.Net;
using System.Net.Http.Json;
using Mfr.Core.Exceptions;
using Mfr.Protocol;
using Mfr.Protocol.Dto;

namespace Mfr.Core.Network;

public readonly record struct LineVersion(string? Id, LineVersionState State);

public enum LineVersionState
{
    Found,
    NoSuchLine,
    NothingYet,
}

public sealed class ApiClientV2
{
    private const int MaxRetries = 5;

    private readonly HttpClient _client;

    public ApiClientV2(HttpClient client, string ruAddress, string euAddress)
    {
        _client = client;
        RuBase = $"https://{ruAddress}";
        EuBase = $"https://{euAddress}";
    }

    public string RuBase { get; }

    public string EuBase { get; }

    public string Base(Region region) => region == Region.RU ? RuBase : EuBase;

    /// <summary>Значение os для запросов: словарь контракта по фактической платформе.</summary>
    public static string Os => OperatingSystem.IsWindows() ? "WINDOWS"
        : OperatingSystem.IsMacOS() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "MAC_OS_ARM"
        : OperatingSystem.IsMacOS() ? "MAC_OS_X64"
        : System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "LINUX_ARM"
        : "LINUX_X64";

    public void SetClientId(Guid clientId)
    {
        _client.DefaultRequestHeaders.Remove("X-Client-ID");
        _client.DefaultRequestHeaders.Add("X-Client-ID", clientId.ToString("D"));
    }

    public Task<IReadOnlyList<string>> GetChannels(Region region, CancellationToken ct = default) =>
        GetAsync<ChannelList>($"{Base(region)}/v2/game/channels?os={Os}", ct)
            .ContinueWith(t => (IReadOnlyList<string>)t.Result.Channels.Select(c => c.Id).ToList(), ct);

    public async Task<LineVersion> GetGameVersion(string line, Region region, CancellationToken ct = default)
    {
        var response = await GetWithRetriesAsync($"{Base(region)}/v2/game/{Uri.EscapeDataString(line)}/version?os={Os}", ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            var version = await response.Content.ReadFromJsonAsync<VersionId>(cancellationToken: ct).ConfigureAwait(false);
            return new LineVersion(version?.Id, LineVersionState.Found);
        }
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound => new LineVersion(null, LineVersionState.NoSuchLine),
            HttpStatusCode.ServiceUnavailable => new LineVersion(null, LineVersionState.NothingYet),
            _ => throw new ServerConnectionException($"HTTP {(int)response.StatusCode} от /v2/game/version"),
        };
    }

    public Task<GameSchemaResponse> GetGameFiles(string version, Region region, CancellationToken ct = default) =>
        GetAsync<GameSchemaResponse>(
            $"{Base(region)}/v1/game/files?os={Os}&version={Uri.EscapeDataString(version)}&region={region}", ct);

    public async Task<string?> GetLauncherVersion(Region region, CancellationToken ct = default)
    {
        using var response = await GetWithRetriesAsync($"{Base(region)}/v3/launcher/version?os={Os}", ct, retryTimeout: true).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<VersionId>(cancellationToken: ct).ConfigureAwait(false))?.Id;
    }

    public Task<LauncherDistributionResponse> GetLauncherFiles(string version, Region region, CancellationToken ct = default) =>
        GetAsync<LauncherDistributionResponse>(
            $"{Base(region)}/v3/launcher/files?os={Os}&version={Uri.EscapeDataString(version)}&region={region}", ct, distribution: true);

    /// <summary>Latency of a region in ms, or null when unreachable (5s timeouts).</summary>
    public async Task<int?> PingAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await _client.GetAsync($"{baseUrl}/ping", timeout.Token).ConfigureAwait(false);
            watch.Stop();
            return response.IsSuccessStatusCode ? (int)watch.ElapsedMilliseconds : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>Chooses the fastest reachable region, preferring RU on ties.</summary>
    public async Task<Region> ChooseRegionAsync(CancellationToken ct = default)
    {
        var ru = PingAsync(RuBase, ct);
        var eu = PingAsync(EuBase, ct);
        await Task.WhenAll(ru, eu).ConfigureAwait(false);
        return eu.Result is { } euMs && (ru.Result is null || euMs < ru.Result.Value) ? Region.EU : Region.RU;
    }

    /// <summary>БТ-10.6: живы ли регионы — отвечает ли список каналов обоих параллельно:
    /// фронт может держать /ping при лежащем API, а клиенту нужен именно API.</summary>
    public async Task<(bool RuAlive, bool EuAlive)> ProbeRegionsAsync(CancellationToken ct = default)
    {
        var ru = TryGetChannelsAsync(Region.RU, ct);
        var eu = TryGetChannelsAsync(Region.EU, ct);
        await Task.WhenAll(ru, eu).ConfigureAwait(false);
        return (ru.Result, eu.Result);
    }

    private async Task<bool> TryGetChannelsAsync(Region region, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await _client
                .GetAsync($"{Base(region)}/v2/game/channels?os={Os}", timeout.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException)
        {
            return false;
        }
    }

    private async Task<T> GetAsync<T>(string url, CancellationToken ct, bool distribution = false)
    {
        using var response = await GetWithRetriesAsync(url, ct, retryTimeout: distribution, retry503: distribution).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ServerConnectionException($"HTTP {(int)response.StatusCode} от {url}");
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false)
            ?? throw new ServerConnectionException($"Пустой ответ от {url}");
    }

    private async Task<HttpResponseMessage> GetWithRetriesAsync(string url, CancellationToken ct, bool retryTimeout = false, bool retry503 = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await _client.GetAsync(url, ct).ConfigureAwait(false);
                // 503 "nothing published yet" is a legitimate answer for version lookups,
                // everything else >=500 retries
                if ((int)response.StatusCode >= 500 && (retry503 || response.StatusCode != HttpStatusCode.ServiceUnavailable) && attempt < MaxRetries)
                {
                    response.Dispose();
                    await Task.Delay(Backoff.Delay(attempt), ct).ConfigureAwait(false);
                    continue;
                }
                return response;
            }
            catch (Exception exception) when (attempt < MaxRetries && !ct.IsCancellationRequested &&
                (exception is HttpRequestException or IOException ||
                 retryTimeout && exception is OperationCanceledException { InnerException: TimeoutException }))
            {
                await Task.Delay(Backoff.Delay(attempt), ct).ConfigureAwait(false);
            }
        }
    }
}
