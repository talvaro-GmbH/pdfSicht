using System.Windows;

namespace PdfSicht;

public partial class PasswordDialog : Window
{
    private PasswordDialog(string fileName, bool wrongPassword)
    {
        InitializeComponent();
        PromptText.Text = $"„{fileName}“ ist kennwortgeschützt. Bitte das Kennwort zum Öffnen eingeben:";
        ErrorText.Visibility = wrongPassword ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => Password.Focus();
    }

    /// <summary>Shows the dialog. Returns the entered password, or null if cancelled.</summary>
    public static string? Ask(Window owner, string fileName, bool wrongPassword)
    {
        var dlg = new PasswordDialog(fileName, wrongPassword);
        if (owner.IsVisible) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true ? dlg.Password.Password : null;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
