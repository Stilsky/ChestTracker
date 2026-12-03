using System.Text.Json;

namespace ChestCounter;

/// <summary>
/// Maps TrackerData + Config + TreasureCatalog into the exact JSON payload consumed by
/// dashboard.html and /overlay.
/// </summary>
public static class StatsMapper
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static object BuildState(
        TrackerData rawData,
        Config config,
        ReplayTracker tracker,
        ResolvedReplayDir replayDir,
        bool watcherActive,
        string dataDir,
        DateTime sessionStartUtc)
    {
        var view = Profiles.View(rawData, config);
        var currentProfile = Profiles.Current(rawData, config);
        var allProfiles = Profiles.List(rawData);

        var matches = view.Matches
            .OrderByDescending(m => m.MatchStartUtc ?? m.AnalyzedAtUtc)
            .ToList();

        // Count opened vs destroyed across all counted matches
        var allChests = matches.SelectMany(m => m.Chests).ToList();
        var replayDestroyed = allChests.Count(c => c.Destroyed);
        var replayTotal = view.CountedChests;
        var replayOpened = Math.Max(0, replayTotal - replayDestroyed);
        var manualSum = view.ManualAdjust;
        var totalChests = view.TotalChests;
        var openedTotal = Math.Max(0, replayOpened + manualSum);
        var teamChests = view.TeamChests;
        var squadChests = view.SquadChests;

        // Live match (in progress) if any
        var liveChests = tracker.LiveMatch?.ChestsOpened ?? 0;

        // Session: matches since app launch (or last 4 hours if matches exist in the last 4h)
        var sessionCutoff = sessionStartUtc.AddMinutes(-30);
        var sessionMatches = matches.Where(m => (m.MatchStartUtc ?? m.AnalyzedAtUtc) >= sessionCutoff).ToList();
        var sessionChests = sessionMatches.Sum(m => m.ChestsOpened) + liveChests;

        var lastMatch = matches.FirstOrDefault();
        var lastOpened = lastMatch != null ? lastMatch.Chests.Count(c => !c.Destroyed) : 0;
        var lastDestroyed = lastMatch != null ? lastMatch.Chests.Count(c => c.Destroyed) : 0;
        var lastTotal = lastMatch?.ChestsOpened ?? 0;

        var avgPerMatch = matches.Count > 0 ? Math.Round((double)replayTotal / matches.Count, 1) : 0.0;
        var bestMatch = matches.Count > 0 ? matches.Max(m => m.ChestsOpened) : 0;

        var ownTreasures = matches.Sum(m => m.TreasureFinds.Count);
        var teamTreasures = matches.Sum(m => m.TeamTreasureFinds.Count);
        var chestsPerTreasure = ownTreasures > 0 ? (int)Math.Round((double)replayTotal / ownTreasures) : 0;

        // Chest types breakdown (matching dashboard.html's exact 8 categories)
        var typeCounts = ClassifyChestTypes(allChests);

        // Daily breakdown (grouped by local date, newest first)
        var today = DateTime.Now.Date;
        var yesterday = today.AddDays(-1);
        var daily = matches
            .GroupBy(m => L.Shown(m.MatchStartUtc ?? m.AnalyzedAtUtc).Date)
            .OrderByDescending(g => g.Key)
            .Select(g =>
            {
                var dOpened = g.Sum(m => m.Chests.Count(c => !c.Destroyed));
                var dDestroyed = g.Sum(m => m.Chests.Count(c => c.Destroyed));
                var dTotal = g.Sum(m => m.ChestsOpened);
                if (dOpened + dDestroyed == 0 && dTotal > 0) dOpened = dTotal;
                var label = g.Key == today
                    ? "Today"
                    : g.Key == yesterday
                        ? "Yesterday"
                        : g.Key.ToString("ddd, MMM d", System.Globalization.CultureInfo.InvariantCulture);
                return new
                {
                    date = g.Key.ToString("yyyy-MM-dd"),
                    label,
                    isToday = g.Key == today,
                    opened = dOpened,
                    destroyed = dDestroyed,
                    total = dTotal,
                    matches = g.Count(),
                };
            })
            .ToList();

        // Match history rows
        var matchRows = matches.Select(m =>
        {
            var whenUtc = m.MatchStartUtc ?? m.AnalyzedAtUtc;
            var mDestroyed = m.Chests.Count(c => c.Destroyed);
            var mOpened = Math.Max(0, m.ChestsOpened - mDestroyed);
            var foundItems = new List<object>();
            foreach (var f in m.TreasureFinds)
            {
                foundItems.Add(MapFoundItem(f, partyFound: false));
            }
            foreach (var f in m.TeamTreasureFinds)
            {
                foundItems.Add(MapFoundItem(f, partyFound: true));
            }
            return new
            {
                sessionId = m.SessionId,
                replayFile = m.ReplayFile,
                whenIso = whenUtc.ToUniversalTime().ToString("O"),
                when = FormatRelativeTime(whenUtc),
                mode = FriendlyPlaylist(m.Playlist),
                place = m.Placement.HasValue ? $"#{m.Placement.Value}" : "-",
                placement = m.Placement,
                opened = mOpened,
                destroyed = mDestroyed,
                total = m.ChestsOpened,
                kills = m.Eliminations ?? 0,
                damage = m.DamageToPlayers,
                foundItems,
            };
        }).ToList();

        // Treasure Hours from TreasureCatalog (content.json)
        var nowUtc = DateTime.UtcNow;
        var nextHour = TreasureCatalog.TreasureHours
            .Where(h => h.EndUtc > nowUtc)
            .OrderBy(h => h.StartUtc)
            .FirstOrDefault();

        var treasureHours = TreasureCatalog.TreasureHours
            .OrderByDescending(h => h.StartUtc)
            .Select(h =>
            {
                var gBoost = h.Boosts.GetValueOrDefault(TreasureCatalog.GoldOutfit, 1);
                var pBoost = h.Boosts.GetValueOrDefault(TreasureCatalog.PirateShop, 1);
                var vBoost = h.Boosts.GetValueOrDefault(TreasureCatalog.VehicleDecal, 1);
                var isSpecial = gBoost >= 20 || pBoost >= 5;
                return new
                {
                    startIso = h.StartUtc.ToUniversalTime().ToString("O"),
                    endIso = h.EndUtc.ToUniversalTime().ToString("O"),
                    confirmed = h.Confirmed,
                    special = isSpecial,
                    next = nextHour != null && h.StartUtc == nextHour.StartUtc,
                    buffs = new[]
                    {
                        new { label = "Gold Outfit", mult = FormatMult(gBoost) },
                        new { label = "Pirate Shop Access", mult = FormatMult(pBoost) },
                        new { label = "Vehicle & Decal", mult = FormatMult(vBoost) },
                    },
                };
            })
            .ToList();

        // Live Odds from TreasureCatalog + owned state (auto-ticked from replays OR manually toggled)
        var foundPrizeIds = matches
            .SelectMany(m => m.TreasureFinds)
            .Where(f => !string.IsNullOrEmpty(f.PrizeId))
            .Select(f => f.PrizeId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var obtainedSet = view.ObtainedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool IsOwned(TreasurePrize p) =>
            obtainedSet.Contains(p.Id) || p.PrizeIds.Any(pid => foundPrizeIds.Contains(pid));

        var liveOdds = BuildLiveOdds(nextHour, IsOwned);

        // Overlay value map (exact keys used by dashboard.html and /overlay)
        var overlayValues = new Dictionary<string, int>
        {
            ["global"] = totalChests,
            ["opened"] = openedTotal,
            ["broken"] = replayDestroyed,
            ["rare"] = typeCounts["rare"],
            ["sprite"] = typeCounts["sprite"],
            ["cursed"] = typeCounts["cursed"],
            ["jeweled"] = typeCounts["jeweled"],
            ["liquid"] = typeCounts["liquid"],
            ["buried"] = typeCounts["buried"],
            ["wanted"] = typeCounts["wanted"],
        };

        config.Overlay ??= new OverlaySettings();
        config.Overlay.Normalize();

        return new
        {
            hero = new
            {
                totalChests,
                countedChests = replayTotal,
                manualChests = manualSum,
                opened = openedTotal,
                destroyed = replayDestroyed,
                matchesCount = matches.Count,
                squadChests,
                teamChests,
            },
            records = new
            {
                sessionChests,
                sessionMatches = sessionMatches.Count,
                lastMatch = lastMatch == null ? null : new
                {
                    total = lastTotal,
                    opened = lastOpened,
                    destroyed = lastDestroyed,
                    mode = FriendlyPlaylist(lastMatch.Playlist),
                    placement = lastMatch.Placement,
                    placeOrdinal = lastMatch.Placement.HasValue ? OrdinalEn(lastMatch.Placement.Value) : "-",
                },
                avgPerMatch,
                bestMatch,
                treasuresCount = ownTreasures,
                teamTreasuresCount = teamTreasures,
                chestsPerTreasure,
            },
            chestTypes = new object[]
            {
                new { id = "normal", name = "Normal", color = "#E8C36A", iconKey = "open", count = typeCounts["normal"] },
                new { id = "rare", name = "Rare", color = "#22D3EE", iconKey = "rare", count = typeCounts["rare"] },
                new { id = "sprite", name = "Sprite Chest", color = "#A78BFA", iconKey = "sprite", count = typeCounts["sprite"] },
                new { id = "jeweled", name = "Jeweled Sprite", color = "#F87171", iconKey = "jeweled", count = typeCounts["jeweled"] },
                new { id = "cursed", name = "Cursed Sprite", color = "#A3E635", iconKey = "cursed", count = typeCounts["cursed"] },
                new { id = "liquid", name = "Liquid Gold Sprite", color = "#F5C842", iconKey = "liquid", count = typeCounts["liquid"] },
                new { id = "buried", name = "Buried", color = "#C4A484", iconKey = (string?)null, count = typeCounts["buried"] },
                new { id = "wanted", name = "Wanted Poster", color = "#F472B6", iconKey = "wanted", count = typeCounts["wanted"] },
            },
            daily,
            matches = matchRows,
            treasureHours,
            liveOdds,
            manualEntries = view.ManualEntries.Select(e => new
            {
                id = e.Id,
                chests = e.Chests,
                kind = e.Kind,
                addedUtc = e.AddedUtc?.ToUniversalTime().ToString("O"),
            }).ToList(),
            overlay = config.Overlay,
            overlayValues,
            status = new
            {
                replayDir = replayDir.Path,
                replayDirSource = replayDir.Source,
                replayDirExists = Directory.Exists(replayDir.Path),
                watcherActive,
                isLive = tracker.IsLive,
                liveChests,
                isScanning = tracker.IsScanning,
                scanDone = tracker.ScanDone,
                scanTotal = tracker.ScanTotal,
                profile = currentProfile == null ? null : new { key = currentProfile.Key, name = currentProfile.Name },
                profiles = allProfiles.Select(p => new { key = p.Key, name = p.Name, matches = p.Matches, chests = p.Chests }).ToList(),
                dataDir,
                version = AppInfo.VersionText,
                updatedAtUtc = DateTime.UtcNow.ToString("O"),
            },
        };
    }

    private static Dictionary<string, int> ClassifyChestTypes(List<ChestRecord> chests)
    {
        var counts = new Dictionary<string, int>
        {
            ["normal"] = 0,
            ["rare"] = 0,
            ["sprite"] = 0,
            ["jeweled"] = 0,
            ["cursed"] = 0,
            ["liquid"] = 0,
            ["buried"] = 0,
            ["wanted"] = 0,
        };

        foreach (var c in chests)
        {
            var bp = (c.Blueprint ?? "").ToLowerInvariant();
            var kind = ChestKinds.Canonical(c.Kind ?? "");

            if (bp.Contains("jeweled") || bp.Contains("jewel"))
            {
                counts["jeweled"]++;
            }
            else if (bp.Contains("cursed") || bp.Contains("curse"))
            {
                counts["cursed"]++;
            }
            else if (bp.Contains("liquid") || bp.Contains("liquidgold") || bp.Contains("gold_sprite"))
            {
                counts["liquid"]++;
            }
            else if (kind == ChestKinds.PosterChest || bp.Contains("spriteposter") || bp.Contains("wanted") || bp.Contains("booty"))
            {
                counts["wanted"]++;
            }
            else if (kind == ChestKinds.Buried || bp.Contains("buried"))
            {
                counts["buried"]++;
            }
            else if (kind == ChestKinds.Extraction || bp.Contains("sprite") || bp.Contains("relic") || bp.Contains("extraction"))
            {
                counts["sprite"]++;
            }
            else if (kind == ChestKinds.Rare || bp.Contains("rarechest") || bp.Contains("legendary") || bp.Contains("rare_chest"))
            {
                counts["rare"]++;
            }
            else
            {
                counts["normal"]++;
            }
        }
        return counts;
    }

    private static object MapFoundItem(TreasureFind f, bool partyFound)
    {
        var prize = !string.IsNullOrEmpty(f.PrizeId) ? TreasureCatalog.Find(f.PrizeId) : null;
        var rarityClass = prize?.Kind switch
        {
            TreasureCatalog.GoldOutfit or TreasureCatalog.PirateShop => "rarity-mythic-fill",
            TreasureCatalog.VehicleDecal or TreasureCatalog.PickaxeOrBackBling => "rarity-epic-fill",
            _ => "rarity-rare-fill",
        };
        var name = prize != null
            ? (prize.Kind == TreasureCatalog.PirateShop ? "TOKEN" : prize.Name.ToUpperInvariant())
            : f.DisplayName.ToUpperInvariant();
        var img = prize?.Image ?? "/assets/treasures/token.webp";
        return new
        {
            name,
            img,
            rarityClass,
            partyFound,
        };
    }

    private static List<object> BuildLiveOdds(TreasureHour? nextHour, Func<TreasurePrize, bool> isOwned)
    {
        var oddsByKind = TreasureCatalog.Odds.ToDictionary(o => o.Kind, o => o.OneIn);
        var allPrizes = TreasureCatalog.Weeks.SelectMany(w => w.Prizes).ToList();

        int? Buffed(string kind, int baseOneIn)
        {
            if (nextHour != null && nextHour.Boosts.TryGetValue(kind, out var mult) && mult > 1.0)
            {
                return Math.Max(1, (int)Math.Round(baseOneIn / mult));
            }
            return null;
        }

        string LocalOrRemoteImage(TreasurePrize p)
        {
            // Prefer bundled local treasure asset if available, otherwise remote HTTPS URL
            return p.Image ?? "/assets/treasures/token.webp";
        }

        List<object> ItemsFor(string kind) => allPrizes
            .Where(p => p.Kind == kind)
            .Select(p => (object)new
            {
                id = p.Id,
                label = p.Name,
                img = LocalOrRemoteImage(p),
                owned = isOwned(p),
                padded = false,
                infinite = false,
            })
            .ToList();

        var outfitBase = oddsByKind.GetValueOrDefault(TreasureCatalog.GoldOutfit, 1562500);
        var pirateBase = oddsByKind.GetValueOrDefault(TreasureCatalog.PirateShop, 137500);
        var carBase = oddsByKind.GetValueOrDefault(TreasureCatalog.VehicleDecal, 7813);
        var pickaxeBase = oddsByKind.GetValueOrDefault(TreasureCatalog.PickaxeOrBackBling, 568);
        var jamBase = oddsByKind.GetValueOrDefault(TreasureCatalog.JamTrack, 391);
        var loadingBase = oddsByKind.GetValueOrDefault(TreasureCatalog.LoadingScreen, 272);
        var gizmoBase = oddsByKind.GetValueOrDefault(TreasureCatalog.Gizmo, 127);

        // Combined "Any Treasure" odds
        double sumP = 0;
        foreach (var o in TreasureCatalog.Odds) sumP += 1.0 / o.OneIn;
        var anyBase = sumP > 0 ? Math.Max(1, (int)Math.Round(1.0 / sumP)) : 21;

        var pirate = TreasureCatalog.PirateShopAccess;
        return new List<object>
        {
            new
            {
                id = "gold-outfit",
                name = (string?)null,
                baseOdds = outfitBase,
                buffOdds = Buffed(TreasureCatalog.GoldOutfit, outfitBase),
                rarityClass = "rarity-mythic-fill",
                items = ItemsFor(TreasureCatalog.GoldOutfit),
            },
            new
            {
                id = "pirate-shop",
                name = (string?)null,
                baseOdds = pirateBase,
                buffOdds = Buffed(TreasureCatalog.PirateShop, pirateBase),
                rarityClass = "rarity-mythic-fill",
                items = new object[]
                {
                    new
                    {
                        id = pirate.Id,
                        label = pirate.Name,
                        img = LocalOrRemoteImage(pirate),
                        owned = isOwned(pirate),
                        padded = true,
                        infinite = false,
                    },
                },
            },
            new
            {
                id = "vehicle-decal",
                name = (string?)null,
                baseOdds = carBase,
                buffOdds = Buffed(TreasureCatalog.VehicleDecal, carBase),
                rarityClass = "rarity-epic-fill",
                items = ItemsFor(TreasureCatalog.VehicleDecal),
            },
            new
            {
                id = "treasure-set-a",
                name = "Pickaxe or Back Bling",
                baseOdds = pickaxeBase,
                buffOdds = Buffed(TreasureCatalog.PickaxeOrBackBling, pickaxeBase),
                rarityClass = "rarity-epic-fill",
                items = ItemsFor(TreasureCatalog.PickaxeOrBackBling),
            },
            new
            {
                id = "treasure-set-b",
                name = (string?)null,
                baseOdds = jamBase,
                buffOdds = Buffed(TreasureCatalog.JamTrack, jamBase),
                rarityClass = "rarity-rare-fill",
                items = ItemsFor(TreasureCatalog.JamTrack),
            },
            new
            {
                id = "treasure-set-c",
                name = (string?)null,
                baseOdds = loadingBase,
                buffOdds = Buffed(TreasureCatalog.LoadingScreen, loadingBase),
                rarityClass = "rarity-rare-fill",
                items = ItemsFor(TreasureCatalog.LoadingScreen),
            },
            new
            {
                id = "gizmo-any",
                name = (string?)null,
                baseOdds = gizmoBase,
                buffOdds = (int?)null,
                rarityClass = "rarity-rare-fill",
                items = new object[]
                {
                    new
                    {
                        id = "gizmo",
                        label = "Gizmo (Any)",
                        img = "https://cdn.fortnite.bot/s43treasure/gizmo-smuggler-key.webp",
                        owned = false,
                        padded = true,
                        infinite = true,
                    },
                },
            },
            new
            {
                id = "any-treasure",
                name = "Any Treasure",
                baseOdds = anyBase,
                buffOdds = (int?)null,
                rarityClass = (string?)null,
                items = Array.Empty<object>(),
            },
        };
    }

    private static string FormatMult(double mult) =>
        Math.Abs(mult - Math.Round(mult)) < 0.001 ? $"{(int)Math.Round(mult)}×" : $"{mult:0.#}×";

    private static string OrdinalEn(int n)
    {
        var suffix = (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return $"{n}{suffix}";
    }

    public static string FriendlyPlaylist(string? playlist)
    {
        if (string.IsNullOrWhiteSpace(playlist)) return "BR";
        var p = playlist.ToLowerInvariant();
        var zb = p.Contains("nobuild");
        var prefix = zb ? "ZB " : "BR ";
        if (p.Contains("solo")) return prefix + "Solo";
        if (p.Contains("duo")) return prefix + "Duos";
        if (p.Contains("trio")) return prefix + "Trios";
        if (p.Contains("squad")) return prefix + "Squads";
        return playlist.Replace("Playlist_", "", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatRelativeTime(DateTime utc)
    {
        var u = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var diff = DateTime.UtcNow - u;
        if (diff.TotalSeconds < 60) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 7) return $"{(int)diff.TotalDays}d ago";
        return L.Shown(u).ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture);
    }
}
