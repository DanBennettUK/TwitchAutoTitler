using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

public partial class MainWindow : System.Windows.Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void PreviewSample_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        var sampleRules = new AutomationRules
        {
            Mappings = new[]
            {
                new GameMapping("sample-game.exe", "Sample Game", "sample-category", "Sample Category")
            }
        };
        var sampleProcess = new ProcessObservation(
            new ProcessInstanceKey("sample-game.exe", 1, now.AddSeconds(-1)), now, true, true);
        var sampleObs = new ObsObservation(
            now,
            true,
            true,
            false,
            "Program",
            null,
            new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) });
        var sampleTwitch = new TwitchObservation(now, true, true, true, "other-category", "Other Category");
        var snapshot = new ProviderSnapshot(now, new[] { sampleProcess }, sampleObs, sampleTwitch);
        var result = DecisionEngine.Evaluate(sampleRules, DecisionState.Empty, snapshot, now);

        DecisionText.Text = $"Synthetic sample: {result.Decision.Kind} — {result.Decision.CategoryName ?? "no category"}. " +
                            $"Reason: {result.Decision.Reason}.";
        EvidenceText.Text = $"Input mode: synthetic only. No providers are connected, no rules were saved, and no Twitch request was made. " +
                            $"The normal stability timer is {sampleRules.StabilityDelay.TotalSeconds:0} seconds.";
    }
}
