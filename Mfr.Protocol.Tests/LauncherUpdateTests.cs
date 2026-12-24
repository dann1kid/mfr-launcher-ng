using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Mfr.Core.Exceptions;
using Mfr.Core.Network;
using Mfr.Core.Options;
using Mfr.Core.Platform;
using Mfr.Core.Tasks;
using Mfr.Core.V2;
using Mfr.Protocol.Dto;
using Xunit;

namespace Mfr.Protocol.Tests;

public sealed class LauncherUpdateTests : HttpMessageHandler, IPlatformSelfUpdate
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly LauncherServices _core;
    private readonly LauncherServicesV2 _services;
    private readonly HttpClient _http;
    private readonly List<HttpRequestMessage> _requests = [];
    private readonly byte[] _binary = [77, 90, .. new byte[2048]];
    private string? _version = "4.0.0.1";
    private byte[]? _installed;
    private CancellationTokenSource? _cancel;
    private Func<HttpRequestMessage, HttpResponseMessage>? _download;
    private bool _metadataUnavailable;
    private bool _timeout;
    private bool _wrongSize;
    private bool _wrongHash;

    public LauncherUpdateTests()
    {
        _core = new LauncherServices(new LauncherOptions { Version = "4.0.0-SNAPSHOT" },
            Path.Combine(_root, "launcher.db"), _root, iniPath: Path.Combine(_root, "launcher.ini"));
        _http = new HttpClient(this, disposeHandler: false);
        var api = new ApiClientV2(_http, "api.test", "api2.test");
        api.SetClientId(_core.Options.ClientId);
        _services = new LauncherServicesV2(_core, api, new HttpFileDownloader(_http)) { Region = Region.EU };
    }

    protected override void Dispose(bool disposing)
    {
        _http.Dispose();
        _core.Dispose();
        Directory.Delete(_root, recursive: true);
        base.Dispose(disposing);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        _requests.Add(request);
        if (request.RequestUri!.AbsolutePath == "/client") _cancel?.Cancel();
        if (request.RequestUri.AbsolutePath == "/v3/launcher/version" && _timeout)
        {
            _timeout = false;
            throw new TaskCanceledException("Timeout", new TimeoutException());
        }
        if (request.RequestUri.AbsolutePath == "/v3/launcher/files" && _metadataUnavailable)
        {
            _metadataUnavailable = false;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
        return Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/ping" => new HttpResponseMessage(HttpStatusCode.OK),
            "/v2/game/channels" => Json(new { channels = Array.Empty<string>() }),
            "/v3/launcher/version" => _version is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json(new { id = _version }),
            "/v3/launcher/files" => Json(new { host = "https://cdn.test", launcher_storage = "client",
                size = _binary.Length + (_wrongSize ? 1 : 0),
                sha256 = _wrongHash ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(_binary)) }),
            "/client" => _download?.Invoke(request) ?? new HttpResponseMessage { Content = new ByteArrayContent(_binary) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
    }

    private static HttpResponseMessage Json(object body) => new() { Content = JsonContent.Create(body) };

    void IPlatformSelfUpdate.ReplaceAndRestart(string downloadedExePath, byte[] sha256, CancellationToken ct) => _installed = File.ReadAllBytes(downloadedExePath);

    [Fact] // БТ-10.1, БТ-9.2
    public async Task VersionTimeoutAndDistributionUnavailableAreRetried()
    {
        _timeout = _metadataUnavailable = true;
        await new LauncherUpdateV2Task(_services, this).Execute(null);
        Assert.Equal(2, _requests.Count(r => r.RequestUri!.AbsolutePath == "/v3/launcher/version"));
        Assert.Equal(2, _requests.Count(r => r.RequestUri!.AbsolutePath == "/v3/launcher/files"));
        Assert.Equal(_binary, _installed);
    }

    [Fact] // БТ-9.6, БТ-10.1
    public async Task GatewayErrorIsRetriedAndProgressTracksBytes()
    {
        var attempts = 0;
        _download = _ => ++attempts == 1
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : new HttpResponseMessage { Content = new StreamContent(new SplitStream(_binary)) };
        var task = new LauncherUpdateV2Task(_services, this);
        var progress = new List<int>();
        task.ProgressChanged += progress.Add;
        await task.Execute(null);
        Assert.Equal(2, attempts);
        Assert.Contains(50, progress);
        Assert.Equal(100, progress.Last());
        Assert.Equal(_binary, _installed);
    }

    private sealed class SplitStream(byte[] bytes, bool disconnect = false) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (disconnect && Position > 0) throw new IOException("Обрыв соединения");
            return base.ReadAsync(buffer[..Math.Min((int)Length / 2, buffer.Length)], ct);
        }
    }

    [Fact] // БТ-9.6
    public async Task InterruptedDownloadResumesFromFirstMissingByte()
    {
        var offset = _binary.Length / 2;
        _download = request => request.Headers.Range is null
            ? new HttpResponseMessage { Content = new StreamContent(new SplitStream(_binary, true)) }
            : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(_binary[offset..]) };
        await new LauncherUpdateV2Task(_services, this).Execute(null);
        Assert.Equal(offset, _requests.Last().Headers.Range!.Ranges.Single().From);
        Assert.Equal(_binary, _installed);
    }

    [Fact] // БТ-9.2, БТ-9.3
    public async Task VerifiedDistributionReachesInstallerWithSameIdentityAndRegion()
    {
        await new LauncherUpdateV2Task(_services, this).Execute(null);
        Assert.Equal(_binary, _installed);
        Assert.Equal(new[]
        {
            $"/v3/launcher/version?os={ApiClientV2.Os}",
            $"/v3/launcher/files?os={ApiClientV2.Os}&version=4.0.0.1&region=EU",
            "/client",
        }, _requests.Select(r => r.RequestUri!.PathAndQuery));
        Assert.All(_requests.Take(2), r =>
            Assert.Equal(_core.Options.ClientId.ToString(), Assert.Single(r.Headers.GetValues("X-Client-ID"))));
    }

    [Theory] // БТ-9.2
    [InlineData("3.9.9")]
    [InlineData("4.0.0")]
    [InlineData("5.x")]
    [InlineData(null)]
    public async Task RecheckingPreventsDowngradeOrMissingRelease(string? version)
    {
        _version = version;
        await Assert.ThrowsAsync<TaskExecuteException>(() => new LauncherUpdateV2Task(_services, this).Execute(null));
        Assert.Null(_installed);
        Assert.Equal("/v3/launcher/version", Assert.Single(_requests).RequestUri!.AbsolutePath);
    }

    [Theory] // БТ-9.3
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CorruptDistributionIsRejectedAndRetrySucceeds(bool size, bool hash)
    {
        _wrongSize = size;
        _wrongHash = hash;
        var task = new LauncherUpdateV2Task(_services, this);
        await Assert.ThrowsAsync<TaskExecuteException>(() => task.Execute(null));
        Assert.Null(_installed);
        _wrongSize = _wrongHash = false;
        await task.Execute(null);
        Assert.Equal(_binary, _installed);
    }

    [Fact] // БТ-9.3
    public async Task CancellationDuringDownloadLeavesExecutableUntouched()
    {
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        var task = new LauncherUpdateV2Task(_services, this);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.Execute(null, cancel.Token));
        Assert.Null(_installed);
        _cancel = null;
        await task.Execute(null);
        Assert.Equal(_binary, _installed);
    }

    [Fact] // БТ-9.1, БТ-9.2
    public async Task WithdrawnUpdateStopsBlockingGameImmediatelyOnClick()
    {
        using var lifecycle = new V2LifecycleService(_services);
        await lifecycle.ChangeRegionAsync(Region.EU);
        Assert.True(lifecycle.LauncherUpdateAvailable);
        _version = null;
        await Assert.ThrowsAsync<TaskExecuteException>(() => new LauncherUpdateV2Task(_services, this).Execute(null));
        Assert.False(lifecycle.LauncherUpdateAvailable);
        Assert.Null(_installed);
    }

    [Fact] // БТ-9.1, К-1
    public async Task AssignedUpdateAppearsAndDisappearsWhenDistributionIsWithdrawn()
    {
        using var lifecycle = new V2LifecycleService(_services);
        await lifecycle.ChangeRegionAsync(Region.EU);
        Assert.True(lifecycle.LauncherUpdateAvailable);
        _version = null;
        await lifecycle.RefreshStatusesAsync();
        Assert.False(lifecycle.LauncherUpdateAvailable);
        _version = "4.0.1";
        await lifecycle.RefreshStatusesAsync();
        Assert.True(lifecycle.LauncherUpdateAvailable);
    }
}
