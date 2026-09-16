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
    private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SignInDialog()
    {
        InitializeComponent();
        Closed += (_, _) => _closed.TrySetResult(true);
    }

    /// <summary>
    /// Callback handed to the session. Shows the device code and verification
    /// URI, then waits until the dialog is closed (user cancelled) or sign-in
    /// finishes and the owner closes this dialog.
    /// </summary>
    public async Task ShowUserCodeAsync(TwitchDeviceCode deviceCode)
    {
        UserCodeText.Text = deviceCode.UserCode;
        ExpiresText.Text = $"Code expires in {Math.Max(1, deviceCode.ExpiresInSeconds / 60)} minutes.";
        VerificationUri = deviceCode.VerificationUri;

        Show();
        await _closed.Task;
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
