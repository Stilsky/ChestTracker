using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChestCounter;

public sealed class ChestRecord
{
    public float TimeSeconds { get; set; }
    public string Kind { get; set; } = "";
    public string Blueprint { get; set; } = "";
    /// <summary>True when the chest was destroyed by the player instead of being opened.</summary>
    public bool Destroyed { get; set; }
    public List<string> Items { get; set; } = new();
    public List<string> TreasureItems { get; set; } = new();
}

public sealed class TreasureFind
{
    public string DisplayName => PrizeId != null ? TreasureNames.Friendly(PrizeId) : L.Name(Item);

    public string Item { get; set; } = "";
    public string RawItem { get; set; } = "";
    public string? PrizeId { get; set; }
    public bool FromGoldenChest { get; set; }
    public bool FromPrizeHandler { get; set; }
    public bool TimeExact { get; set; }
    public bool SourceDestroyed { get; set; }
    public string SourceLabel => SourceDestroyed ? $"{L.Name(SourceKind)} ({L.T("détruit", "destroyed", "destruido")})" : L.Name(SourceKind);
    public float? ObtainedAtSeconds { get; set; }
    public string SourceKind { get; set; } = "";
    public string SourceBlueprint { get; set; } = "";
    public bool SourceIsChest { get; set; } = true;
    public bool SourceCertain { get; set; }
    public List<string> AlsoPossible { get; set; } = new();
    public string? Teammate { get; set; }
}

public sealed class ManualEntry
{
    public const string Hand = "hand";
    public const string Estimate = "estimate";
    public const string Earlier = "earlier";

    public string Id { get; set; } = "";
    public int Chests { get; set; }
    public DateTime? AddedUtc { get; set; }
    public string Kind { get; set; } = Hand;
    public int? CareerMatches { get; set; }
    public DateTime? WeekFromUtc { get; set; }
}

public sealed class TeamChestCount
{
    public string Name { get; set; } = "";
    public string? EpicId { get; set; }
    public bool IsBot { get; set; }
    public int Chests { get; set; }
    public int Destroyed { get; set; }
}

public sealed class SeenPrize
{
    public string Player { get; set; } = "";
    public string PrizeId { get; set; } = "";
    public float TimeSeconds { get; set; }
}

public sealed class MatchRecord
{
    public string SessionId { get; set; } = "";
    public string ReplayFile { get; set; } = "";
    public DateTime AnalyzedAtUtc { get; set; }
    public DateTime? MatchStartUtc { get; set; }
    public int? DurationSeconds { get; set; }
    public string? Playlist { get; set; }
    public string? GameVersion { get; set; }
    public string? PlayerName { get; set; }
    public string? EpicId { get; set; }
    public bool TrackedByUsername { get; set; }
    public string? NotTrackedOwner { get; set; }
    public bool IsReplayOwner { get; set; }
    public int? Placement { get; set; }
    public int? TotalPlayers { get; set; }
    public int? Eliminations { get; set; }
    public int? DamageToPlayers { get; set; }
    public int ChestsOpened { get; set; }
    public int AmmoBoxesOpened { get; set; }
    public int OtherContainersOpened { get; set; }
    public Dictionary<string, int> OtherInteractions { get; set; } = new();
    public int AnalyzerVersion { get; set; } = 1;
    public bool IsBattleRoyale { get; set; } = true;
    public string? Map { get; set; }
    public bool IsCustomMatch { get; set; }
    public List<ChestRecord> Chests { get; set; } = new();
    public List<TreasureFind> TreasureFinds { get; set; } = new();
    public List<TreasureFind> TeamTreasureFinds { get; set; } = new();
    public List<SeenPrize> SeenPrizes { get; set; } = new();
    public List<TeamChestCount> TeamChests { get; set; } = new();
    public int TeamChestsOpened { get; set; }
    public int VehicleSeconds { get; set; }
    public int VehicleMeters { get; set; }
    public int UnrecordedVehicleLoot { get; set; }

    [JsonIgnore] public bool VehicleChestsMissing => UnrecordedVehicleLoot >= 3;
}

