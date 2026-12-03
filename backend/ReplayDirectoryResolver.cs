namespace ChestCounter;

public sealed record ResolvedReplayDir(string Path, string Source, bool Exists);

/// <summary>
/// Resolves the Fortnite replay directory on Linux (and Windows for local dev) in strict priority order:
/// 1. CLI argument (--replay-dir / --demos)
/// 2. FORTNITE_REPLAY_DIR environment variable
/// 3. Local JSON config file (config.json -> DemosFolder)
/// 4. Automatic Linux Wine / Proton prefix detection
/// </summary>
public static class ReplayDirectoryResolver
{
    public static ResolvedReplayDir Resolve(string? cliArg, string? configDir)
    {
        if (!string.IsNullOrWhiteSpace(cliArg))
        {
            var p = ExpandPath(cliArg);
            return new ResolvedReplayDir(p, "cli", Directory.Exists(p));
        }

        var env = Environment.GetEnvironmentVariable("FORTNITE_REPLAY_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            var p = ExpandPath(env);
            return new ResolvedReplayDir(p, "env", Directory.Exists(p));
        }

        if (!string.IsNullOrWhiteSpace(configDir))
        {
            var p = ExpandPath(configDir);
            return new ResolvedReplayDir(p, "config", Directory.Exists(p));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsLinux())
        {
            var candidates = GetLinuxCandidates(home).ToList();
            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate))
                {
                    return new ResolvedReplayDir(candidate, "auto-detected", true);
                }
            }
            // Default to the primary EGLv2 Proton/Wine path even if Fortnite hasn't created Demos yet.
            var primary = candidates[0];
            return new ResolvedReplayDir(primary, "auto-default", false);
        }

        // Fallback for local Windows development / testing
        var winDefault = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FortniteGame", "Saved", "Demos");
        return new ResolvedReplayDir(winDefault, "auto-default", Directory.Exists(winDefault));
    }

    public static IEnumerable<string> GetLinuxCandidates(string home)
    {
        const string demosSuffix = "AppData/Local/FortniteGame/Saved/Demos";

        // 1. Primary requested Epic Games Launcher v2 (EGLv2) Wine/Proton prefix
        yield return Path.Combine(home, ".local/share/com.epicgames.eglv2/compat/compatdata/Fortnite/pfx/drive_c/users/steamuser", demosSuffix);

        // 2. Heroic Games Launcher common prefixes
        yield return Path.Combine(home, "Games/Heroic/Prefixes/default/Fortnite/pfx/drive_c/users/steamuser", demosSuffix);
        yield return Path.Combine(home, "Games/Heroic/Prefixes/Fortnite/pfx/drive_c/users/steamuser", demosSuffix);
        yield return Path.Combine(home, "Games/Heroic/Prefixes/default/Fortnite/drive_c/users/steamuser", demosSuffix);

        // 3. Dynamically scan common prefix roots (Heroic, Steam compatdata, Bottles, Lutris, ~/.wine)
        foreach (var path in ScanPrefixRoot(Path.Combine(home, "Games/Heroic/Prefixes"), demosSuffix))
            yield return path;

        foreach (var path in ScanPrefixRoot(Path.Combine(home, ".local/share/Steam/steamapps/compatdata"), demosSuffix))
            yield return path;

        foreach (var path in ScanPrefixRoot(Path.Combine(home, ".steam/steam/steamapps/compatdata"), demosSuffix))
            yield return path;

        foreach (var path in ScanPrefixRoot(Path.Combine(home, ".local/share/bottles/bottles"), demosSuffix))
            yield return path;

        foreach (var path in ScanUsersDir(Path.Combine(home, "Games/epic-games-store/drive_c/users"), demosSuffix))
            yield return path;

        foreach (var path in ScanUsersDir(Path.Combine(home, ".wine/drive_c/users"), demosSuffix))
            yield return path;
    }

    private static IEnumerable<string> ScanPrefixRoot(string root, string demosSuffix)
    {
        if (!Directory.Exists(root)) yield break;
        string[] dirs;
        try { dirs = Directory.GetDirectories(root); }
        catch { yield break; }

        foreach (var dir in dirs)
        {
            foreach (var usersDir in new[]
            {
                Path.Combine(dir, "pfx/drive_c/users"),
                Path.Combine(dir, "drive_c/users"),
            })
            {
                foreach (var p in ScanUsersDir(usersDir, demosSuffix))
                    yield return p;
            }
        }
    }

    private static IEnumerable<string> ScanUsersDir(string usersDir, string demosSuffix)
    {
        if (!Directory.Exists(usersDir)) yield break;
        string[] users;
        try { users = Directory.GetDirectories(usersDir); }
        catch { yield break; }

        foreach (var u in users)
        {
            var name = Path.GetFileName(u);
            if (name.Equals("Public", StringComparison.OrdinalIgnoreCase)) continue;
            var demos = Path.Combine(u, demosSuffix);
            if (Directory.Exists(demos))
                yield return demos;
        }
    }

    public static string ExpandPath(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed == "~")
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            trimmed = trimmed == "~" ? home : Path.Combine(home, trimmed[2..]);
        }
        return Path.GetFullPath(trimmed);
    }
}
