using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Infrastructure;

/// <summary>
/// Real Windows process observation (PLAN.md §4): samples running processes and
/// the foreground window every cycle without administrator privileges. Instances
/// are tracked by PID plus start time; executable identity prefers the canonical
/// full path and falls back to the executable file name where path access is
/// denied. Access-denied processes are skipped, never fatal. No process memory,
/// command lines or window content are read.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WindowsProcessObservationProvider : IProcessObservationProvider
{
    /// <summary>
    /// Foreground-window resolution is injected so tests can script it without a
    /// real desktop session.
    /// </summary>
    public delegate int? GetForegroundProcessId();

    private readonly GetForegroundProcessId _getForegroundProcessId;

    public WindowsProcessObservationProvider(GetForegroundProcessId? getForegroundProcessId = null)
    {
        _getForegroundProcessId = getForegroundProcessId ?? DefaultGetForegroundProcessId;
    }

    public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var foregroundPid = _getForegroundProcessId();
        var observations = new List<ProcessObservation>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                int processId;
                DateTimeOffset startTimeUtc;
                string identity;
                try
                {
                    processId = process.Id;
                    if (processId <= 0)
                    {
                        continue;
                    }

                    startTimeUtc = process.StartTime.ToUniversalTime();
                    identity = ResolveIdentity(process) ?? string.Empty;
                }
                catch (Exception exception) when (
                    exception is Win32Exception or InvalidOperationException)
                {
                    // Access-denied or exited-mid-enumeration processes are normal.
                    continue;
                }

                if (string.IsNullOrWhiteSpace(identity))
                {
                    continue;
                }

                observations.Add(new ProcessObservation(
                    new ProcessInstanceKey(identity, processId, startTimeUtc),
                    observedAtUtc,
                    IsRunning: true,
                    IsForeground: processId == foregroundPid));
            }
            finally
            {
                process.Dispose();
            }
        }

        return ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(observations);
    }

    /// <summary>
    /// Prefers the canonical full executable path; falls back to the file name
    /// when path access is denied. Returns null when neither is available.
    /// </summary>
    private static string? ResolveIdentity(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(path))
            {
                return path;
            }
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or IOException)
        {
            // Fall through to the file-name fallback.
        }

        try
        {
            var name = process.ProcessName;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name + ".exe";
            }
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException)
        {
        }

        return null;
    }

    private static int? DefaultGetForegroundProcessId()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == nint.Zero)
            {
                return null;
            }

            _ = GetWindowThreadProcessId(hwnd, out var processId);
            return processId == 0 ? null : (int)processId;
        }
        catch (Exception exception) when (exception is Win32Exception or DllNotFoundException)
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);
}
