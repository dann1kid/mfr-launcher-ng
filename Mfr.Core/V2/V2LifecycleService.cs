using Mfr.Core.Network;
using Mfr.Core.Storage;
using Mfr.Core.Tasks;
using Mfr.Protocol.Dto;
using ProtoSchema = Com.Lezenford.Mfr.Schema.V1.Schema;

namespace Mfr.Core.V2;

/// <summary>Game update availability as seen by the v2 lifecycle.</summary>
public sealed record GameUpdateStatus(string CurrentVersion, string? ServerVersion)
{
    public bool NeedUpdate => ServerVersion is not null && ServerVersion != CurrentVersion;
}

public sealed class V2LifecycleService : IDisposable
{
    private readonly LauncherServicesV2 _services;
    private volatile CancellationTokenSource _polling = new();
    private readonly System.Timers.Timer _serverTimer = new(TimeSpan.FromMinutes(5));
    private readonly System.Timers.Timer _statusTimer = new(TimeSpan.FromHours(1));

    public V2LifecycleService(LauncherServicesV2 services)
    {
        _services = services;
        services.LauncherChecked += OnLauncherChecked;
    }

    private void OnLauncherChecked(string? launcherVersion, bool updateAvailable)
    {
        if (launcherVersion != ServerLauncherVersion)
        {
            ServerLauncherVersion = launcherVersion;
            LauncherVersionChanged?.Invoke(launcherVersion);
        }
        if (updateAvailable != LauncherUpdateAvailable)
        {
            LauncherUpdateAvailable = updateAvailable;
            LauncherUpdateAvailableChanged?.Invoke(updateAvailable);
        }
    }

    /// <summary>
    /// БТ-10.4: регион — сохранённый выбор игрока, иначе замер /ping. Разрешается
    /// до первого запроса к серверу: и проба активации, и опрос ходят в выбранный
    /// регион, а не всегда в RU.
    /// </summary>
    public static async Task<Region> ResolveRegionAsync(LauncherServicesV2 services, CancellationToken ct)
    {
        var saved = services.Core.Repository.GetProperty(PropertyKeys.Location);
        if (saved is "RU" or "EU")
        {
            var savedRegion = Enum.Parse<Region>(saved);
            // БТ-10.6: сохранённый регион мёртв, второй жив — уходим на живой,
            // иначе клиент навсегда пробует мёртвый хост
            var (ruAlive, euAlive) = await services.Api.ProbeRegionsAsync(ct).ConfigureAwait(false);
            var savedAlive = savedRegion == Region.RU ? ruAlive : euAlive;
            if (savedAlive)
            {
                services.Region = savedRegion;
                return savedRegion;
            }
            if (ruAlive || euAlive)
            {
                var target = ruAlive ? Region.RU : Region.EU;
                services.Region = target;
                services.Core.Repository.SetProperty(PropertyKeys.Location, target.ToString());
                return target;
            }
            services.Region = savedRegion; // оба мертвы — остаёмся на сохранённом, проба повторится
            return savedRegion;
        }
        var measured = await services.Api.ChooseRegionAsync(ct).ConfigureAwait(false);
        services.Region = measured;
        services.Core.Repository.SetProperty(PropertyKeys.Location, measured.ToString());
        return measured;
    }

    public event Action<bool>? ServerConnectionChanged;
    public event Action? GameStatusRefreshed;
    public event Action<Region>? LocationChanged;
    public event Action<IReadOnlyList<string>>? AvailableBuildsChanged;
    public event Action<GameUpdateStatus?>? GameUpdateStatusChanged;
    public event Action<string?>? NewLineAvailableChanged;
    public event Action<string?>? LauncherVersionChanged;
    public event Action<bool>? GameInstalledChanged;
    public event Action<string>? GameVersionChanged;

    /// <summary>К-2: линия игрока исчезла с сервера — клиент перевёл её на первую доступную.</summary>
    public event Action<LineAutoChange>? LineAutoChanged;

