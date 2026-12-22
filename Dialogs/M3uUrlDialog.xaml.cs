using System.Windows;

namespace RtxIptvPlayer.Dialogs;

public partial class M3uUrlDialog : Window
{
    public string PlaylistName => NameBox.Text.Trim();
    public string PlaylistUrl => UrlBox.Text.Trim();

    public M3uUrlDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => UrlBox.Focus();
    }

    private void Load_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UrlBox.Text))
        {
            MessageBox.Show(this, "Please enter an M3U or M3U8 URL.", "Missing URL",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}
