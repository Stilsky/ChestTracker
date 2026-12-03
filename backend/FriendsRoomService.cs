using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ChestCounter;

public sealed record RoomJoinRequest(string Url, string Username, bool IncludeTotal = false);

public sealed class RoomPeer
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public int Chests { get; set; }
    public bool IsSelf { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// WebSocket client for friend chest-counter rooms.
/// - Connects to a user-provided wss:// or ws:// room URL.
/// - Pings the server every 80 seconds to keep Cloudflare Workers WebSockets alive.
/// - Tracks per-link first-seen chest baseline (persisted in data.json) so normal Join sends
///   (currentTotal - firstSeenBaseline), while Shift+Join sends the full total.
/// </summary>
public sealed class FriendsRoomService : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(80);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _lock = new();
    private readonly string _clientId = Guid.NewGuid().ToString("N")[..12];
    private readonly ConcurrentDictionary<string, RoomPeer> _peers = new(StringComparer.Ordinal);
    private readonly Func<int> _getCurrentTotal;
    private readonly Func<string, int, int> _getOrCreateBaseline;
    private readonly Action<string, string> _saveRoomPrefs;
    private readonly Action _onChanged;

    private CancellationTokenSource? _sessionCts;
    private ClientWebSocket? _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private string _url = "";
    private string _username = "";
    private bool _includeTotal;
    private int _baselineChests;
    private bool _connected;
    private bool _connecting;
    private string? _error;

    public FriendsRoomService(
        Func<int> getCurrentTotal,
        Func<string, int, int> getOrCreateBaseline,
        Action<string, string> saveRoomPrefs,
        Action onChanged,
        string initialUrl = "",
        string initialUsername = "")
    {
        _getCurrentTotal = getCurrentTotal;
        _getOrCreateBaseline = getOrCreateBaseline;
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

            var list = new List<RoomPeer>();
            if (_connected || _connecting)
            {
                list.Add(new RoomPeer
                {
                    Id = _clientId,
                    Username = string.IsNullOrWhiteSpace(_username) ? "You" : _username,
                    Chests = mySent,
                    IsSelf = true,
                    LastSeenUtc = DateTime.UtcNow,
                });
            }

            foreach (var p in _peers.Values.OrderByDescending(p => p.Chests).ThenBy(p => p.Username, StringComparer.OrdinalIgnoreCase))
            {
                if (p.Id == _clientId) continue;
                list.Add(p);
            }

            list = list.OrderByDescending(p => p.Chests).ThenBy(p => p.Username, StringComparer.OrdinalIgnoreCase).ToList();

            return new
            {
                connected = _connected,
                connecting = _connecting,
                url = _url,
                username = _username,
                includeTotal = _includeTotal,
                baselineChests = _baselineChests,
                myChests = mySent,
                roomTotal = list.Sum(p => p.Chests),
                error = _error,
                peers = list.Select(p => new
                {
                    id = p.Id,
                    username = p.Username,
                    chests = p.Chests,
                    isSelf = p.IsSelf,
                }).ToList(),
            };
        }
    }

    public async Task JoinAsync(string rawUrl, string rawUsername, bool includeTotal)
    {
        var url = (rawUrl ?? "").Trim();
        var username = (rawUsername ?? "").Trim();

        if (string.IsNullOrWhiteSpace(url) ||
            (!url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase) &&
             !url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) ||
            !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            lock (_lock)
            {
                _error = "Enter a valid ws:// or wss:// room link";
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
        // Always record the first-seen baseline for this link (if never seen before)
        var baseline = _getOrCreateBaseline(normUrl, currentTotal);
        _saveRoomPrefs(url, username);

        CancellationTokenSource cts;
        lock (_lock)
        {
            _url = url;
            _username = username;
            _includeTotal = includeTotal;
            _baselineChests = baseline;
            _connected = false;
            _connecting = true;
            _error = null;
            _peers.Clear();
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
            _peers.Clear();
        }

        if (oldWs != null && oldWs.State == WebSocketState.Open)
        {
            try
            {
                var leaveJson = JsonSerializer.Serialize(new
                {
                    type = "leave",
                    id = _clientId,
                    username = oldUsername,
                }, JsonOpts);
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

    private async Task ConnectionLoopAsync(string url, CancellationToken ct)
    {
        var backoffMs = 2000;
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            try
            {
                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.Zero; // We send explicit 80s JSON pings for Cloudflare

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

                await SendJoinAsync(ws, ct);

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
            var pingJson = JsonSerializer.Serialize(new
            {
                type = "ping",
                id = _clientId,
            }, JsonOpts);
            await SendTextDirectAsync(ws, pingJson, ct);
        }
    }

    private async Task SendJoinAsync(ClientWebSocket ws, CancellationToken ct)
    {
        string json;
        lock (_lock)
        {
            var total = _getCurrentTotal();
            var chests = ComputeSentChestsLocked(total);
            json = JsonSerializer.Serialize(new
            {
                type = "join",
                id = _clientId,
                username = _username,
                chests,
                total,
                includeTotal = _includeTotal,
            }, JsonOpts);
        }
        await SendTextDirectAsync(ws, json, ct);
    }

    private async Task SendMyUpdateAsync()
    {
        ClientWebSocket? ws;
        string json;
        lock (_lock)
        {
            ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open) return;
            var total = _getCurrentTotal();
            var chests = ComputeSentChestsLocked(total);
            json = JsonSerializer.Serialize(new
            {
                type = "update",
                id = _clientId,
                username = _username,
                chests,
                total,
                includeTotal = _includeTotal,
            }, JsonOpts);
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
        var buffer = new byte[16 * 1024];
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

            var type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString()!.ToLowerInvariant()
                : "update";

            if (type is "pong" or "ping") return;

            if (type is "peers" or "room" or "sync" or "state")
            {
                if (TryGetPeersArray(root, out var arr))
                {
                    _peers.Clear();
                    foreach (var item in arr.EnumerateArray())
                    {
                        UpsertPeerElement(item);
                    }
                    _onChanged();
                    return;
                }
            }

            var peerId = GetStringProp(root, "id") ?? GetStringProp(root, "username") ?? GetStringProp(root, "name");
            if (string.IsNullOrWhiteSpace(peerId) || peerId == _clientId) return;

            if (type == "leave")
            {
                _peers.TryRemove(peerId, out _);
                _onChanged();
                return;
            }

            if (type is "join" or "update" or "state")
            {
                UpsertPeerElement(root);
                _onChanged();
                if (type == "join")
                {
                    // Reply with our current count so newly joined peers see us on stateless relays
                    _ = Task.Run(SendMyUpdateAsync);
                }
            }
        }
        catch
        {
            // Ignore non-JSON or malformed messages from relay
        }
    }

    private static bool TryGetPeersArray(JsonElement root, out JsonElement arr)
    {
        foreach (var prop in new[] { "peers", "members", "users", "clients" })
        {
            if (root.TryGetProperty(prop, out arr) && arr.ValueKind == JsonValueKind.Array)
                return true;
        }
        arr = default;
        return false;
    }

    private void UpsertPeerElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return;
        var username = GetStringProp(el, "username") ?? GetStringProp(el, "name") ?? "Player";
        var id = GetStringProp(el, "id") ?? username;
        if (id == _clientId) return;

        var chests = GetIntProp(el, "chests") ?? GetIntProp(el, "count") ?? 0;
        _peers[id] = new RoomPeer
        {
            Id = id,
            Username = username,
            Chests = Math.Max(0, chests),
            IsSelf = false,
            LastSeenUtc = DateTime.UtcNow,
        };
    }

    private static string? GetStringProp(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetIntProp(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        return null;
    }

    public void Dispose()
    {
        try { LeaveAsync().Wait(TimeSpan.FromSeconds(2)); } catch { }
        _sendLock.Dispose();
    }
}
