using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ModFixer.Core;

public enum GameStore
{
    Steam,
    EpicGames,
    Manual
}

/// <param name="Root">Install root — the folder that contains <c>MarvelGame/</c>.</param>
public sealed record GameInstall(string Root, GameStore Store)
{
    public string DisplayStore => Store switch
    {
        GameStore.Steam => "Steam",
        GameStore.EpicGames => "Epic Games",
        _ => "Manual"
    };
}

/// <summary>
/// Resolves the Marvel Rivals install directory from Steam library folders and the
/// Epic Games Launcher manifests (the "Repak-X method" referenced in the design plan).
/// </summary>
public static partial class GameLocator
{
    /// <summary>Marvel Rivals Steam application id.</summary>
    public const string SteamAppId = "2767030";

    private const string SteamFolderName = "MarvelRivals";

    /// <summary>Relative path from the install root down to the cooked content directory.</summary>
    public static readonly string ContentRelativePath = Path.Combine("MarvelGame", "Marvel", "Content");

    /// <summary>Every install we can find, Steam first.</summary>
    public static IReadOnlyList<GameInstall> DetectAll()
    {
        var found = new List<GameInstall>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var install in FindSteamInstalls().Concat(FindEpicInstalls()))
        {
            if (seen.Add(Path.GetFullPath(install.Root)))
            {
                found.Add(install);
            }
        }

        return found;
    }

    public static GameInstall? Detect() => DetectAll().FirstOrDefault();

    /// <summary>True when the game's own files are in there: a ~mods folder stays behind when the game is moved or uninstalled.</summary>
    public static bool LooksLikeGameRoot(string root) => File.Exists(Path.Combine(PaksDir(root), "global.utoc"));

    /// <summary>Cooked content directory — the runtime value of <c>FPaths::ProjectContentDir()</c>.</summary>
    public static string ContentDir(string gameRoot) => Path.Combine(gameRoot, ContentRelativePath);

    /// <summary>Cooked container directory, and the home of global.utoc.</summary>
    public static string PaksDir(string gameRoot) => Path.Combine(ContentDir(gameRoot), "Paks");

    /// <summary>
    /// Where the game keeps its settings and hotfixes. On Linux it runs under Proton, so that is in its Wine prefix:
    /// steamapps/common/MarvelRivals/… → steamapps/compatdata/2767030/pfx/…
    /// </summary>
    public static string SavedFolder(string paksFolder)
    {
        if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Marvel", "Saved");
        var steamapps = Path.GetFullPath(Path.Combine(paksFolder, "../../../../../.."));
        return Path.Combine(steamapps, "compatdata", SteamAppId, "pfx", "drive_c", "users", "steamuser", "AppData", "Local", "Marvel", "Saved");
    }

    /// <summary>
    /// Default folder the scanner walks for mods. <c>~mods</c> under Paks is where the
    /// engine loads loose mod containers from, so that is where players put them.
    /// </summary>
    public static string DefaultModsFolder(string gameRoot) =>
        Path.Combine(PaksDir(gameRoot), "~mods");

    #region Steam

    private static IEnumerable<GameInstall> FindSteamInstalls()
    {
        var steamRoots = OperatingSystem.IsWindows()
            ? new[] { ReadSteamInstallPath() }.OfType<string>()
            : LinuxSteamRoots();

        // A library can be listed by more than one root (~/.steam/steam is usually a symlink).
        var libraries = steamRoots
            .SelectMany(EnumerateSteamLibraries)
            .Select(ResolveDirectoryLink)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var library in libraries)
        {
            var candidate = Path.Combine(library, "steamapps", "common", SteamFolderName);
            if (LooksLikeGameRoot(candidate))
            {
                yield return new GameInstall(candidate, GameStore.Steam);
            }
        }
    }

    /// <summary>
    /// Native, Debian/Ubuntu-packaged and Flatpak Steam. The game runs under Proton, so the install
    /// itself has the same layout as on Windows.
    /// </summary>
    private static IEnumerable<string> LinuxSteamRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".steam", "root"),
            Path.Combine(home, ".local", "share", "Steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
            Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam")
        ];

        return candidates.Where(Directory.Exists);
    }

    /// <summary>Follows a symlinked directory to its target so the same library is not listed twice.</summary>
    private static string ResolveDirectoryLink(string path)
    {
        try
        {
            var target = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true);
            return Path.TrimEndingDirectorySeparator(target?.FullName ?? Path.GetFullPath(path));
        }
        catch (IOException)
        {
            return Path.GetFullPath(path);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadSteamInstallPath()
    {
        // HKCU is written per-user by the client; HKLM is the machine-wide installer key.
        string?[] candidates =
        [
            ReadRegistryString(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
        ];

        return candidates
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!.Replace('/', '\\'))
            .FirstOrDefault(Directory.Exists);
    }

    /// <summary>
    /// Parses libraryfolders.vdf for every configured library root. The file is Valve's
    /// KeyValues format; we only need the quoted "path" entries, so a targeted regex beats
    /// pulling in a full VDF parser.
    /// </summary>
    private static IEnumerable<string> EnumerateSteamLibraries(string steamRoot)
    {
        yield return steamRoot;

        var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;

        string text;
        try
        {
            text = File.ReadAllText(vdf);
        }
        catch (IOException)
        {
            yield break;
        }

        foreach (Match match in VdfPathRegex().Matches(text))
        {
            // VDF escapes backslashes (Windows paths only; Linux paths have none).
            var path = match.Groups["path"].Value.Replace(@"\\", @"\");
            if (Directory.Exists(path)) yield return path;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadRegistryString(RegistryKey hive, string subKey, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    #endregion

    #region Epic Games

    private static IEnumerable<GameInstall> FindEpicInstalls()
    {
        var manifestDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");

        if (!Directory.Exists(manifestDir)) yield break;

        string[] manifests;
        try
        {
            manifests = Directory.GetFiles(manifestDir, "*.item");
        }
        catch (IOException)
        {
            yield break;
        }

        foreach (var manifest in manifests)
        {
            var location = ReadEpicInstallLocation(manifest);
            if (location is not null && LooksLikeGameRoot(location))
            {
                yield return new GameInstall(location, GameStore.EpicGames);
            }
        }
    }

    private static string? ReadEpicInstallLocation(string manifestFile)
    {
        try
        {
            using var stream = File.OpenRead(manifestFile);
            using var doc = JsonDocument.Parse(stream);
            return doc.RootElement.TryGetProperty("InstallLocation", out var location)
                ? location.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    #endregion

    [GeneratedRegex(@"""path""\s*""(?<path>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();
}
