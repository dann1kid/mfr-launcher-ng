using System.Net;
using System.Net.Http.Json;
using Mfr.Core.Network;
using Mfr.Core.Options;
using Mfr.Core.Storage;
using Mfr.Core.Tasks;
using Mfr.Core.V2;
using Mfr.Launcher.ViewModels;
using Xunit;

namespace Mfr.Protocol.Tests;

public sealed class LauncherPollingTests : HttpMessageHandler
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly LauncherServices _core;
    private readonly HttpClient _http;
    private readonly LauncherServicesV2 _services;
    private MainViewModel? _window;
    private readonly List<string> _requests = [];
    private bool _channelsAvailable;
    private Action<CancellationToken>? _onVersionRequest;
    private string? _version = "4.1.0";

    public LauncherPollingTests()
    {
        _core = new LauncherServices(new LauncherOptions { Version = "4.0.0" },
            Path.Combine(_root, "launcher.db"), _root, iniPath: Path.Combine(_root, "launcher.ini"));
        _http = new HttpClient(this, disposeHandler: false);
        var api = new ApiClientV2(_http, "api.test", "api2.test");
        api.SetClientId(_core.Options.ClientId);
        _services = new LauncherServicesV2(_core, api, new HttpFileDownloader(_http));
    }

    protected override void Dispose(bool disposing)
    {
        if (_window is null) _core.Dispose();
        else _window.Dispose();
        _http.Dispose();
        Directory.Delete(_root, recursive: true);
        base.Dispose(disposing);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (_requests) _requests.Add(path);
        if (path == "/v3/launcher/version") _onVersionRequest?.Invoke(ct);
        return Task.FromResult(path switch
        {
            "/ping" => new HttpResponseMessage(HttpStatusCode.OK),
            "/v2/game/channels" when _channelsAvailable => new HttpResponseMessage
                { Content = JsonContent.Create(new { channels = new[] { new { id = "4.0" } } }) },
            "/v2/game/channels" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/v3/launcher/version" => _version is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage { Content = JsonContent.Create(new { id = _version }) },
            _ => new HttpResponseMessage(HttpStatusCode.BadRequest),
        });
    }

    [Fact] // БТ-9.5, БТ-9.1, БТ-8.2
    public async Task LauncherOfferSurvivesUnavailableChannelsAndTracksWithdrawalDuringGameVersionFailure()
    {
        _window = new MainViewModel(_core, _services, tracePath: Path.Combine(_root, "trace.log"));
        await _window.InitializeAsync();
        Assert.Contains("/v2/game/channels", _requests);
        Assert.Equal(MainViewModel.UpdateStatus.LAUNCHER_UPDATE, _window.Status);

        _channelsAvailable = true;
        _version = null;
        await _window.InitializeAsync();
        Assert.Contains("/v2/game/4.0/version", _requests);
        Assert.Equal("4.0", _core.Repository.GetProperty(PropertyKeys.SelectedBuild));
        Assert.Equal(MainViewModel.UpdateStatus.BLOCK, _window.Status);

        _version = "4.2.0";
        await _window.InitializeAsync();
        Assert.Equal(MainViewModel.UpdateStatus.LAUNCHER_UPDATE, _window.Status);
        Assert.Equal(3, _requests.Count(path => path == "/v3/launcher/version"));
    }

    [Fact] // БТ-9.5
    public async Task SwitchingOfflineDuringLauncherCheckStopsPendingPollUntilReconnect()
    {
        using var lifecycle = new V2LifecycleService(_services);
        CancellationToken pending = default;
        _onVersionRequest = token =>
        {
            pending = token;
            lifecycle.SetOnlineMode(false);
        };
        await lifecycle.InitializeAsync();
        Assert.True(pending.IsCancellationRequested);
        Assert.Equal("/v3/launcher/version", _requests.Last());
        Assert.False(lifecycle.LauncherUpdateAvailable);

        _onVersionRequest = null;
        lifecycle.SetOnlineMode(true);
        await lifecycle.PollAsync();
        Assert.True(lifecycle.LauncherUpdateAvailable);
    }

    [Fact] // БТ-9.5
    public async Task ExplicitOfflineSuppressesStartupAndPollingRequests()
    {
        using var lifecycle = new V2LifecycleService(_services);
        lifecycle.SetOnlineMode(false);
        await lifecycle.InitializeAsync();
        await lifecycle.RefreshStatusesAsync();
        Assert.Empty(_requests);
    }
}
