using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class Program
{
    public static int Main(string[] args)
    {
        var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "processes";
        return command switch
        {
            "processes" or "process" => RunProcessProbe(args.Skip(1).ToArray()),
            "obs" => ObsProbeRunner.Run(args.Skip(1).ToArray()),
            "help" or "--help" or "-h" => PrintHelp(),
            _ => PrintHelp()
        };
    }

    private static int RunProcessProbe(string[] args)
    {
        var names = args
            .Select((value, index) => (value, index))
            .Where(pair => pair.value.Equals("--process", StringComparison.OrdinalIgnoreCase) && pair.index + 1 < args.Length)
            .Select(pair => args[pair.index + 1])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        WindowsObservationProbe.Run(names);
        return 0;
    }

    private static int PrintHelp()
    {
        Console.WriteLine("M0Probe processes [--process executable-name]...");
        Console.WriteLine("Outputs aggregate process/foreground evidence without process lists or window titles.");
        Console.WriteLine("M0Probe obs [--endpoint ws://127.0.0.1:4455] [--password <password>] [--attempts <count>]");
        Console.WriteLine("Runs a read-only OBS WebSocket 5 handshake and status snapshot; secrets and endpoint details are never printed.");
        return 0;
    }
}

internal static class WindowsObservationProbe
{
    public static void Run(IReadOnlyList<string> requestedNames)
    {
        Console.WriteLine("probe=windows-process-foreground");
        Console.WriteLine($"capturedAtUtc={DateTimeOffset.UtcNow:O}");

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
            Console.WriteLine($"processEnumeration=ok totalProcessCount={processes.Length}");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"processEnumeration=failed reason={ex.GetType().Name}");
            return;
        }

        var foreground = ReadForeground();
        if (foreground is null)
        {
            Console.WriteLine("foreground=unavailable");
        }
        else
        {
            Console.WriteLine($"foreground=available processName={foreground.ProcessName} executableName={foreground.ExecutableName} " +
                              $"startTimeAvailable={foreground.StartTimeAvailable} processIdentity={foreground.IdentityStatus}");
            Console.WriteLine("foregroundWindowTitle=omitted");
        }

        Console.WriteLine($"requestedProcessChecks={requestedNames.Count}");
        foreach (var requestedName in requestedNames)
        {
            var normalizedName = Path.GetFileNameWithoutExtension(requestedName.Trim());
            if (string.IsNullOrWhiteSpace(normalizedName))
            {
                continue;
            }

            Process[] matches;
            try
            {
                matches = Process.GetProcessesByName(normalizedName);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                Console.WriteLine($"requested name={normalizedName} instances=unknown identityAccess=error:{ex.GetType().Name}");
                continue;
            }

            var identities = matches.Select(ReadIdentity).ToArray();
            Console.WriteLine($"requested name={normalizedName} instances={matches.Length} " +
                              $"identityAccess={SummarizeAccess(identities)} startTimesAvailable={identities.Count(x => x.StartTimeAvailable)}");
            foreach (var process in matches)
            {
                process.Dispose();
            }
        }

        var protectedChecks = new List<ProcessIdentity>();
        TryReadProcessById(4, protectedChecks);
        foreach (var process in SafeGetProcessesByName("lsass"))
        {
            protectedChecks.Add(ReadIdentity(process));
            process.Dispose();
        }

        Console.WriteLine($"protectedProcessFixtureChecks={protectedChecks.Count} protectedIdentityAccess={SummarizeAccess(protectedChecks)}");
        foreach (var process in processes)
        {
            process.Dispose();
        }
    }

    private static ForegroundObservation? ReadForeground()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return null;
        }

        GetWindowThreadProcessId(window, out var processId);
        if (processId == 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(unchecked((int)processId));
            var identity = ReadIdentity(process);
            var processName = "unknown";
            try
            {
                processName = process.ProcessName;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // The foreground process can exit while it is being sampled.
            }

            return new ForegroundObservation(processName, identity.ExecutableName, identity.StartTimeAvailable, identity.Status);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void TryReadProcessById(int processId, ICollection<ProcessIdentity> output)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            output.Add(ReadIdentity(process));
        }
        catch (ArgumentException)
        {
            // The fixture is optional on a constrained Windows environment.
        }
    }

    private static Process[] SafeGetProcessesByName(string name)
    {
        try
        {
            return Process.GetProcessesByName(name);
        }
        catch (Win32Exception)
        {
            return Array.Empty<Process>();
        }
    }

    private static ProcessIdentity ReadIdentity(Process process)
    {
        string? executableName = null;
        var status = "unavailable";
        try
        {
            var path = process.MainModule?.FileName;
            executableName = string.IsNullOrWhiteSpace(path) ? null : Path.GetFileName(path);
            status = executableName is null ? "unavailable" : "ok";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            status = "access-denied";
        }
        catch (Win32Exception)
        {
            status = "error";
        }
        catch (InvalidOperationException)
        {
            status = "exited";
        }

        var startTimeAvailable = false;
        try
        {
            _ = process.StartTime;
            startTimeAvailable = true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Access denial and a process exiting are expected observations.
        }

        return new ProcessIdentity(executableName, status, startTimeAvailable);
    }

    private static string SummarizeAccess(IEnumerable<ProcessIdentity> identities)
    {
        var values = identities.Select(identity => identity.Status).Distinct(StringComparer.Ordinal).ToArray();
        return values.Length == 0 ? "none" : string.Join(',', values);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private sealed record ProcessIdentity(string? ExecutableName, string Status, bool StartTimeAvailable);
    private sealed record ForegroundObservation(string ProcessName, string? ExecutableName, bool StartTimeAvailable, string IdentityStatus);
}
