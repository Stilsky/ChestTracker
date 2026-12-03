using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ChestCounter;

public sealed record RoomJoinRequest(string Url, string Username, bool IncludeTotal = false);

public sealed class RoomPeer
{
    public string Username { get; set; } = "";
    public int Total { get; set; }
    public int Last { get; set; }
    public bool Online { get; set; }
    public bool IsSelf { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// WebSocket client for Friends rooms using compact Code + Data packets:
/// - HB-00: 80s keepalive heartbeat (prevents Cloudflare Workers idle disconnect)
/// - CU-01: Chest update { Code: "CU-01", Data: { User, Total, Last } }
/// - FS-00: Request full room sync on join
/// - FS-01: Full room sync { Code: "FS-01", Data: { Users: { Name: { Total, Last, Online } } } }
/// - LV-00: Leave notification { Code: "LV-00", Data: { User } } (marks user Offline while keeping their count)
/// </summary>
public sealed class FriendsRoomService : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(80);

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, RoomPeer> _roster = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<int> _getCurrentTotal;
    private readonly Func<int> _getLastMatchChests;
    private readonly Func<string, int, RoomBaseline> _getOrCreateRoom;
    private readonly Action<string, IEnumerable<RoomPeerRecord>> _saveRoomRoster;
    private readonly Action<string, string> _saveRoomPrefs;
    private readonly Action _onChanged;

    private CancellationTokenSource? _sessionCts;
    private ClientWebSocket? _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private string _url = "";
    private string _normalizedUrl = "";
    private string _username = "";
    private bool _includeTotal;
    private int _baselineChests;
    private bool _connected;
    private bool _connecting;
    private string? _error;

    public FriendsRoomService(
        Func<int> getCurrentTotal,
        Func<int> getLastMatchChests,
        Func<string, int, RoomBaseline> getOrCreateRoom,
        Action<string, IEnumerable<RoomPeerRecord>> saveRoomRoster,
        Action<string, string> saveRoomPrefs,
        Action onChanged,
        string initialUrl = "",
        string initialUsername = "")
    {
        _getCurrentTotal = getCurrentTotal;
        _getLastMatchChests = getLastMatchChests;
        _getOrCreateRoom = getOrCreateRoom;
        _saveRoomRoster = saveRoomRoster;
        _saveRoomPrefs = saveRoomPrefs;
        _onChanged = onChanged;
        _url = initialUrl;
        _username = initialUsername;
    }

    public static string NormalizeRoomUrl(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var scheme = uri.Scheme.ToLowerInvariant();
            var host = uri.Host.ToLowerInvariant();
            var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
            var path = uri.AbsolutePath.TrimEnd('/');
            var query = uri.Query;
            return $"{scheme}://{host}{port}{path}{query}";
        }
        return trimmed.TrimEnd('/');
    }

