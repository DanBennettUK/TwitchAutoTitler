using TwitchAutoTitler.Infrastructure;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class WindowsProcessObservationProviderTests
{
    [Fact]
    public async Task ObservesCurrentProcessWithRootedFullPathAndStableCachedInstance()
    {
        var currentPid = Environment.ProcessId;
        var expectedPath = Environment.ProcessPath;
        Assert.False(string.IsNullOrWhiteSpace(expectedPath));

        var provider = new WindowsProcessObservationProvider(() => currentPid);
        var t1 = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var firstPass = await provider.ObserveAsync(t1);

        var currentFirst = Assert.Single(firstPass, p => p.Instance.ProcessId == currentPid);
        Assert.True(Path.IsPathRooted(currentFirst.Instance.ExecutableIdentity));
        Assert.Equal(expectedPath, currentFirst.Instance.ExecutableIdentity, ignoreCase: true);
        Assert.True(currentFirst.IsForeground);
        Assert.All(firstPass.Where(p => p.Instance.ProcessId != currentPid), p => Assert.False(p.IsForeground));

        var t2 = t1.AddSeconds(2);
        var secondPass = await provider.ObserveAsync(t2);
        var currentSecond = Assert.Single(secondPass, p => p.Instance.ProcessId == currentPid);

        Assert.Equal(currentFirst.Instance, currentSecond.Instance);
        Assert.Equal(currentFirst.DisplayName, currentSecond.DisplayName);
        Assert.Equal(t2, currentSecond.ObservedAtUtc);
    }

    [Fact]
    public async Task ObserveAsyncHonorsPreCancelledToken()
    {
        var provider = new WindowsProcessObservationProvider(() => null);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await provider.ObserveAsync(DateTimeOffset.UtcNow, cts.Token));
    }
}