    /// <summary>БТ-9: появилась (или исчезла) строго большая версия клиента.</summary>
    public event Action<bool>? LauncherUpdateAvailableChanged;

    /// <summary>Параметры события К-2.</summary>
    public sealed record LineAutoChange(string OldLine, string NewLine, bool GameInstalled);

    public bool ServerConnection { get; private set; }
    public bool GameStatusAvailable { get; private set; }

    /// <summary>К-3: в текущей линии временно нет выпуска — кнопке нечего предлагать.</summary>
    public bool LineHasNothing { get; private set; }
    public Region Region => _services.Region;
    public IReadOnlyList<string> AvailableBuilds { get; private set; } = [];
    public GameUpdateStatus? GameUpdate { get; private set; }
    public string? NewLineAvailable { get; private set; }
    public string? ServerLauncherVersion { get; private set; }

    /// <summary>БТ-9: версия сервера строго больше своей по числовым октетам.</summary>
    public bool LauncherUpdateAvailable { get; private set; }
    public bool GameInstalled { get; private set; }
    public string GameVersion { get; private set; } = "";
    public ProtoSchema? InstalledSchema { get; private set; }

    /// <summary>Loads persisted state and starts the polling loops.</summary>
    public async Task InitializeAsync()
    {
        var repository = _services.Core.Repository;

        if (_onlineMode)
            await ResolveRegionAsync(_services, _polling.Token).ConfigureAwait(false);

        var knownBuilds = repository.GetProperty(PropertyKeys.KnownBuilds);
        if (!string.IsNullOrWhiteSpace(knownBuilds))
        {
            AvailableBuilds = knownBuilds.Split(',');
            AvailableBuildsChanged?.Invoke(AvailableBuilds);
        }

        GameInstalled = repository.GetProperty(PropertyKeys.NewReleaseInstalled) is not null ||
                        repository.GetProperty(PropertyKeys.GameInstalled) is not null;
        if (GameInstalled)
        {
            // БТ-5.1: порядок загрузки закрепляется на каждом старте
            Mfr.Core.Services.ModifyFiles.ApplyLoadOrderDates(_services.Core.Paths.Root);
            EnsureOpenMwConfig();
        }

        var schema = V2Manifests.TryLoadLocalSchema(_services.Core);
        if (schema is not null)
        {
            InstalledSchema = schema;
            GameVersion = schema.Version;
            GameVersionChanged?.Invoke(GameVersion);
            if (!VersionLine.IsLine(repository.GetProperty(PropertyKeys.SelectedBuild)))
            {
                var line = VersionLine.Of(schema.Version);
                if (line is not null)
                {
                    repository.SetProperty(PropertyKeys.SelectedBuild, line);
                }
            }
        }

        // Elapsed — по сути async void: необработанное исключение валит процесс,
        // поэтому обработка таймеров идёт под своей страховкой
        _serverTimer.Elapsed += (_, _) => _ = RunTimerPassAsync(() => CheckServerAsync(refresh: false));
        _statusTimer.Elapsed += (_, _) => _ = RunTimerPassAsync(RefreshStatusesAsync);
        if (!_onlineMode)
        {
            return; // офлайн-режим: сервер не опрашивается (БТ-10)
        }
        _serverTimer.Start();
        _statusTimer.Start();

        await PollAsync().ConfigureAwait(false);
    }

    private async Task RunTimerPassAsync(Func<Task> pass)
    {
        try
        {
            await pass().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // страховка async void: провал прохода — не повод ронять процесс
        }
    }

    public Task PollAsync() => CheckServerAsync(refresh: true);

    private async Task CheckServerAsync(bool refresh)
    {
        var ct = _polling.Token;
        if (ct.IsCancellationRequested || !_onlineMode)
        {
            return;
        }
        try
        {
            // БТ-10.4: регион — сохранённый выбор; проверяем доступность только его
            var chosen = _services.Api.Base(_services.Region);
            var online = await _services.Api.PingAsync(chosen, ct).ConfigureAwait(false) is not null;
            if (ct.IsCancellationRequested) return;
            if (online != ServerConnection)
            {
                ServerConnection = online;
                ServerConnectionChanged?.Invoke(online);
                refresh = true;
            }
            if (online && refresh)
                await RefreshStatusesAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // network errors just mean "offline for now"
        }
    }

