using System.Windows;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

/// <summary>
/// Device-code sign-in dialog. <see cref="ShowUserCodeAsync"/> is passed to
/// <see cref="TwitchSession.SignInAsync"/>; it displays the code Twitch issued
/// and keeps the dialog open until the session completes or the user closes it.
/// </summary>
public partial class SignInDialog : System.Windows.Window
{
    public SignInDialog()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Callback handed to the session. Shows the device code and verification
    /// URI, then returns immediately so the session can poll while the dialog
    /// stays responsive. The owner cancels the session when it is closed.
    /// </summary>
    public Task ShowUserCodeAsync(TwitchDeviceCode deviceCode)
    {
        UserCodeText.Text = deviceCode.UserCode;
        ExpiresText.Text = $"Code expires in {Math.Max(1, deviceCode.ExpiresInSeconds / 60)} minutes.";
        VerificationUri = deviceCode.VerificationUri;

        if (!IsVisible)
        {
            Show();
        }

        Activate();
        return Task.CompletedTask;
    }

    public Uri VerificationUri { get; private set; } = new("https://www.twitch.tv/activate");

    private void OpenVerification_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(VerificationUri.ToString()) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ErrorText.Text = $"Could not open the browser: {exception.Message}";
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
