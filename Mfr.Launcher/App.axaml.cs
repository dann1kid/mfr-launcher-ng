using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Mfr.Launcher.ViewModels;
using Mfr.Launcher.Views;

namespace Mfr.Launcher;

public class App : Application
{
    internal static string? UpdateError { get; set; }
    internal static string BuildVersion { get; } = typeof(App).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, args) =>
        {
            args.Handled = true; // процесс живёт: ошибка показывается игроку
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.AppContext.BaseDirectory, "crash.log"),
                    $"[{DateTime.Now:HH:mm:ss.fff}] UI {args.Exception}\n");
            }
            catch (Exception)
            {
            }
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } owner })
            {
                // диалог — только от видимого окна: при скрытом главном (окно опций,
                // трей) ShowDialog от скрытого владельца сам бросает исключение и
                // заваливает обработчик ошибок
                var message = new Views.MessageWindow("Ошибка",
                    "Что-то пошло не так, но клиент продолжил работу.\n" +
                    "Если поведение выглядит неправильным — передайте журнал поддержки (кнопка на вкладке настроек).");
                _ = message.ShowDialog(owner);
            }
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (UpdateError is { } message)
            {
                desktop.MainWindow = new MessageWindow("Ошибка обновления", message);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            var services = new Mfr.Core.Tasks.LauncherServices(
                new Mfr.Core.Options.LauncherOptions
                {
                    Version = BuildVersion,
                },
                processRunner: PlatformServices.ProcessRunner);
            // keep-alive ping: мёртвое HTTP/2-соединение после резких отмен
            // рвётся за секунды, а не молчит до минутных таймаутов
            var httpV2 = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
            {
                KeepAlivePingDelay = TimeSpan.FromSeconds(10),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
                KeepAlivePingPolicy = System.Net.Http.HttpKeepAlivePingPolicy.Always,
            });
            httpV2.Timeout = TimeSpan.FromSeconds(30); // БТ-10.1: неудача связи видна быстро, повтор сразу
            var apiV2 = new Mfr.Core.Network.ApiClientV2(
                httpV2, services.Options.Server.RuLocationAddress, services.Options.Server.EuLocationAddress);
            apiV2.SetClientId(services.Options.ClientId);
            var downloaderV2 = new Mfr.Core.Network.HttpFileDownloader(httpV2);
            var v2 = new Mfr.Core.V2.LauncherServicesV2(services, apiV2, downloaderV2);

            var viewModel = new MainViewModel(services, v2);
            var mainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
            desktop.MainWindow = mainWindow;


            var tray = new TrayViewModel(mainWindow);

            DataContext = tray;
            var menu = new NativeMenu
            {
                new NativeMenuItem { Header = "Показать", Command = tray.ShowWindowCommand },
                new NativeMenuItemSeparator(),
                new NativeMenuItem { Header = "Выход", Command = tray.ExitCommand },
            };
            using var iconStream = Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://Mfr.Launcher/Assets/icon.png"), baseUri: null);
            SetValue(TrayIcon.IconsProperty, new TrayIcons
            {
                new TrayIcon
                {
                    Icon = new WindowIcon(iconStream),
                    ToolTipText = "M[FR] Launcher",
                    Menu = menu,
                    IsVisible = true,
                },
            });
            if (GetValue(TrayIcon.IconsProperty) is TrayIcons { Count: > 0 } trayIcons)
            {
                trayIcons[0].Clicked += (_, _) => tray.Show();
            }

            mainWindow.Show();
            _ = PlatformServices.SelfUpdate.ConfirmStartupAsync();

            if (Environment.GetCommandLineArgs().Contains("--show-options"))
            {
                viewModel.ConfigureGameCommand.Execute(null);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
