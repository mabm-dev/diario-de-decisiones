using System.Windows;
using System.Windows.Threading;

namespace DiarioDeDecisiones;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"Se produjo un error inesperado:\n\n{e.Exception.Message}",
            "Diario de decisiones",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
