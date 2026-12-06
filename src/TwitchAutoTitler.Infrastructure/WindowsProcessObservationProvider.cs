using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Infrastructure;

[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WindowsProcessObservationProvider : IProcessObservationProvider
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly string WindowsDirectoryPrefix = ResolveWindowsDirectoryPrefix();

    public delegate int? GetForegroundProcessId();

    private readonly GetForegroundProcessId _getForegroundProcessId;
    private readonly object _cacheSync = new();
    private Dictionary<(int ProcessId, long CreationFileTime), CachedProcessMetadata> _metadataCache = new();

    public WindowsProcessObservationProvider(GetForegroundProcessId? getForegroundProcessId = null)
    {
        _getForegroundProcessId = getForegroundProcessId ?? DefaultGetForegroundProcessId;
    }

    public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var foregroundPid = _getForegroundProcessId();
        var pids = EnumerateProcessIds();
        Dictionary<(int ProcessId, long CreationFileTime), CachedProcessMetadata> previousCache;
        lock (_cacheSync)
        {
            previousCache = _metadataCache;
        }

        var nextCache = new Dictionary<(int ProcessId, long CreationFileTime), CachedProcessMetadata>(pids.Length);
        var observations = new List<ProcessObservation>(pids.Length);

        foreach (var rawPid in pids)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (rawPid <= 4 || rawPid > int.MaxValue)
            {
                continue;
            }

            var processId = (int)rawPid;
            var handle = OpenProcess(ProcessQueryLimitedInformation, 0, rawPid);
            if (handle == nint.Zero)
            {
                continue;
            }

            try
            {
                if (GetProcessTimes(handle, out var creationTime, out _, out _, out _) == 0)
                {
                    continue;
                }

                var creationTicks = creationTime.ToTicks();
                if (creationTicks <= 0)
                {
                    continue;
                }

                DateTimeOffset startTimeUtc;
                try
                {
                    startTimeUtc = new DateTimeOffset(DateTime.FromFileTimeUtc(creationTicks));
                }
                catch (ArgumentOutOfRangeException)
                {
                    continue;
                }

                var cacheKey = (processId, creationTicks);
                if (!previousCache.TryGetValue(cacheKey, out var metadata))
                {
                    var identity = QueryExecutablePath(handle);
                    if (string.IsNullOrWhiteSpace(identity))
                    {
                        continue;
                    }

                    metadata = new CachedProcessMetadata(identity, ResolveDisplayName(identity));
                }

                nextCache[cacheKey] = metadata;
                observations.Add(new ProcessObservation(
                    new ProcessInstanceKey(metadata.ExecutableIdentity, processId, startTimeUtc),
                    observedAtUtc,
                    IsRunning: true,
                    IsForeground: processId == foregroundPid,
                    DisplayName: metadata.DisplayName));
            }
            finally
            {
                _ = CloseHandle(handle);
            }
        }

        lock (_cacheSync)
        {
            _metadataCache = nextCache;
        }

        return ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(observations);
    }

    private static unsafe uint[] EnumerateProcessIds()
    {
        var capacity = 1024;
        while (capacity <= 65536)
        {
            var buffer = new uint[capacity];
            uint bytesNeeded;
            int succeeded;
            fixed (uint* ptr = buffer)
            {
                succeeded = K32EnumProcesses(ptr, (uint)(buffer.Length * sizeof(uint)), out bytesNeeded);
            }

            if (succeeded == 0)
            {
                return Array.Empty<uint>();
            }

            var count = (int)(bytesNeeded / sizeof(uint));
            if (count < buffer.Length)
            {
                return buffer[..count];
            }

            capacity *= 2;
        }

        return Array.Empty<uint>();
    }

    private static unsafe string? QueryExecutablePath(nint processHandle)
    {
        Span<char> initialBuffer = stackalloc char[1024];
        var size = (uint)initialBuffer.Length;
        fixed (char* ptr = initialBuffer)
        {
            if (QueryFullProcessImageNameW(processHandle, 0, ptr, ref size) != 0 && size > 0)
            {
                return new string(initialBuffer[..(int)size]);
            }
        }

        if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
        {
            return null;
        }

        var largeBuffer = new char[32768];
        size = (uint)largeBuffer.Length;
        fixed (char* ptr = largeBuffer)
        {
            if (QueryFullProcessImageNameW(processHandle, 0, ptr, ref size) != 0 && size > 0)
            {
                return new string(largeBuffer, 0, (int)size);
            }
        }

        return null;
    }

    private static string ResolveDisplayName(string identity)
    {
        if (Path.IsPathRooted(identity) &&
            (string.IsNullOrEmpty(WindowsDirectoryPrefix) ||
             !identity.StartsWith(WindowsDirectoryPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var productName = FileVersionInfo.GetVersionInfo(identity).ProductName;
                if (!string.IsNullOrWhiteSpace(productName))
                {
                    return productName.Trim();
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        var name = Path.GetFileNameWithoutExtension(identity);
        foreach (var suffix in new[] { "-Win64-Shipping", "-Win64-Test", "-Shipping", "-Win64" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        return string.Join(' ', name.Replace('_', ' ').Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ResolveWindowsDirectoryPrefix()
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return string.IsNullOrWhiteSpace(windowsDir)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(windowsDir) + Path.DirectorySeparatorChar;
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

    private readonly record struct CachedProcessMetadata(string ExecutableIdentity, string DisplayName);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public readonly long ToTicks() => (long)(((ulong)HighDateTime << 32) | LowDateTime);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe int K32EnumProcesses(uint* lpidProcess, uint cb, out uint lpcbNeeded);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, int bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetProcessTimes(
        nint hProcess,
        out FileTime lpCreationTime,
        out FileTime lpExitTime,
        out FileTime lpKernelTime,
        out FileTime lpUserTime);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern unsafe int QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int CloseHandle(nint hObject);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);
}
