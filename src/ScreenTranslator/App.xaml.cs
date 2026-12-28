using H.NotifyIcon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ScreenTranslator.Capture;
using ScreenTranslator.Configuration;
using ScreenTranslator.HotKeys;
using ScreenTranslator.Logging;
using ScreenTranslator.Ocr;
using ScreenTranslator.Startup;
using ScreenTranslator.Translation;
using ScreenTranslator.Workflow;
using System.Windows;

namespace ScreenTranslator;

public partial class App : Application
{
    private IHost? _host;
    private IDisposable? _selectHotkeyRegistration;
    private IDisposable? _repeatLastHotkeyRegistration;
    private TaskbarIcon? _trayIcon;
    private SingleInstanceGuard? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new SingleInstanceGuard("ScreenTranslator-SingleInstance");

        if (!_singleInstance.IsOnlyInstance)
        {
            MessageBox.Show(
                "ScreenTranslator уже запущено. Подивись у трей.",
                "ScreenTranslator",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = AppContext.BaseDirectory
            });

            var deepLKey = Environment.GetEnvironmentVariable("SCREENTRANSLATOR_DEEPL_API_KEY")
                        ?? throw new InvalidOperationException(
                            "Змінну середовища SCREENTRANSLATOR_DEEPL_API_KEY не задано. " +
                            "Додай її через Параметри Windows або виконай у PowerShell: " +
                            "[System.Environment]::SetEnvironmentVariable('SCREENTRANSLATOR_DEEPL_API_KEY', '<ваш-ключ>', 'User')");

            builder.Logging.AddFileLogging();

            builder.Services
                .AddHotkeys(builder.Configuration)
                .AddScreenCapture()
                .AddWindowsOcr(builder.Configuration)
                .AddScreenTranslationWorkflow(builder.Configuration)
                .AddDeepLTranslation(builder.Configuration, deepLKey);

            _host = builder.Build();
            _host.Start();

            var hotKeyService = _host.Services.GetRequiredService<IHotkeyService>();
            var hotKeyOptions = _host.Services.GetRequiredService<IOptions<HotkeyOptions>>().Value;
            var workflow = _host.Services.GetRequiredService<IScreenTranslationWorkflow>();

            _selectHotkeyRegistration = hotKeyService.Register(hotKeyOptions.Select, () => _ = workflow.SelectAndTranslateAsync());
            _repeatLastHotkeyRegistration = hotKeyService.Register(hotKeyOptions.RepeatLast, () => _ = workflow.RepeatLastAsync());

            _trayIcon = (TaskbarIcon)FindResource("TrayIcon");
            _trayIcon.ForceCreate();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "ScreenTranslator — помилка запуску",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _selectHotkeyRegistration?.Dispose();
        _repeatLastHotkeyRegistration?.Dispose();
        _host?.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false).GetAwaiter().GetResult();
        _host?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private void OnShutdownClick(object sender, RoutedEventArgs e)
    {
        Shutdown();
    }
}