    public object GetSnapshot()
    {
        lock (_lock)
        {
            var currentTotal = _getCurrentTotal();
            var mySent = ComputeSentChestsLocked(currentTotal);
            var myLast = Math.Max(0, _getLastMatchChests());
            var myName = string.IsNullOrWhiteSpace(_username) ? "You" : _username;

            var list = new List<RoomPeer>();
            if (_connected || _connecting)
            {
                list.Add(new RoomPeer
                {
                    Username = myName,
                    Total = mySent,
                    Last = myLast,
                    Online = _connected,
                    IsSelf = true,
                    UpdatedUtc = DateTime.UtcNow,
                });
            }

            foreach (var p in _roster.Values)
            {
                if (p.Username.Equals(myName, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(p);
            }

            list = list
                .OrderByDescending(p => p.Total)
                .ThenBy(p => p.Username, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var onlineCount = list.Count(p => p.Online);

            return new
            {
                connected = _connected,
                connecting = _connecting,
                url = _url,
                username = _username,
                includeTotal = _includeTotal,
                baselineChests = _baselineChests,
                myChests = mySent,
                myLast,
                onlineCount,
                roomTotal = list.Sum(p => p.Total),
                error = _error,
                peers = list.Select(p => new
                {
                    username = p.Username,
                    chests = p.Total,
                    last = p.Last,
                    online = p.Online,
                    isSelf = p.IsSelf,
                }).ToList(),
            };
        }
    }

    public async Task JoinAsync(string rawUrl, string rawUsername, bool includeTotal)
    {
        var url = (rawUrl ?? "").Trim();
        var username = (rawUsername ?? "").Trim();
        if (username.Length > 20) username = username[..20];

        if (string.IsNullOrWhiteSpace(url) ||
            (!url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) &&
             !url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) ||
            !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            lock (_lock)
            {
                _error = "Enter a valid ws:// or wss:// server link";
            }
            _onChanged();
            return;
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            username = "Player";
        }

        await LeaveAsync(clearError: true);

        var normUrl = NormalizeRoomUrl(url);
        var currentTotal = _getCurrentTotal();
        var roomRecord = _getOrCreateRoom(normUrl, currentTotal);
        _saveRoomPrefs(url, username);

        CancellationTokenSource cts;
        lock (_lock)
        {
            _url = url;
            _normalizedUrl = normUrl;
            _username = username;
            _includeTotal = includeTotal;
            _baselineChests = roomRecord.BaselineChests;
            _connected = false;
            _connecting = true;
            _error = null;
            _roster.Clear();

            // Load previously seen friends for this room as Offline until they reply/sync
            if (roomRecord.Roster != null)
            {
                foreach (var kv in roomRecord.Roster)
                {
                    var name = string.IsNullOrWhiteSpace(kv.Value.Username) ? kv.Key : kv.Value.Username;
                    if (name.Equals(username, StringComparison.OrdinalIgnoreCase)) continue;
                    _roster[name] = new RoomPeer
                    {
                        Username = name,
                        Total = Math.Max(0, kv.Value.Total),
                        Last = Math.Max(0, kv.Value.Last),
                        Online = false,
                        IsSelf = false,
                        UpdatedUtc = kv.Value.UpdatedUtc,
                    };
                }
            }

            cts = new CancellationTokenSource();
            _sessionCts = cts;
        }
        _onChanged();

        _ = Task.Run(() => ConnectionLoopAsync(url, cts.Token));
    }

    public async Task LeaveAsync(bool clearError = true)
    {
        CancellationTokenSource? oldCts;
        ClientWebSocket? oldWs;
        string oldUsername;
        lock (_lock)
        {
            oldCts = _sessionCts;
            _sessionCts = null;
            oldWs = _ws;
            _ws = null;
            oldUsername = _username;
            _connected = false;
            _connecting = false;
            if (clearError) _error = null;
            foreach (var p in _roster.Values) p.Online = false;
        }

        if (oldWs != null && oldWs.State == WebSocketState.Open && !string.IsNullOrWhiteSpace(oldUsername))
        {
            try
            {
                var leaveJson = JsonSerializer.Serialize(new
                {
                    Code = "LV-00",
                    Data = new { User = oldUsername },
                });
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await SendTextDirectAsync(oldWs, leaveJson, timeout.Token);
                await oldWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Left room", timeout.Token);
            }
            catch { }
        }

        try { oldCts?.Cancel(); } catch { }
        try { oldWs?.Dispose(); } catch { }
        try { oldCts?.Dispose(); } catch { }

        _onChanged();
    }

    public bool RemoveOfflinePeer(string username)
    {
        if (string.IsNullOrWhiteSpace(username)) return false;
        var removed = false;
        lock (_lock)
        {
            if (_roster.TryGetValue(username.Trim(), out var peer) && !peer.Online)
            {
                removed = _roster.TryRemove(peer.Username, out _);
                if (removed) PersistRosterLocked();
            }
        }
        if (removed) _onChanged();
        return removed;
    }

    public void NotifyLocalTotalChanged()
    {
        bool isConnected;
        lock (_lock)
        {
            isConnected = _connected;
        }
        if (!isConnected) return;
        _ = Task.Run(SendMyUpdateAsync);
    }

    private int ComputeSentChestsLocked(int currentTotal)
    {
        if (_includeTotal) return Math.Max(0, currentTotal);
        return Math.Max(0, currentTotal - _baselineChests);
    }

    private void PersistRosterLocked()
    {
        if (string.IsNullOrWhiteSpace(_normalizedUrl)) return;
        var records = _roster.Values.Select(p => new RoomPeerRecord
        {
            Username = p.Username,
            Total = p.Total,
            Last = p.Last,
            UpdatedUtc = p.UpdatedUtc,
        }).ToList();
        _saveRoomRoster(_normalizedUrl, records);
    }

    private async Task ConnectionLoopAsync(string url, CancellationToken ct)
    {
        var backoffMs = 2000;
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            try
            {
                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.Zero;

                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(new Uri(url), connectCts.Token);
                }

                lock (_lock)
                {
                    if (ct.IsCancellationRequested) break;
                    _ws = ws;
                    _connected = true;
                    _connecting = false;
                    _error = null;
                }
                backoffMs = 2000;
                _onChanged();

                // Announce our current count & request full sync from peers
                await SendMyUpdateAsync();
                await SendTextDirectAsync(ws, JsonSerializer.Serialize(new { Code = "FS-00", Data = (object?)null }), ct);

                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pingTask = Task.Run(() => PingLoopAsync(ws, pingCts.Token), pingCts.Token);

                await ReceiveLoopAsync(ws, ct);

                pingCts.Cancel();
                try { await pingTask; } catch { }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _connected = false;
                        _connecting = true;
                        _error = $"Reconnecting ({ex.Message})";
                    }
                }
                _onChanged();
            }
            finally
            {
                lock (_lock)
                {
                    if (_ws == ws) _ws = null;
                    if (!ct.IsCancellationRequested) _connected = false;
                }
                try { ws?.Dispose(); } catch { }
            }

