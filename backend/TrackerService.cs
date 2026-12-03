using System.Text.Json;

namespace ChestCounter;

/// <summary>
/// Hosts the ReplayTracker, resilient Linux FileSystemWatcher + polling fallback,
/// state mutations (manual chests, odds toggles, overlay settings, config), and SSE broadcasts.
/// </summary>
public sealed class TrackerService : IDisposable
{
    private readonly object _sync = new();
    private readonly Store _store;
    private readonly Config _config;
    private readonly TrackerData _data;
    private readonly ReplayTracker _tracker;
    private readonly SseHub _sse;
    private readonly FriendsRoomService _room;
    private readonly string? _cliReplayDir;
    private readonly DateTime _sessionStartUtc = DateTime.UtcNow;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();

    private ResolvedReplayDir _replayDir;
    private FileSystemWatcher? _watcher;
    private string? _watchedPath;
    private Task? _loopTask;
    private Task? _catalogTask;

    public TrackerService(string dataDir, string? cliReplayDir, SseHub sse)
    {
        _cliReplayDir = cliReplayDir;
        _sse = sse;
        _store = new Store(dataDir);
        ErrorLog.FilePath = _store.ErrorLogPath;

        _config = _store.LoadConfig() ?? new Config();
        _config.Overlay ??= new OverlaySettings();
        _config.Overlay.Normalize();
        L.Set(_config.Language ?? "en");
        _config.ApplyTimeSettings();

        _replayDir = ReplayDirectoryResolver.Resolve(_cliReplayDir, _config.DemosFolder);
        if (string.IsNullOrWhiteSpace(_config.DemosFolder) && _replayDir.Exists)
        {
            _config.DemosFolder = _replayDir.Path;
        }
        _store.SaveConfig(_config);

        _data = _store.LoadData();
        _tracker = new ReplayTracker(_store, _config, _data, _sync)
        {
            GetReplayDir = () => _replayDir.Path,
            OnProgress = BroadcastState,
            StopRequested = () => _cts.IsCancellationRequested,
        };
        _tracker.UpgradeIfNeeded();
        TreasureCatalog.LoadCached(_store.Folder);

        _room = new FriendsRoomService(
            getCurrentTotal: GetCurrentTotalChests,
            getLastMatchChests: GetLastMatchChests,
            getOrCreateRoom: GetOrCreateRoomRecord,
            saveRoomRoster: SaveRoomRoster,
            saveRoomPrefs: SaveRoomPrefs,
            onChanged: BroadcastState,
            initialUrl: _config.FriendRoomUrl ?? "",
            initialUsername: _config.FriendUsername ?? "");
    }

    public FriendsRoomService Room => _room;

    private int GetCurrentTotalChests()
    {
        lock (_sync)
        {
            return Profiles.View(_data, _config).TotalChests;
        }
    }

    private int GetLastMatchChests()
    {
        lock (_sync)
        {
            if (_tracker.IsLive && _tracker.LiveMatch != null && _tracker.LiveMatch.ChestsOpened > 0)
            {
                return _tracker.LiveMatch.ChestsOpened;
            }
            var last = Profiles.View(_data, _config).Matches
                .OrderByDescending(m => m.MatchStartUtc ?? m.AnalyzedAtUtc)
                .FirstOrDefault();
            return last?.ChestsOpened ?? 0;
        }
    }

    private RoomBaseline GetOrCreateRoomRecord(string normalizedUrl, int currentTotal)
    {
        lock (_sync)
        {
            _data.RoomBaselines ??= new Dictionary<string, RoomBaseline>(StringComparer.OrdinalIgnoreCase);
            if (_data.RoomBaselines.TryGetValue(normalizedUrl, out var existing))
            {
                existing.Roster ??= new Dictionary<string, RoomPeerRecord>(StringComparer.OrdinalIgnoreCase);
                return existing;
            }
            var created = new RoomBaseline
            {
                BaselineChests = currentTotal,
                FirstJoinedUtc = DateTime.UtcNow,
                Roster = new Dictionary<string, RoomPeerRecord>(StringComparer.OrdinalIgnoreCase),
            };
            _data.RoomBaselines[normalizedUrl] = created;
            _store.SaveData(_data);
            return created;
        }
    }

