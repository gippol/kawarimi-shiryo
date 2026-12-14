using System.Windows;
using System.Windows.Threading;
using KawarimiShiryo.App.ViewModels;
using KawarimiShiryo.App.Views;
using KawarimiShiryo.Core;

namespace KawarimiShiryo.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        var services = AppServices.Create();
        var viewModel = new MainViewModel(services);
        Exit += (_, _) =>
        {
            // 確定していない書き出し（検証前の出力）を残さない
            viewModel.DiscardUncommitted();
            services.Ner.Dispose();
        };
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(ErrorText.Describe(e.Exception), "予期しないエラー", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
