using System.Windows;
using System.Windows.Input;
using RtxIptvPlayer.Models;
using RtxIptvPlayer.Services;

namespace RtxIptvPlayer.Dialogs;

public partial class WatchPartyDialog : Window
{
    public bool IsHostSelected { get; private set; }
    public string Nickname => string.IsNullOrWhiteSpace(NicknameBox.Text) ? Environment.UserName : NicknameBox.Text.Trim();
    public bool AllowAnyoneControl => AllowAnyoneCheck.IsChecked == true;
    public bool AllowGuestJellyfinProxy => GuestProxyCheck.IsChecked == true;
    public bool PauseWhenMemberBuffers => PauseOnBufferCheck.IsChecked == true;
    public string CustomPublicUrl => CustomUrlBox.Text.Trim();
    public string HostRoomPassword => HostPasswordBox.Text.Trim();
    public string JoinRoomPassword => JoinPasswordBox.Text.Trim();
    public string InviteLink => InviteLinkBox.Text.Trim();

    public WatchPartyDialog(WatchPartySettings settings, string? prefillJoinLink = null)
    {
        InitializeComponent();

        NicknameBox.Text = string.IsNullOrWhiteSpace(settings.Nickname) ? Environment.UserName : settings.Nickname;
        AllowAnyoneCheck.IsChecked = settings.AllowAnyoneControl;
        GuestProxyCheck.IsChecked = settings.AllowGuestJellyfinProxy;
        PauseOnBufferCheck.IsChecked = settings.PauseWhenMemberBuffers;
        HostPasswordBox.Text = settings.RoomPassword;
        CustomUrlBox.Text = settings.CustomPublicUrl;

        if (!string.IsNullOrWhiteSpace(prefillJoinLink))
        {
            InviteLinkBox.Text = prefillJoinLink.Trim();
            JoinRadio.IsChecked = true;
        }
        else if (Clipboard.ContainsText())
        {
            var clip = Clipboard.GetText().Trim();
            if (WatchPartyClient.TryParseInviteLink(clip, out _, out _))
                InviteLinkBox.Text = clip;
        }

        Loaded += (_, _) =>
        {
            if (JoinRadio.IsChecked == true)
            {
                if (!string.IsNullOrWhiteSpace(InviteLinkBox.Text))
                    JoinPasswordBox.Focus();
                else
                    InviteLinkBox.Focus();
            }
            else
            {
                NicknameBox.Focus();
            }
        };
    }

    private void GeneratePassword_Click(object sender, RoutedEventArgs e)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        HostPasswordBox.Text = new string(Enumerable.Range(0, 6).Select(_ => chars[Random.Shared.Next(chars.Length)]).ToArray());
    }

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (HostPanel == null || JoinPanel == null || ActionBtn == null) return;
        bool host = HostRadio.IsChecked == true;
        HostPanel.Visibility = host ? Visibility.Visible : Visibility.Collapsed;
        JoinPanel.Visibility = host ? Visibility.Collapsed : Visibility.Visible;
        ActionBtn.Content = host ? "▶ Start Hosting & Copy Discord Link" : "▶ Join Watch Party";
    }

    private void InviteLinkBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Action_Click(sender, e);
        }
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        IsHostSelected = HostRadio.IsChecked == true;

        if (!IsHostSelected)
        {
            if (!WatchPartyClient.TryParseInviteLink(InviteLink, out _, out _))
            {
                MessageBox.Show(this,
                    "Please paste a valid Watch Party link (e.g. https://.../join/AB12CD or rtxiptv://join?...).",
                    "Invalid Invite Link", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        DialogResult = true;
    }
}