    private void SaveRoomRoster(string normalizedUrl, IEnumerable<RoomPeerRecord> records)
    {
        lock (_sync)
        {
            _data.RoomBaselines ??= new Dictionary<string, RoomBaseline>(StringComparer.OrdinalIgnoreCase);
            if (!_data.RoomBaselines.TryGetValue(normalizedUrl, out var room)) return;
            room.Roster = records.ToDictionary(r => r.Username, r => r, StringComparer.OrdinalIgnoreCase);
            _store.SaveData(_data);
        }
    }

    private void SaveRoomPrefs(string url, string username)
    {
        lock (_sync)
        {
            _config.FriendRoomUrl = url;
            _config.FriendUsername = username;
            _store.SaveConfig(_config);
        }
    }

    public ResolvedReplayDir ReplayDir => _replayDir;
    public string DataDir => _store.Folder;

    public int RunOnce()
    {
        return _tracker.Scan(ignoreQuietPeriod: true);
    }

    public void Start()
    {
        EnsureWatcher();
        _loopTask = Task.Run(() => WatchLoopAsync(_cts.Token));
        _catalogTask = Task.Run(() => CatalogRefreshLoopAsync(_cts.Token));
        TriggerScan();
    }

    public void TriggerScan()
    {
        if (_wake.CurrentCount == 0)
        {
            try { _wake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    public string GetStateJson()
    {
        lock (_sync)
        {
            var payload = StatsMapper.BuildState(
                _data,
                _config,
                _tracker,
                _replayDir,
                _watcher != null,
                _store.Folder,
                _sessionStartUtc,
                _room.GetSnapshot());
            return JsonSerializer.Serialize(payload, StatsMapper.JsonOptions);
        }
    }

    public OverlaySettings GetOverlaySettings()
    {
        lock (_sync)
        {
            _config.Overlay ??= new OverlaySettings();
            _config.Overlay.Normalize();
            return _config.Overlay;
        }
    }

    public void AddManualChests(int amount)
    {
        if (amount == 0) return;
        lock (_sync)
        {
            Profiles.AddManual(_data, _config, amount);
            _store.SaveData(_data);
        }
        _room.NotifyLocalTotalChanged();
        BroadcastState();
    }

    public bool RemoveManualEntry(string id)
    {
        bool removed;
        lock (_sync)
        {
            removed = Profiles.RemoveManual(_data, _config, id);
            if (removed) _store.SaveData(_data);
        }
        if (removed)
        {
            _room.NotifyLocalTotalChanged();
            BroadcastState();
        }
        return removed;
    }

    public bool ToggleOddsItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return false;
        bool nowOwned;
        lock (_sync)
        {
            var view = Profiles.View(_data, _config);
            var currentlyOwned = view.ObtainedIds.Any(x => x.Equals(itemId, StringComparison.OrdinalIgnoreCase));
            nowOwned = !currentlyOwned;
            Profiles.SetObtained(_data, _config, itemId, nowOwned);
            _store.SaveData(_data);
        }
        BroadcastState();
        return nowOwned;
    }

    public OverlaySettings UpdateOverlay(OverlayPatch patch)
    {
        OverlaySettings updated;
        lock (_sync)
        {
            var ov = _config.Overlay ?? new OverlaySettings();
            if (patch.Layout != null) ov.Layout = patch.Layout;
            if (patch.Opacity.HasValue) ov.Opacity = patch.Opacity.Value;
            if (patch.TextScale.HasValue) ov.TextScale = patch.TextScale.Value;
            if (patch.UiScale.HasValue) ov.UiScale = patch.UiScale.Value;
            if (patch.Visible.HasValue) ov.Visible = patch.Visible.Value;
            if (patch.Locked.HasValue) ov.Locked = patch.Locked.Value;
            if (patch.X.HasValue) ov.X = patch.X.Value;
            if (patch.Y.HasValue) ov.Y = patch.Y.Value;
            if (patch.Rows != null && patch.Rows.Count > 0) ov.Rows = patch.Rows;
            ov.Normalize();
            _config.Overlay = ov;
            _store.SaveConfig(_config);
            updated = ov;
        }
        BroadcastState();
        return updated;
    }

    public void UpdateSettings(SettingsPatch patch)
    {
        var dirChanged = false;
        lock (_sync)
        {
            if (patch.ReplayDir != null)
            {
                _config.DemosFolder = patch.ReplayDir.Trim();
                _replayDir = ReplayDirectoryResolver.Resolve(
                    string.IsNullOrWhiteSpace(patch.ReplayDir) ? _cliReplayDir : null,
                    _config.DemosFolder);
                dirChanged = true;
            }
            if (patch.Profile != null)
            {
                _config.Profile = string.IsNullOrWhiteSpace(patch.Profile) ? null : patch.Profile;
            }
            if (patch.LiveUpdate.HasValue) _config.LiveUpdate = patch.LiveUpdate.Value;
            if (patch.ShowSquadTotal.HasValue) _config.ShowSquadTotal = patch.ShowSquadTotal.Value;
            _store.SaveConfig(_config);
        }
        if (dirChanged)
        {
            DisposeWatcher();
            EnsureWatcher();
            TriggerScan();
        }
        BroadcastState();
    }

    public void BroadcastState()
    {
        if (_sse.ClientCount == 0) return;
        _sse.Broadcast("state", GetStateJson());
    }

    private void EnsureWatcher()
    {
        var path = _replayDir.Path;
        if (_watcher != null && string.Equals(_watchedPath, path, StringComparison.Ordinal))
        {
            if (!Directory.Exists(path))
            {
                DisposeWatcher();
            }
            return;
        }

        DisposeWatcher();
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            var w = new FileSystemWatcher(path, "*.replay")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };
            w.Created += (_, _) => TriggerScan();
            w.Changed += (_, _) => TriggerScan();
            w.Renamed += (_, _) => TriggerScan();
            w.Error += (_, _) =>
            {
                // inotify limit or directory recreated: fall back cleanly to polling and re-attach
                DisposeWatcher();
                TriggerScan();
            };
            _watcher = w;
            _watchedPath = path;
            Console.WriteLine($"[Watcher] Watching {path}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Watcher] Falling back to polling for {path}: {ex.Message}");
            _watcher = null;
            _watchedPath = null;
        }
    }

