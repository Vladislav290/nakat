using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using Nakat.Core.Common;

namespace Nakat.App;

public partial class App : Application
{
    AgentFiles? _engine;

    void OnStartup(object sender, StartupEventArgs e)
    {
        Preferences.Load();
        Loc.Use(Preferences.Current.Language);
        Look.Apply();
        var culture = CultureInfo.GetCultureInfo(Loc.Code == "ru" ? "ru-RU" : "en-US");
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write(T("СБОЙ: ") + args.Exception);
            MessageBox.Show(args.Exception.Message, T("Накат"), MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        try { _engine = AgentFiles.ExtractEngine(); }
        catch (Exception x)
        {
            MessageBox.Show(T("Не удалось запустить движок: ") + x.Message, T("Накат"), MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        new MainWindow().Show();
    }

    void OnExit(object sender, ExitEventArgs e) => _engine?.Dispose();
}
