using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TwitchAutoTitler.Infrastructure;

public sealed record SteamInstalledGame(string AppId, string Name, string InstallDirectory);

public sealed class SteamInstalledGameCatalog
{
    private static readonly Regex LibraryPathPattern = new(
        "\\\"path\\\"\\s*\\\"((?:\\\\.|[^\\\"\\\\])*)\\\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SteamValuePattern = new(
        "(?m)^\\s*\\\"(?<key>[^\\\"]+)\\\"\\s*\\\"((?:\\\\.|[^\\\"\\\\])*)\\\"\\s*$",
        RegexOptions.CultureInvariant);

    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(10);

    private readonly Func<IReadOnlyList<string>> _getLibraryRoots;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();
    private SteamInstalledGame[] _games;
    private DateTimeOffset _lastLoadedUtc;

    public SteamInstalledGameCatalog(TimeProvider? timeProvider = null)
        : this(FindLibraryRoots, timeProvider)
    {
    }

    public SteamInstalledGameCatalog(IEnumerable<string> libraryRoots, TimeProvider? timeProvider = null)
        : this(
            () =>
            {
                ArgumentNullException.ThrowIfNull(libraryRoots);
                return libraryRoots.Where(root => !string.IsNullOrWhiteSpace(root)).ToArray();
            },
            timeProvider)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
    }

    private SteamInstalledGameCatalog(Func<IReadOnlyList<string>> getLibraryRoots, TimeProvider? timeProvider)
    {
        _getLibraryRoots = getLibraryRoots ?? throw new ArgumentNullException(nameof(getLibraryRoots));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _games = LoadGames(_getLibraryRoots());
        _lastLoadedUtc = _timeProvider.GetUtcNow();
    }

    public SteamInstalledGame? FindGameForExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathRooted(executablePath))
        {
            return null;
        }

        string fullExecutablePath;
        try
        {
            fullExecutablePath = Path.GetFullPath(executablePath);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }

        SteamInstalledGame[] snapshot;
        lock (_sync)
        {
            snapshot = _games;
        }

        var match = snapshot.FirstOrDefault(game => IsWithinDirectory(fullExecutablePath, game.InstallDirectory));
        if (match is not null)
        {
            return match;
        }

        lock (_sync)
        {
            var now = _timeProvider.GetUtcNow();
            if (now - _lastLoadedUtc >= RefreshCooldown)
            {
                _games = LoadGames(_getLibraryRoots());
                _lastLoadedUtc = now;
            }

            snapshot = _games;
        }

        return snapshot.FirstOrDefault(game => IsWithinDirectory(fullExecutablePath, game.InstallDirectory));
    }

    private static SteamInstalledGame[] LoadGames(IEnumerable<string> libraryRoots) =>
        libraryRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .SelectMany(ReadInstalledGames)
            .OrderByDescending(game => game.InstallDirectory.Length)
            .ToArray();

    private static IReadOnlyList<SteamInstalledGame> ReadInstalledGames(string libraryRoot)
    {
        string steamAppsDirectory;
        try
        {
            steamAppsDirectory = Path.Combine(Path.GetFullPath(libraryRoot), "steamapps");
            if (!Directory.Exists(steamAppsDirectory)) return Array.Empty<SteamInstalledGame>();
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return Array.Empty<SteamInstalledGame>();
        }

        string[] manifests;
        try
        {
            manifests = Directory.EnumerateFiles(steamAppsDirectory, "appmanifest_*.acf", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<SteamInstalledGame>();
        }

        var games = new List<SteamInstalledGame>();
        foreach (var manifest in manifests)
        {
            string content;
            try
            {
                content = File.ReadAllText(manifest);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var appId = Path.GetFileNameWithoutExtension(manifest).Split('_').LastOrDefault();
            var name = ReadSteamValue(content, "name");
            var installDirectoryName = ReadSteamValue(content, "installdir");
            if (!uint.TryParse(appId, out _) || string.IsNullOrWhiteSpace(name) ||
                string.IsNullOrWhiteSpace(installDirectoryName) ||
                installDirectoryName is "." or ".." ||
                installDirectoryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !string.Equals(Path.GetFileName(installDirectoryName), installDirectoryName, StringComparison.Ordinal))
            {
                continue;
            }

            string installDirectory;
            try
            {
                installDirectory = Path.GetFullPath(Path.Combine(steamAppsDirectory, "common", installDirectoryName));
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
            {
                continue;
            }

            if (Directory.Exists(installDirectory))
            {
                games.Add(new SteamInstalledGame(appId, name, Path.TrimEndingDirectorySeparator(installDirectory)));
            }
        }

        return games;
    }

    private static IReadOnlyList<string> FindLibraryRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var libraryRoots = new List<string>();
        var steamRoots = new[]
        {
            ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
        };

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        IEnumerable<string> candidateRoots = steamRoots.OfType<string>();
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            candidateRoots = candidateRoots.Append(Path.Combine(programFilesX86, "Steam"));
        }

        foreach (var root in candidateRoots.Where(Directory.Exists))
        {
            var normalizedRoot = Path.GetFullPath(root);
            if (!roots.Add(normalizedRoot)) continue;
            libraryRoots.Add(normalizedRoot);

            var libraryFoldersPath = Path.Combine(normalizedRoot, "steamapps", "libraryfolders.vdf");
            string content;
            try
            {
                content = File.ReadAllText(libraryFoldersPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (Match match in LibraryPathPattern.Matches(content))
            {
                var libraryPath = UnescapeSteamString(match.Groups[1].Value);
                if (string.IsNullOrWhiteSpace(libraryPath)) continue;
                try
                {
                    var normalizedLibraryPath = Path.GetFullPath(libraryPath);
                    if (roots.Add(normalizedLibraryPath)) libraryRoots.Add(normalizedLibraryPath);
                }
                catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
                {
                }
            }
        }

        return libraryRoots;
    }

    private static string? ReadRegistryValue(RegistryKey hive, string subKey, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static string? ReadSteamValue(string content, string key)
    {
        foreach (Match match in SteamValuePattern.Matches(content))
        {
            if (string.Equals(match.Groups["key"].Value, key, StringComparison.OrdinalIgnoreCase))
            {
                return UnescapeSteamString(match.Groups[1].Value);
            }
        }

        return null;
    }

    private static string UnescapeSteamString(string value) =>
        value.Replace("\\\\", "\\", StringComparison.Ordinal)
            .Replace("\\\"", "\"", StringComparison.Ordinal);

    private static bool IsWithinDirectory(string executablePath, string directory)
    {
        var prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        return executablePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