public sealed class OverlayRowConfig
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class OverlaySettings
{
    public string Layout { get; set; } = "simple";
    public int Opacity { get; set; } = 88;
    public int TextScale { get; set; } = 100;
    public int UiScale { get; set; } = 100;
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; } = true;
    public int X { get; set; } = 24;
    public int Y { get; set; } = 24;
    public List<OverlayRowConfig> Rows { get; set; } = DefaultRows();

    public static List<OverlayRowConfig> DefaultRows() => new()
    {
        new() { Id = "global", Enabled = true },
        new() { Id = "opened", Enabled = true },
        new() { Id = "broken", Enabled = true },
        new() { Id = "rare", Enabled = true },
        new() { Id = "sprite", Enabled = true },
        new() { Id = "cursed", Enabled = true },
        new() { Id = "jeweled", Enabled = false },
        new() { Id = "liquid", Enabled = false },
        new() { Id = "buried", Enabled = false },
        new() { Id = "wanted", Enabled = false },
    };

    public void Normalize()
    {
        Layout = Layout is "simple" or "minimal" or "stacked" or "hero" ? Layout : "simple";
        Opacity = Math.Clamp(Opacity, 0, 100);
        TextScale = Math.Clamp(TextScale, 75, 135);
        UiScale = Math.Clamp(UiScale, 35, 135);
        var defaults = DefaultRows();
        var validIds = defaults.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Rows ??= new List<OverlayRowConfig>();
        Rows = Rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Id) && validIds.Contains(r.Id))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OverlayRowConfig { Id = g.First().Id.ToLowerInvariant(), Enabled = g.First().Enabled })
            .ToList();
        foreach (var def in defaults)
        {
            if (Rows.All(r => !r.Id.Equals(def.Id, StringComparison.OrdinalIgnoreCase)))
            {
                Rows.Add(new OverlayRowConfig { Id = def.Id, Enabled = def.Enabled });
            }
        }
    }
}

public sealed class RoomPeerRecord
{
    public string Username { get; set; } = "";
    public int Total { get; set; }
    public int Last { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class RoomBaseline
{
    public int BaselineChests { get; set; }
    public DateTime FirstJoinedUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, RoomPeerRecord> Roster { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class Config
{
    public string? Language { get; set; } = "en";
    public string? Profile { get; set; }
    public string DemosFolder { get; set; } = "";
    public string TimeZone { get; set; } = "local";
    public string ClockFormat { get; set; } = "auto";
    public bool LiveUpdate { get; set; } = true;
    public int LiveIntervalSeconds { get; set; } = 30;
    public bool ShowSquadTotal { get; set; } = true;
    public string FriendUsername { get; set; } = "";
    public string FriendRoomUrl { get; set; } = "";
    public OverlaySettings Overlay { get; set; } = new();

    public void ApplyTimeSettings()
    {
        TimeZone = TimeZone == "utc" ? "utc" : "local";
        ClockFormat = ClockFormat is "12" or "24" ? ClockFormat : "auto";
        L.UtcTimes = TimeZone == "utc";
        L.ClockFormat = ClockFormat;
    }
}

public sealed class TrackerData
{
    public int Version { get; set; } = 1;
    public int AnalyzerVersion { get; set; } = 1;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public List<MatchRecord> Matches { get; set; } = new();
    public Dictionary<string, string> ProcessedFiles { get; set; } = new();
    public Dictionary<string, int> ManualChests { get; set; } = new();
    public Dictionary<string, List<ManualEntry>> ManualHistory { get; set; } = new();
    public Dictionary<string, List<string>> Obtained { get; set; } = new();

    /// <summary>First-seen chest count baseline per normalized WebSocket room link.</summary>
    public Dictionary<string, RoomBaseline> RoomBaselines { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore] public List<string> ObtainedIds { get; set; } = new();
    [JsonIgnore] public int ManualAdjust { get; set; }
    [JsonIgnore] public List<ManualEntry> ManualEntries { get; set; } = new();

    [JsonIgnore] public int CountedChests => Matches.Sum(m => m.ChestsOpened);
    [JsonIgnore] public int TotalChests => Math.Max(0, CountedChests + ManualAdjust);
    [JsonIgnore] public int TeamChests => Matches.Sum(m => m.TeamChestsOpened);
    [JsonIgnore] public int SquadChests => TotalChests + TeamChests;
}

/// <summary>Reads/writes JSON files atomically in the XDG data/config folder.</summary>
public sealed class Store
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Folder { get; }

    public static string DefaultFolder()
    {
        if (OperatingSystem.IsLinux())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
            {
                return Path.Combine(xdg, "chesttracker");
            }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".config", "chesttracker");
        }
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "ChestTracker");
    }

    public string ConfigPath => Path.Combine(Folder, "config.json");
    public string DataPath => Path.Combine(Folder, "data.json");
    public string ErrorLogPath => Path.Combine(Folder, "errors.log");

    public Store(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
    }

    public Config? LoadConfig()
    {
        var cfg = Load<Config>(ConfigPath);
        cfg?.Overlay?.Normalize();
        return cfg;
    }

    public void SaveConfig(Config config)
    {
        config.Overlay ??= new OverlaySettings();
        config.Overlay.Normalize();
        Save(ConfigPath, config);
    }

    public TrackerData LoadData() => Load<TrackerData>(DataPath) ?? new TrackerData { AnalyzerVersion = ReplayAnalyzer.CurrentVersion };
    public void SaveData(TrackerData data) => Save(DataPath, data);

    private static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception ex)
        {
            var backup = path + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, backup, overwrite: true);
            Console.Error.WriteLine($"Unreadable file ({ex.Message}), backup saved to: {backup}");
            return null;
        }
    }

    private static void Save<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
