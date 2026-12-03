namespace ChestCounter;

/// <summary>
/// Watches the Fortnite Demos folder, analyzes every finished replay once and accumulates the results.
/// Preserves the exact readiness, quiet period, live-match probing, and analysis behavior of LED-N/Fortnite-ChestCounter.
/// </summary>
public sealed class ReplayTracker
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FinalizedQuietPeriod = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan OldReplayAge = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AbandonedLiveAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ParseTimeout = TimeSpan.FromMinutes(3);

    private readonly object _sync;
    private readonly Store _store;
    private readonly Config _config;
    private readonly TrackerData _data;
    private readonly Dictionary<string, long> _lastSeenSize = new();

    public ReplayTracker(Store store, Config config, TrackerData data, object? sync = null)
    {
        _sync = sync ?? new object();
        _store = store;
        _config = config;
        _data = data;

        foreach (var key in _data.ProcessedFiles
            .Where(kv => kv.Value.StartsWith("autre joueur", StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList())
        {
            _data.ProcessedFiles.Remove(key);
        }
    }

    public TrackerData Data => _data;
    public bool HasPending { get; private set; }
    public bool IsFinishing { get; private set; }
    public bool IsScanning { get; private set; }
    public int ScanDone { get; private set; }
    public int ScanTotal { get; private set; }
    public Func<string> GetReplayDir { get; set; } = () => "";
    public Action? OnProgress { get; set; }
    public Func<bool>? StopRequested { get; set; }

    private static void ReleaseMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

    public static string FileKey(FileInfo f) => $"{f.Name}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";

    public IEnumerable<FileInfo> ReplayFiles()
    {
        var path = GetReplayDir();
        if (string.IsNullOrWhiteSpace(path)) return Enumerable.Empty<FileInfo>();
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return Enumerable.Empty<FileInfo>();
        try
        {
            return dir.EnumerateFiles("*.replay", SearchOption.TopDirectoryOnly).OrderBy(f => f.LastWriteTimeUtc).ToList();
        }
        catch
        {
            return Enumerable.Empty<FileInfo>();
        }
    }

    public IEnumerable<FileInfo> UnprocessedFiles()
    {
        lock (_sync)
        {
            return ReplayFiles().Where(f => !_data.ProcessedFiles.ContainsKey(FileKey(f))).ToList();
        }
    }

    public int BacklogCount() => UnprocessedFiles().Count(f => ReplayHeaderProbe.IsLive(f.FullName) != true);

    private sealed record Outcome(MatchRecord? Match = null, bool Updated = false, string? Skipped = null, string? Error = null);

    public int Scan(bool ignoreQuietPeriod = false)
    {
        HasPending = false;
        IsFinishing = false;
        var ready = new List<FileInfo>();
        foreach (var file in UnprocessedFiles().ToList())
        {
            file.Refresh();
            if (!file.Exists) continue;
            if (!IsReady(file, ignoreQuietPeriod))
            {
                HasPending = true;
                continue;
            }
            ready.Add(file);
        }
        if (ready.Count == 0) return 0;

        IsScanning = true;
        ScanDone = 0;
        ScanTotal = ready.Count;
        OnProgress?.Invoke();

        var added = 0;
        try
        {
            for (var i = 0; i < ready.Count; i++)
            {
                var file = ready[i];
                var outcome = Process(file);
                if (_liveFile == file.FullName) ClearLive();
                if (outcome.Match != null)
                {
                    added++;
                    Console.WriteLine($"[Replay] Parsed {file.Name}: {outcome.Match.ChestsOpened} chests ({outcome.Match.Chests.Count(c => c.Destroyed)} destroyed), {outcome.Match.TreasureFinds.Count} treasures");
                }
                else if (outcome.Error != null)
                {
                    Console.Error.WriteLine($"[Replay] Error {file.Name}: {outcome.Error}");
                }
                else if (outcome.Skipped != null)
                {
                    Console.WriteLine($"[Replay] Skipped {file.Name}: {outcome.Skipped}");
                }

                ScanDone = i + 1;
                OnProgress?.Invoke();
                if (StopRequested?.Invoke() == true) break;
            }
        }
        finally
        {
            IsScanning = false;
            ScanDone = 0;
            ScanTotal = 0;
        }
        return added;
    }

    private bool IsReady(FileInfo file, bool ignoreQuietPeriod)
    {
        var live = ReplayHeaderProbe.IsLive(file.FullName);
        var quietFor = DateTime.UtcNow - file.LastWriteTimeUtc;
        if (live == true)
        {
            return quietFor > AbandonedLiveAge;
        }
        if (live == false && (ignoreQuietPeriod || quietFor > OldReplayAge))
        {
            return true;
        }

        var stable = _lastSeenSize.TryGetValue(file.FullName, out var size) && size == file.Length;
        _lastSeenSize[file.FullName] = file.Length;

        if (live == null)
        {
            return stable && quietFor > TimeSpan.FromMinutes(2);
        }
        if (!ReplayHeaderProbe.KeyMissing(file.FullName))
        {
            IsFinishing = true;
            return stable && quietFor >= FinalizedQuietPeriod;
        }
        return stable && quietFor > QuietPeriod;
    }

    private Outcome Process(FileInfo file)
    {
        var key = FileKey(file);

        if (ReplayHeaderProbe.IsLive(file.FullName) == true && ReplayHeaderProbe.KeyMissing(file.FullName))
        {
            lock (_sync)
            {
                _data.ProcessedFiles[key] = "incomplete";
                _store.SaveData(_data);
            }
            return new Outcome(Skipped: "incomplete replay");
        }

        MatchRecord record;
        try
        {
            record = Analyze(file, ParseTimeout);
        }
        catch (Exception ex)
        {
            var message = (ex as AggregateException)?.InnerException?.Message ?? ex.Message;
            ErrorLog.Write($"Unreadable replay: {file.FullName} ({file.Length} bytes, {file.LastWriteTime:yyyy-MM-dd HH:mm:ss})", ex);
            lock (_sync)
            {
                _data.ProcessedFiles[key] = "error: " + message;
                _store.SaveData(_data);
            }
            return new Outcome(Error: $"{file.Name}: {message}");
        }

        record.ReplayFile = file.Name;

        lock (_sync)
        {
            if (GameModes.WhyNot(record) is { } notCounted)
            {
                _data.Matches.RemoveAll(m => m.SessionId == record.SessionId);
                _data.ProcessedFiles[key] = "autre mode: " + (record.Playlist ?? "?");
                _store.SaveData(_data);
                return new Outcome(Skipped: notCounted);
            }

            var existing = _data.Matches.FirstOrDefault(m => m.SessionId == record.SessionId);
            if (existing != null && existing.AnalyzerVersion >= record.AnalyzerVersion)
            {
                _data.ProcessedFiles[key] = record.SessionId;
                _store.SaveData(_data);
                return new Outcome(Skipped: "already counted");
            }

            if (existing != null)
            {
                record.AnalyzedAtUtc = existing.AnalyzedAtUtc;
                _data.Matches.Remove(existing);
            }

            _data.Matches.Add(record);
            _data.ProcessedFiles[key] = record.SessionId;
            _store.SaveData(_data);
            if (_liveFile == file.FullName) ClearLive();

            if (string.IsNullOrEmpty(_config.Profile))
            {
                _config.Profile = Profiles.Key(record);
                try { _store.SaveConfig(_config); } catch { }
            }

            return new Outcome(record, Updated: existing != null);
        }
    }

    private MatchRecord Analyze(FileInfo file, TimeSpan timeout)
    {
        byte[] bytes;
        using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }

        MatchRecord? result = null;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                result = new ReplayAnalyzer().Analyze(ms, file.Name, "");
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
            Name = "ReplayAnalysis",
        };
        worker.Start();
        if (!worker.Join(timeout))
        {
            throw new TimeoutException("Replay analysis timed out");
        }
        bytes = Array.Empty<byte>();
        ReleaseMemory();
        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        return result!;
    }

    // ---- Live match ----
    private string? _liveFile;
    private long _liveSize = -1;
    private DateTime _liveParsedUtc = DateTime.MinValue;
    public MatchRecord? LiveMatch { get; private set; }
    public bool IsLive => _liveFile != null && !_liveNotCounted;
    private bool _liveNotCounted;
    private bool _liveMapKnown;

    private void ClearLive()
    {
        _liveNotCounted = false;
        _liveMapKnown = false;
        _liveFile = null;
        _liveSize = -1;
        LiveMatch = null;
    }

    public bool UpdateLive()
    {
        var file = UnprocessedFiles()
            .Where(f => DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromMinutes(3))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault(f => ReplayHeaderProbe.IsLive(f.FullName) == true);

        if (file == null)
        {
            var had = _liveFile != null;
            if (had && (!File.Exists(_liveFile) || DateTime.UtcNow - File.GetLastWriteTimeUtc(_liveFile!) > TimeSpan.FromMinutes(5)))
            {
                ClearLive();
                return true;
            }
            return false;
        }

        var started = false;
        if (file.FullName != _liveFile)
        {
            ClearLive();
            _liveFile = file.FullName;
            started = true;
        }

        if (!_liveMapKnown)
        {
            var map = ReplayHeaderProbe.Map(file.FullName);
            if (map == null && !started) return false;
            _liveMapKnown = map != null;
            _liveNotCounted = map != null && !GameModes.IsSeasonMap(map);
            if (_liveNotCounted) return true;
        }
        if (_liveNotCounted) return started;

        if (!_config.LiveUpdate || ReplayHeaderProbe.KeyMissing(file.FullName)) return started;

        var interval = TimeSpan.FromSeconds(Math.Max(10, _config.LiveIntervalSeconds));
        if (file.Length == _liveSize || DateTime.UtcNow - _liveParsedUtc < interval) return started;

        MatchRecord record;
        try
        {
            record = Analyze(file, TimeSpan.FromSeconds(60));
        }
        catch
        {
            _liveParsedUtc = DateTime.UtcNow;
            return started;
        }
        _liveSize = file.Length;
        _liveParsedUtc = DateTime.UtcNow;

        var before = LiveMatch;
        LiveMatch = GameModes.Counts(record) ? record : null;
        var changed = before?.ChestsOpened != LiveMatch?.ChestsOpened
            || before?.TeamChestsOpened != LiveMatch?.TeamChestsOpened
            || before?.TreasureFinds.Count != LiveMatch?.TreasureFinds.Count
            || (before == null) != (LiveMatch == null);
        return changed || started;
    }

    public bool UpgradeIfNeeded()
    {
        if (_data.AnalyzerVersion >= ReplayAnalyzer.CurrentVersion) return false;
        var hadData = _data.Matches.Count > 0;
        foreach (var key in _data.ProcessedFiles.Where(kv => kv.Value != "skipped").Select(kv => kv.Key).ToList())
        {
            _data.ProcessedFiles.Remove(key);
        }
        _data.AnalyzerVersion = ReplayAnalyzer.CurrentVersion;
        _store.SaveData(_data);
        return hadData;
    }
}