    private void SwitchRegion(Region region)
    {
        _services.Region = region;
        _services.Core.Repository.SetProperty(PropertyKeys.Location, region.ToString());
        LocationChanged?.Invoke(region);
    }

    public Task RefreshStatusesAsync()
    {
        var ct = _polling.Token;
        if (ct.IsCancellationRequested || !_onlineMode || !ServerConnection)
        {
            return Task.CompletedTask;
        }
        // БТ-9.5: повторы и таймауты игровых запросов не задерживают проверку клиента.
        return Task.WhenAll(RefreshLauncherAsync(ct), RefreshGameAsync(ct));
    }

    private async Task RefreshLauncherAsync(CancellationToken ct)
    {
        try
        {
            await _services.GetLauncherUpdateAsync(_services.Region, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Сбой связи сохраняет результат последней проверки до следующего опроса.
        }
    }

    private async Task RefreshGameAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        // GameInstalled мог быть записан задачей — перечитываем (фикс: кнопка
        // «Установить игру» после частично успешной установки)
        var persistedInstalled = _services.Core.Repository.GetProperty(PropertyKeys.NewReleaseInstalled) is not null ||
                                 _services.Core.Repository.GetProperty(PropertyKeys.GameInstalled) is not null;
        if (persistedInstalled != GameInstalled)
        {
            GameInstalled = persistedInstalled;
            GameInstalledChanged?.Invoke(persistedInstalled);
        }
        try
        {
            var repository = _services.Core.Repository;
            var channels = await _services.Api.GetChannels(_services.Region, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            if (!channels.SequenceEqual(AvailableBuilds))
            {
                AvailableBuilds = channels;
                AvailableBuildsChanged?.Invoke(channels);
                repository.SetProperty(PropertyKeys.KnownBuilds, string.Join(',', channels));
            }

            // К-2/К-3 решает ответ на запрос версии текущей линии — и без установленной
            // игры: иначе снятая линия не распознаётся до падения установки в неё (К-2.2.б)
            var selectedLine = repository.GetProperty(PropertyKeys.SelectedBuild);
            if (!VersionLine.IsLine(selectedLine))
            {
                // БТ-8.2: первый успешный перечень может прийти уже после запуска.
                selectedLine = VersionLine.Of(InstalledSchema?.Version) ?? channels.FirstOrDefault();
                if (selectedLine is not null)
                    repository.SetProperty(PropertyKeys.SelectedBuild, selectedLine);
            }
            if (selectedLine is not null)
            {
                var result = await _services.Api.GetGameVersion(selectedLine, _services.Region, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                LineHasNothing = result.State == LineVersionState.NothingYet;
                if (GameInstalled && InstalledSchema is not null && result.State == LineVersionState.Found && result.Id is not null)
                {
                    var status = new GameUpdateStatus(InstalledSchema.Version, result.Id);
                    if (status.NeedUpdate != (GameUpdate?.NeedUpdate ?? false) || GameUpdate?.ServerVersion != result.Id)
                    {
                        GameUpdate = status;
                        GameUpdateStatusChanged?.Invoke(status);
                    }
                }
                else if (result.State == LineVersionState.NoSuchLine &&
                         AvailableBuilds is { Count: > 0 } available &&
                         available[0] != selectedLine)
                {
                    // К-2: сервер не знает линии — переводим на первую доступную без выбора
                    // игрока; без установленной игры главная кнопка после этого предлагает
                    // установку уже в новую линию (К-2.2.б)
                    var target = available[0];
                    repository.SetProperty(PropertyKeys.SelectedBuild, target);
                    LineAutoChanged?.Invoke(new LineAutoChange(selectedLine, target, GameInstalled));
                    GameUpdate = null;
                    GameUpdateStatusChanged?.Invoke(null);
                    // в новой линии состав другой — состав установленной версии больше не считается актуальным
                    NewLineAvailable = null;
                }
                // NothingYet (К-3): линии временно нечего отдать — ничего не меняем,
                // кнопка ничего не предлагает, опрос повторится по таймеру
            }

            if (GameInstalled && InstalledSchema is not null)
            {
                // the freshest line is highlighted until the player dismisses it
                var newest = channels.OrderByDescending(c => c, Comparer<string>.Create(VersionLine.Compare)).FirstOrDefault();
                var dismissed = repository.GetProperty(PropertyKeys.DismissedBuild);
                var currentLine = repository.GetProperty(PropertyKeys.SelectedBuild);
                var notice = newest is not null && currentLine is not null &&
                             VersionLine.Compare(newest, currentLine) > 0 && newest != dismissed
                    ? newest
                    : null;
                if (notice != NewLineAvailable)
                {
                    NewLineAvailable = notice;
                    NewLineAvailableChanged?.Invoke(notice);
                }
            }

            GameStatusAvailable = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException ||
                                          exception.InnerException is TimeoutException)
        {
            GameStatusAvailable = false;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        GameStatusRefreshed?.Invoke();
    }

    /// <summary>Called after a successful install/update: refresh the local schema state.</summary>
    public void OnGameInstalled()
    {
        GameInstalled = true;
        GameInstalledChanged?.Invoke(true);
        // Morrowind orders plugins by file date: re-pin the load order
        Mfr.Core.Services.ModifyFiles.ApplyLoadOrderDates(_services.Core.Paths.Root);
        var schema = V2Manifests.TryLoadLocalSchema(_services.Core);
        if (schema is not null)
        {
            InstalledSchema = schema;
            GameVersion = schema.Version;
            GameVersionChanged?.Invoke(GameVersion);
        }
        _ = RefreshStatusesAsync();
    }

    /// <summary>Dismisses the "new line available" notice until a newer one appears.</summary>
    public void DismissNewLine()
    {
        if (NewLineAvailable is { } line)
        {
            _services.Core.Repository.SetProperty(PropertyKeys.DismissedBuild, line);
            NewLineAvailable = null;
            NewLineAvailableChanged?.Invoke(null);
        }
    }

    /// <summary>
    /// На Linux OpenMW читает ~/.config/openmw/openmw.cfg — если конфига нет
    /// (чистая установка, пользователь заменил папку), генерируем и применяем
    /// пресет «Средний» с правильным путём. На Windows настройки в Documents.
    /// </summary>
    private void EnsureOpenMwConfig()
    {
        try
        {
            // БТ-5: пресеты для ручного выбора + автоконфиг без визарда
            _services.Core.OpenMw.PrepareTemplates();
            _services.Core.OpenMw.EnsureAutoConfig();
        }
        catch (Exception)
        {
            // автонастройка — best effort, не мешает запуску
        }
    }

    private volatile bool _onlineMode = true;

    /// <summary>Смена региона игроком: проверить доступность нового и перезапросить статусы.</summary>
    public async Task ChangeRegionAsync(Region region)
    {
        _services.Region = region;
        _services.Core.Repository.SetProperty(PropertyKeys.Location, region.ToString());
        LocationChanged?.Invoke(region);
        ServerConnection = false;
        await PollAsync().ConfigureAwait(false);
    }

    /// <summary>Offline mode stops all server polling.</summary>
    public void SetOnlineMode(bool online)
    {
        if (online == _onlineMode) return;
        _onlineMode = online;
        if (online)
        {
            _polling = new();
            _serverTimer.Start();
            _statusTimer.Start();
        }
        else
        {
            _polling.Cancel();
            _serverTimer.Stop();
            _statusTimer.Stop();
        }
    }

    public void Dispose()
    {
        _services.LauncherChecked -= OnLauncherChecked;
        _polling.Cancel();
        _serverTimer.Dispose();
        _statusTimer.Dispose();
    }
}
