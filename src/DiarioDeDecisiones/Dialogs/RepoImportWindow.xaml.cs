using System.Windows;
using System.Windows.Controls;

namespace DiarioDeDecisiones.Dialogs;

public partial class RepoImportWindow : Window
{
    public string RepoSpec { get; private set; } = "";
    public string ThreadState { get; private set; } = "all";
    public string LabelFilter { get; private set; } = "";
    public int Limit { get; private set; } = 10;

    public RepoImportWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => RepoBox.Focus();
    }

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(RepoBox.Text))
        {
            MessageBox.Show(this, "Introduce propietario/repositorio (por ejemplo: cli/cli).", "Importar repositorio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(LimitBox.Text.Trim(), out var limit) || limit < 1 || limit > 30)
        {
            MessageBox.Show(this, "El máximo debe ser un número entre 1 y 30.", "Importar repositorio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RepoSpec = RepoBox.Text.Trim();
        ThreadState = (StateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        LabelFilter = LabelBox.Text.Trim();
        Limit = limit;
        DialogResult = true;
    }
}
