using System.Windows;
using DiarioDeDecisiones.Models;
using DiarioDeDecisiones.Services;

namespace DiarioDeDecisiones.Dialogs;

public partial class TextPasteWindow : Window
{
    private readonly ThreadSource _source;

    public AiProposal? Proposal { get; private set; }

    public TextPasteWindow(ThreadSource source)
    {
        InitializeComponent();
        _source = source;
        Loaded += (_, _) => ResponseBox.Focus();
    }

    private void PasteClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (Clipboard.ContainsText())
            ResponseBox.Text = Clipboard.GetText();
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Proposal = AiConsultationService.ParseAndValidateProposal(ResponseBox.Text, _source);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
