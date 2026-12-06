using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TwitchAutoTitler.Bridge;

public static unsafe class Exports
{
    private static PluginHost? _host;
    private static Mutex? _lease;
    private static readonly object Sync = new();

    [UnmanagedCallersOnly(EntryPoint = "titler_initialize", CallConvs = [typeof(CallConvCdecl)])]
    public static int Initialize(byte* directory, byte* clientId)
    {
        try
        {
            lock (Sync)
            {
                if (_host is not null) return 0;
                var smokeOutput = Environment.GetEnvironmentVariable("TITLER_TEST_OUTPUT");
                var leaseName = string.IsNullOrWhiteSpace(smokeOutput)
                    ? @"Local\TwitchAutoTitler"
                    : @"Local\TwitchAutoTitler.OBS-Smoke";
                _lease = new Mutex(false, leaseName, out var created);
                if (!created) { _lease.Dispose(); _lease = null; return 0; }
                _host = new PluginHost(Read(directory), Read(clientId));
                _host.Start();
                return 1;
            }
        }
        catch { _lease?.Dispose(); _lease = null; return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "titler_observe", CallConvs = [typeof(CallConvCdecl)])]
    public static void Observe(byte* json)
    {
        try
        {
            var value = JsonSerializer.Deserialize(Read(json), BridgeJsonContext.Default.ObsInput);
            if (value is not null) _host?.Observe(value);
        }
        catch
        {
            _host?.Observe(new ObsInput(false, false, null, null, [], true));
            _host?.ReportError("OBS observation could not be read; automation is held.");
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "titler_command", CallConvs = [typeof(CallConvCdecl)])]
    public static int Command(byte* json)
    {
        try
        {
            var command = JsonSerializer.Deserialize(Read(json), BridgeJsonContext.Default.PluginCommand);
            return command is not null && _host?.Submit(command) == true ? 1 : 0;
        }
        catch { _host?.ReportError("The command could not be read."); return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "titler_snapshot", CallConvs = [typeof(CallConvCdecl)])]
    public static byte* Snapshot()
    {
        try
        {
            var host = _host;
            if (host is null) return null;
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(host.Snapshot(), BridgeJsonContext.Default.PluginSnapshot));
            var result = (byte*)NativeMemory.Alloc((nuint)bytes.Length + 1);
            bytes.CopyTo(new Span<byte>(result, bytes.Length));
            result[bytes.Length] = 0;
            return result;
        }
        catch { return null; }
    }

    [UnmanagedCallersOnly(EntryPoint = "titler_free", CallConvs = [typeof(CallConvCdecl)])]
    public static void Free(byte* data) => NativeMemory.Free(data);

    [UnmanagedCallersOnly(EntryPoint = "titler_shutdown", CallConvs = [typeof(CallConvCdecl)])]
    public static void Shutdown()
    {
        try
        {
            PluginHost? host;
            lock (Sync) { host = _host; _host = null; }
            host?.StopAsync().GetAwaiter().GetResult();
        }
        catch { }
        finally { _lease?.Dispose(); _lease = null; }
    }

    private static string Read(byte* value)
    {
        if (value is null) throw new ArgumentNullException(nameof(value));
        var length = 0;
        while (length < 1024 * 1024 && value[length] != 0) length++;
        if (length == 1024 * 1024) throw new ArgumentException("Input is too large.");
        return Encoding.UTF8.GetString(value, length);
    }
}