public static class ReplayHeaderProbe
{
    public static string? Map(string path)
    {
        try
        {
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[Math.Min(fs.Length, 256 * 1024)];
                fs.ReadExactly(bytes);
            }
            using var ms = new MemoryStream(bytes, writable: false);
            var reader = new FortniteReplayReader.ReplayReader(null, Unreal.Core.Models.Enums.ParseMode.EventsOnly);
            var replay = reader.ReadReplay(ms);
            return replay.Header?.LevelNamesAndTimes?.Select(l => l.Item1).FirstOrDefault(l => !string.IsNullOrEmpty(l));
        }
        catch { return null; }
    }

    private const uint FileMagic = 0x1CA2E27F;

    public static bool KeyMissing(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs);
            if (br.ReadUInt32() != FileMagic) return true;
            var fileVersion = br.ReadUInt32();
            if (fileVersion >= 7)
            {
                var count = br.ReadInt32();
                if (count < 0 || count > 64) return true;
                fs.Seek(count * 20L, SeekOrigin.Current);
            }
            fs.Seek(12, SeekOrigin.Current);
            var len = br.ReadInt32();
            fs.Seek(len < 0 ? -2L * len : len, SeekOrigin.Current);
            br.ReadUInt32();
            br.ReadInt64();
            br.ReadUInt32();
            if (br.ReadUInt32() == 0) return false;
            var keyLen = br.ReadInt32();
            if (keyLen <= 0 || keyLen > 256) return true;
            return br.ReadBytes(keyLen).All(b => b == 0);
        }
        catch { return true; }
    }

    public static bool? IsLive(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs);
            if (br.ReadUInt32() != FileMagic) return null;
            var fileVersion = br.ReadUInt32();
            if (fileVersion >= 7)
            {
                var count = br.ReadInt32();
                if (count < 0 || count > 64) return null;
                fs.Seek(count * 20L, SeekOrigin.Current);
            }
            br.ReadUInt32();
            br.ReadUInt32();
            br.ReadUInt32();
            var len = br.ReadInt32();
            if (len < 0) fs.Seek(-2L * len, SeekOrigin.Current);
            else fs.Seek(len, SeekOrigin.Current);
            return br.ReadUInt32() != 0;
        }
        catch { return null; }
    }
}