    private void DisposeWatcher()
    {
        try { _watcher?.Dispose(); } catch { }
        _watcher = null;
        _watchedPath = null;
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                EnsureWatcher();
                var changed = false;
                if (_tracker.Scan() > 0) changed = true;
                if (_tracker.UpdateLive()) changed = true;
                if (changed)
                {
                    _room.NotifyLocalTotalChanged();
                    BroadcastState();
                }

                // Poll faster while a replay is finalizing or pending; otherwise resilient 4s polling fallback
                var delayMs = _tracker.IsFinishing ? 1500 : (_tracker.HasPending ? 2500 : 4000);
                await _wake.WaitAsync(delayMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WatchLoop] Error: {ex.Message}");
                try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task CatalogRefreshLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await TreasureCatalog.RefreshAsync(_store.Folder))
                {
                    BroadcastState();
                }
                await Task.Delay(TimeSpan.FromHours(2), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(TimeSpan.FromMinutes(15), ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _room.Dispose();
        DisposeWatcher();
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _wake.Dispose();
        _cts.Dispose();
    }
}

public sealed record ManualChestRequest(int Amount);
public sealed record OddsToggleRequest(string Id);
public sealed record OverlayPatch(
    string? Layout = null,
    int? Opacity = null,
    int? TextScale = null,
    int? UiScale = null,
    bool? Visible = null,
    bool? Locked = null,
    int? X = null,
    int? Y = null,
    List<OverlayRowConfig>? Rows = null);
public sealed record SettingsPatch(
    string? ReplayDir = null,
    string? Profile = null,
    bool? LiveUpdate = null,
    bool? ShowSquadTotal = null);
