using System.Windows;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

public partial class SignInDialog : System.Windows.Window
{
    public SignInDialog()
    {
        InitializeComponent();
    }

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