            if (ct.IsCancellationRequested) break;
            try
            {
                await Task.Delay(backoffMs, ct);
                backoffMs = Math.Min(15000, backoffMs * 2);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PingLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PingInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (ws.State != WebSocketState.Open) break;
            var pingJson = JsonSerializer.Serialize(new { Code = "HB-00", Data = (object?)null });
            await SendTextDirectAsync(ws, pingJson, ct);
        }
    }

    private async Task SendMyUpdateAsync()
    {
        ClientWebSocket? ws;
        string json;
        lock (_lock)
        {
            ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open) return;
            var total = ComputeSentChestsLocked(_getCurrentTotal());
            var last = Math.Max(0, _getLastMatchChests());
            json = JsonSerializer.Serialize(new
            {
                Code = "CU-01",
                Data = new
                {
                    User = _username,
                    Total = total,
                    Last = last,
                },
            });
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendTextDirectAsync(ws, json, timeout.Token);
        }
        catch { }
    }

    private async Task SendFullSyncAsync()
    {
        ClientWebSocket? ws;
        string json;
        lock (_lock)
        {
            ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open) return;
            var users = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(_username))
            {
                users[_username] = new
                {
                    Total = ComputeSentChestsLocked(_getCurrentTotal()),
                    Last = Math.Max(0, _getLastMatchChests()),
                    Online = true,
                };
            }
            foreach (var p in _roster.Values)
            {
                if (!users.ContainsKey(p.Username))
                {
                    users[p.Username] = new
                    {
                        Total = p.Total,
                        Last = p.Last,
                        Online = p.Online,
                    };
                }
            }
            json = JsonSerializer.Serialize(new
            {
                Code = "FS-01",
                Data = new { Users = users },
            });
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendTextDirectAsync(ws, json, timeout.Token);
        }
        catch { }
    }

    private async Task SendTextDirectAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (result.Count > 0) ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
            var text = Encoding.UTF8.GetString(ms.ToArray());
            HandleIncomingMessage(text);
        }
    }

    private void HandleIncomingMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            var code = GetString(root, "Code") ?? GetString(root, "code");
            if (string.IsNullOrWhiteSpace(code)) return;

            var hasData = root.TryGetProperty("Data", out var data) || root.TryGetProperty("data", out data);

            switch (code.ToUpperInvariant())
            {
                case "HB-00":
                case "HB-01":
                    return;

                case "FS-00":
                    _ = Task.Run(SendFullSyncAsync);
                    return;

                case "CU-01":
                case "UC-01":
                    if (hasData && data.ValueKind == JsonValueKind.Object)
                    {
                        var user = GetString(data, "User") ?? GetString(data, "Username");
                        var total = GetInt(data, "Total") ?? GetInt(data, "Amount");
                        var last = GetInt(data, "Last") ?? 0;
                        if (!string.IsNullOrWhiteSpace(user) && total.HasValue)
                        {
                            UpsertPeer(user, total.Value, last, online: true, additive: false);
                        }
                    }
                    return;

                case "CU-00":
                case "UC-00":
                    if (hasData && data.ValueKind == JsonValueKind.Object)
                    {
                        var user = GetString(data, "User") ?? GetString(data, "Username");
                        var amt = GetInt(data, "Amount") ?? GetInt(data, "Total");
                        var last = GetInt(data, "Last") ?? amt ?? 0;
                        if (!string.IsNullOrWhiteSpace(user) && amt.HasValue)
                        {
                            UpsertPeer(user, amt.Value, last, online: true, additive: true);
                        }
                    }
                    return;

                case "LV-00":
                    if (hasData && data.ValueKind == JsonValueKind.Object)
                    {
                        var user = GetString(data, "User") ?? GetString(data, "Username");
                        if (!string.IsNullOrWhiteSpace(user))
                        {
                            MarkPeerOffline(user);
                        }
                    }
                    return;

                case "FS-01":
                    if (hasData && data.ValueKind == JsonValueKind.Object &&
                        (data.TryGetProperty("Users", out var usersEl) || data.TryGetProperty("users", out usersEl)) &&
                        usersEl.ValueKind == JsonValueKind.Object)
                    {
                        var changed = false;
                        lock (_lock)
                        {
                            foreach (var prop in usersEl.EnumerateObject())
                            {
                                var name = prop.Name.Trim();
                                if (string.IsNullOrWhiteSpace(name) || name.Equals(_username, StringComparison.OrdinalIgnoreCase)) continue;
                                int total = 0, last = 0;
                                bool online = true;
                                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var n))
                                {
                                    total = Math.Max(0, n);
                                }
                                else if (prop.Value.ValueKind == JsonValueKind.Object)
                                {
                                    total = Math.Max(0, GetInt(prop.Value, "Total") ?? GetInt(prop.Value, "Amount") ?? 0);
                                    last = Math.Max(0, GetInt(prop.Value, "Last") ?? 0);
                                    online = GetBool(prop.Value, "Online") ?? true;
                                }

                                if (_roster.TryGetValue(name, out var existing))
                                {
                                    // Keep the freshest/higher total when syncing offline history
                                    if (total >= existing.Total)
                                    {
                                        existing.Total = total;
                                        if (last > 0) existing.Last = last;
                                    }
                                    if (online) existing.Online = true;
                                    existing.UpdatedUtc = DateTime.UtcNow;
                                }
                                else
                                {
                                    _roster[name] = new RoomPeer
                                    {
                                        Username = name,
                                        Total = total,
                                        Last = last,
                                        Online = online,
                                        IsSelf = false,
                                        UpdatedUtc = DateTime.UtcNow,
                                    };
                                }
                                changed = true;
                            }
                            if (changed) PersistRosterLocked();
                        }
                        if (changed) _onChanged();
                    }
                    return;
            }
        }
        catch
        {
            // Ignore malformed relay messages
        }
    }

    private void UpsertPeer(string rawName, int amount, int last, bool online, bool additive)
    {
        var name = rawName.Trim();
        if (name.Length > 20) name = name[..20];
        if (string.IsNullOrWhiteSpace(name)) return;

        lock (_lock)
        {
            if (name.Equals(_username, StringComparison.OrdinalIgnoreCase)) return;
            if (_roster.TryGetValue(name, out var existing))
            {
                existing.Username = name;
                existing.Total = Math.Max(0, additive ? existing.Total + amount : amount);
                if (last > 0 || !additive) existing.Last = Math.Max(0, last);
                existing.Online = online;
                existing.UpdatedUtc = DateTime.UtcNow;
            }
            else
            {
                _roster[name] = new RoomPeer
                {
                    Username = name,
                    Total = Math.Max(0, amount),
                    Last = Math.Max(0, last),
                    Online = online,
                    IsSelf = false,
                    UpdatedUtc = DateTime.UtcNow,
                };
            }
            PersistRosterLocked();
        }
        _onChanged();
    }

    private void MarkPeerOffline(string rawName)
    {
        var name = rawName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        var changed = false;
        lock (_lock)
        {
            if (_roster.TryGetValue(name, out var peer) && peer.Online)
            {
                peer.Online = false;
                peer.UpdatedUtc = DateTime.UtcNow;
                PersistRosterLocked();
                changed = true;
            }
        }
        if (changed) _onChanged();
    }

    private static string? GetString(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        var lower = char.ToLowerInvariant(name[0]) + name[1..];
        if (el.TryGetProperty(lower, out v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        return null;
    }

    private static int? GetInt(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        var lower = char.ToLowerInvariant(name[0]) + name[1..];
        if (el.TryGetProperty(lower, out v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out i)) return i;
        return null;
    }

    private static bool? GetBool(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) return v.GetBoolean();
        var lower = char.ToLowerInvariant(name[0]) + name[1..];
        if (el.TryGetProperty(lower, out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) return v.GetBoolean();
        return null;
    }

    public void Dispose()
    {
        try { LeaveAsync().Wait(TimeSpan.FromSeconds(2)); } catch { }
        _sendLock.Dispose();
    }
}
