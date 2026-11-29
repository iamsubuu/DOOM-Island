using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using NOVAIsland.Core.Configuration;
using NOVAIsland.Core.Enums;
using NOVAIsland.Core.Interfaces;
using NOVAIsland.Core.Models;
using NOVAIsland.Core.Protocol;

namespace NOVAIsland.Services.Media;

/// <summary>
/// Hosts a user-SID-restricted Named Pipe server (for Native Messaging) and an origin-restricted
/// loopback WebSocket server (for zero-config MSIX/Store &amp; portable extension connections),
/// receiving validated media events and dispatching commands back to active browser tabs.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BrowserMediaBridgeService : IBrowserMediaBridge, IAsyncDisposable
{
    private sealed class BridgeClientConnection : IAsyncDisposable
    {
        private readonly NamedPipeServerStream? _pipe;
        private readonly WebSocket? _socket;
        private readonly TcpClient? _tcpClient;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public BridgeClientConnection(NamedPipeServerStream pipe) => _pipe = pipe;

        public BridgeClientConnection(WebSocket socket, TcpClient tcpClient)
        {
            _socket = socket;
            _tcpClient = tcpClient;
        }

        public bool IsConnected =>
            _pipe?.IsConnected == true ||
            _socket?.State == WebSocketState.Open;

        public async Task SendAsync(string jsonLine, byte[] utf8JsonLineBytes, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                if (_pipe is { IsConnected: true })
                {
                    await _pipe.WriteAsync(utf8JsonLineBytes, ct);
                    await _pipe.FlushAsync(ct);
                }
                else if (_socket is { State: WebSocketState.Open })
                {
                    var payload = Encoding.UTF8.GetBytes(jsonLine.TrimEnd('\n'));
                    await _socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _writeLock.Dispose();
            if (_pipe is not null)
            {
                await _pipe.DisposeAsync();
            }
            _socket?.Dispose();
            _tcpClient?.Dispose();
        }
    }

    private readonly ConcurrentDictionary<int, BrowserMediaSession> _sessions = new();
    private readonly ConcurrentDictionary<int, BridgeClientConnection> _sessionOwners = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResultInfo>> _pendingCommands = new();
    private readonly List<BridgeClientConnection> _connectedClients = [];
    private readonly Lock _clientsLock = new();
    private readonly string _pipeName;
    private readonly int? _webSocketPort;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private Task? _wsAcceptLoop;
    private int? _preferredTabId;

    public BrowserMediaBridgeService() : this(null, AppConstants.BridgeWebSocketPort)
    {
    }

    public BrowserMediaBridgeService(string? customPipeName) : this(customPipeName, null)
    {
    }

    public BrowserMediaBridgeService(string? customPipeName, int? webSocketPort)
    {
        _pipeName = string.IsNullOrWhiteSpace(customPipeName) ? GetCurrentUserPipeName() : customPipeName;
        _webSocketPort = webSocketPort;
    }

    public int? BoundWebSocketPort { get; private set; }

    public bool IsConnected { get; private set; }
    public string? ConnectedBrowserName { get; private set; }

    public IReadOnlyList<BrowserMediaSession> ActiveSessions =>
        _sessions.Values
            .OrderByDescending(s => s.PlaybackState == BrowserPlaybackState.Playing)
            .ThenByDescending(s => s.IsActiveBrowserTab)
            .ThenBy(s => s.Browser, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.TabId)
            .ToList();

    public BrowserMediaSession? CurrentSession
    {
        get
        {
            if (_preferredTabId is int id && _sessions.TryGetValue(id, out var preferred))
            {
                return preferred;
            }
            return ActiveSessions.FirstOrDefault();
        }
    }

    public bool SelectSession(int tabId)
    {
        if (!_sessions.ContainsKey(tabId))
        {
            return false;
        }

        _preferredTabId = tabId;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public event EventHandler? StateChanged;

    public static string GetCurrentUserPipeName()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..12];
        return $"{AppConstants.PipeNamePrefix}.{hash}";
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_acceptLoop is not null)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _acceptLoop = Task.Run(() => AcceptClientsAsync(_cts.Token), _cts.Token);
        if (_webSocketPort is int wsPort)
        {
            _wsAcceptLoop = Task.Run(() => AcceptWebSocketClientsAsync(wsPort, _cts.Token), _cts.Token);
        }
        return Task.CompletedTask;
    }

    public async Task<CommandResultInfo> SendCommandAsync(
        int targetTabId,
        BrowserMediaAction action,
        double? seekSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var cmdId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<CommandResultInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[cmdId] = tcs;

        var actionName = action switch
        {
            BrowserMediaAction.Play => "play",
            BrowserMediaAction.Pause => "pause",
            BrowserMediaAction.Toggle => "toggle",
            BrowserMediaAction.Next => "next",
            BrowserMediaAction.Previous => "previous",
            BrowserMediaAction.Seek => "seek",
            BrowserMediaAction.FocusTab => "focus_tab",
            _ => "toggle"
        };

        var payload = JsonSerializer.SerializeToElement(new MediaCommandPayload
        {
            CommandId = cmdId,
            TargetTabId = targetTabId,
            Action = actionName,
            SeekPositionSeconds = seekSeconds
        }, NativeMessageTypes.JsonOptions);

        var env = new NativeMessageEnvelope
        {
            Type = NativeMessageTypes.MediaCommand,
            TabId = targetTabId,
            Payload = payload
        };

        var line = JsonSerializer.Serialize(env, NativeMessageTypes.JsonOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);

        List<BridgeClientConnection> clientsSnapshot;
        if (_sessionOwners.TryGetValue(targetTabId, out var owner) && owner.IsConnected)
        {
            clientsSnapshot = [owner];
        }
        else
        {
            lock (_clientsLock)
            {
                clientsSnapshot = _connectedClients.Where(c => c.IsConnected).ToList();
            }
        }

        if (clientsSnapshot.Count == 0)
        {
            _pendingCommands.TryRemove(cmdId, out _);
            return new CommandResultInfo(false, "browser_not_connected");
        }

        foreach (var client in clientsSnapshot)
        {
            try
            {
                await client.SendAsync(line, bytes, cancellationToken);
            }
            catch
            {
                // Ignore disconnected client
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            _pendingCommands.TryRemove(cmdId, out _);
            return new CommandResultInfo(false, "timeout");
        }
    }

    public void ProcessIncomingEnvelope(NativeMessageEnvelope envelope) =>
        ProcessIncomingEnvelope(envelope, ownerClient: null);

    private void ProcessIncomingEnvelope(NativeMessageEnvelope envelope, BridgeClientConnection? ownerClient)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        switch (envelope.Type)
        {
            case NativeMessageTypes.BrowserConnected:
            {
                var info = envelope.Payload.Deserialize<BrowserConnectedPayload>(NativeMessageTypes.JsonOptions);
                IsConnected = true;
                ConnectedBrowserName = !string.IsNullOrWhiteSpace(info?.BrowserName) ? info.BrowserName : envelope.Browser;
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            }

            case NativeMessageTypes.BrowserDisconnected:
            {
                if (ownerClient is not null)
                {
                    RemoveSessionsOwnedBy(ownerClient);
                }
                else
                {
                    IsConnected = false;
                    _sessions.Clear();
                    _sessionOwners.Clear();
                    _preferredTabId = null;
                }
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            }

            case NativeMessageTypes.MediaDetected:
            case NativeMessageTypes.MediaMetadataUpdated:
            {
                var dto = envelope.Payload.Deserialize<MediaPayload>(NativeMessageTypes.JsonOptions);
                if (dto is null) return;

                var session = new BrowserMediaSession
                {
                    Browser = envelope.Browser,
                    TabId = envelope.TabId,
                    WindowId = envelope.WindowId,
                    Origin = dto.Origin,
                    UrlHost = dto.UrlHost,
                    TabTitle = dto.TabTitle,
                    Title = string.IsNullOrWhiteSpace(dto.Title) ? dto.TabTitle : dto.Title,
                    Artist = dto.Artist,
                    Album = dto.Album,
                    ArtworkUrl = dto.ArtworkUrl,
                    DurationSeconds = dto.DurationSeconds,
                    PositionSeconds = dto.PositionSeconds,
                    PlaybackRate = dto.PlaybackRate > 0 ? dto.PlaybackRate : 1.0,
                    PlaybackState = ParseState(dto.PlaybackState),
                    IsAudible = dto.IsAudible,
                    IsActiveBrowserTab = dto.IsActiveBrowserTab,
                    CanPlayPause = dto.Capabilities?.CanPlayPause ?? true,
                    CanNext = dto.Capabilities?.CanNext ?? false,
                    CanPrevious = dto.Capabilities?.CanPrevious ?? false,
                    CanSeek = dto.Capabilities?.CanSeek ?? false,
                    LastUpdatedUtc = DateTimeOffset.UtcNow
                };

                _sessions[envelope.TabId] = session;
                if (ownerClient is not null)
                {
                    _sessionOwners[envelope.TabId] = ownerClient;
                }
                IsConnected = true;
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            }

            case NativeMessageTypes.PlaybackStateChanged:
            {
                if (!_sessions.TryGetValue(envelope.TabId, out var existing)) return;
                var dto = envelope.Payload.Deserialize<PlaybackStatePayload>(NativeMessageTypes.JsonOptions);
                if (dto is null) return;

                existing.PlaybackState = ParseState(dto.PlaybackState);
                existing.PositionSeconds = dto.PositionSeconds;
                existing.PlaybackRate = dto.PlaybackRate > 0 ? dto.PlaybackRate : 1.0;
                existing.LastUpdatedUtc = DateTimeOffset.UtcNow;
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            }

            case NativeMessageTypes.PlaybackPositionUpdated:
            {
                if (!_sessions.TryGetValue(envelope.TabId, out var existing)) return;
                var dto = envelope.Payload.Deserialize<PlaybackPositionPayload>(NativeMessageTypes.JsonOptions);
                if (dto is null) return;

                existing.PositionSeconds = dto.PositionSeconds;
                if (dto.DurationSeconds > 0) existing.DurationSeconds = dto.DurationSeconds;
                if (dto.PlaybackRate > 0) existing.PlaybackRate = dto.PlaybackRate;
                existing.LastUpdatedUtc = DateTimeOffset.UtcNow;
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            }

            case NativeMessageTypes.ActiveTabChanged:
            {
                var dto = envelope.Payload.Deserialize<ActiveTabChangedPayload>(NativeMessageTypes.JsonOptions);
                if (dto is not null)
                {
                    _preferredTabId = dto.TabId;
                    foreach (var s in _sessions.Values)
                    {
                        if (string.Equals(s.Browser, envelope.Browser, StringComparison.OrdinalIgnoreCase))
                        {
                            s.IsActiveBrowserTab = s.TabId == dto.TabId;
                        }
                    }
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
                break;
            }

            case NativeMessageTypes.MediaStopped:
            {
                _sessions.TryRemove(envelope.TabId, out _);
                _sessionOwners.TryRemove(envelope.TabId, out _);
                if (_preferredTabId == envelope.TabId) _preferredTabId = null;
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            }

            case NativeMessageTypes.CommandResult:
            {
                var res = envelope.Payload.Deserialize<CommandResultPayload>(NativeMessageTypes.JsonOptions);
                if (res is not null && _pendingCommands.TryRemove(res.CommandId, out var tcs))
                {
                    tcs.TrySetResult(new CommandResultInfo(res.Success, res.Reason));
                }
                break;
            }
        }
    }

    private async Task AcceptClientsAsync(CancellationToken ct)
    {
        var pipeName = _pipeName;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                var security = BuildCurrentUserPipeSecurity();
                server = NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 65536,
                    outBufferSize: 65536,
                    security);

                await server.WaitForConnectionAsync(ct);

                var conn = new BridgeClientConnection(server);
                lock (_clientsLock)
                {
                    _connectedClients.Add(conn);
                }

                _ = HandlePipeClientAsync(server, conn, ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(500, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task AcceptWebSocketClientsAsync(int port, CancellationToken ct)
    {
        TcpListener? listener = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                BoundWebSocketPort = ((IPEndPoint)listener.LocalEndpoint).Port;

                while (!ct.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(ct);
                    _ = HandleWebSocketClientAsync(tcp, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                listener?.Stop();
                listener = null;
                await Task.Delay(1000, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        listener?.Stop();
    }

    private async Task HandleWebSocketClientAsync(TcpClient tcp, CancellationToken ct)
    {
        BridgeClientConnection? conn = null;
        WebSocket? ws = null;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(TimeSpan.FromSeconds(5));

            var headerBuf = new byte[16384];
            var totalRead = 0;
            var headerEnd = -1;
            while (totalRead < headerBuf.Length)
            {
                var read = await stream.ReadAsync(headerBuf.AsMemory(totalRead, headerBuf.Length - totalRead), headerCts.Token);
                if (read == 0)
                {
                    tcp.Dispose();
                    return;
                }
                totalRead += read;
                headerEnd = IndexOfHeaderEnd(headerBuf.AsSpan(0, totalRead));
                if (headerEnd >= 0) break;
            }

            if (headerEnd < 0)
            {
                tcp.Dispose();
                return;
            }

            var requestText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
            var requestLine = requestText.Split("\r\n", 2, StringSplitOptions.None)[0];
            var headers = ParseHttpHeaders(requestText);
            headers.TryGetValue("Upgrade", out var upgrade);
            headers.TryGetValue("Sec-WebSocket-Key", out var wsKey);
            headers.TryGetValue("Origin", out var origin);

            if (!string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) &&
                requestLine.StartsWith("GET /health", StringComparison.OrdinalIgnoreCase))
            {
                var okResp = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}");
                await stream.WriteAsync(okResp, headerCts.Token);
                await stream.FlushAsync(headerCts.Token);
                tcp.Dispose();
                return;
            }

            if (!string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(wsKey) ||
                !IsAllowedExtensionOrigin(origin))
            {
                var forbidden = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(forbidden, headerCts.Token);
                tcp.Dispose();
                return;
            }

            var accept = Convert.ToBase64String(
                SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Connection: Upgrade\r\n" +
                "Upgrade: websocket\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
            await stream.WriteAsync(response, headerCts.Token);
            await stream.FlushAsync(headerCts.Token);

            ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(25));
            conn = new BridgeClientConnection(ws, tcp);
            lock (_clientsLock)
            {
                _connectedClients.Add(conn);
            }

            var buffer = new byte[65536];
            using var msgStream = new MemoryStream();
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                msgStream.SetLength(0);
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
                        return;
                    }
                    if (msgStream.Length + result.Count > NativeMessageTypes.MaxPayloadBytes)
                    {
                        return;
                    }
                    msgStream.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || msgStream.Length == 0)
                {
                    continue;
                }

                NativeMessageEnvelope? env;
                try
                {
                    env = JsonSerializer.Deserialize<NativeMessageEnvelope>(
                        msgStream.GetBuffer().AsSpan(0, (int)msgStream.Length),
                        NativeMessageTypes.JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (env is null || string.IsNullOrWhiteSpace(env.Type) || string.Equals(env.Type, "ping", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ProcessIncomingEnvelope(env, conn);
            }
        }
        catch { }
        finally
        {
            if (conn is not null)
            {
                await DisconnectClientAsync(conn);
            }
            else
            {
                ws?.Dispose();
                tcp.Dispose();
            }
        }
    }

    private async Task HandlePipeClientAsync(NamedPipeServerStream server, BridgeClientConnection conn, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            while (server.IsConnected && !ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                if (Encoding.UTF8.GetByteCount(line) > NativeMessageTypes.MaxPayloadBytes) continue;

                NativeMessageEnvelope? env;
                try
                {
                    env = JsonSerializer.Deserialize<NativeMessageEnvelope>(line, NativeMessageTypes.JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (env is not null && !string.IsNullOrWhiteSpace(env.Type))
                {
                    ProcessIncomingEnvelope(env, conn);
                }
            }
        }
        catch { }
        finally
        {
            await DisconnectClientAsync(conn);
        }
    }

    private async Task DisconnectClientAsync(BridgeClientConnection conn)
    {
        var removedAny = RemoveSessionsOwnedBy(conn);
        lock (_clientsLock)
        {
            _connectedClients.Remove(conn);
            if (_connectedClients.Count == 0)
            {
                IsConnected = false;
                _sessions.Clear();
                _sessionOwners.Clear();
                _preferredTabId = null;
                removedAny = true;
            }
        }
        if (removedAny)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        await conn.DisposeAsync();
    }

    private bool RemoveSessionsOwnedBy(BridgeClientConnection ownerClient)
    {
        var removed = false;
        foreach (var kv in _sessionOwners.ToArray())
        {
            if (ReferenceEquals(kv.Value, ownerClient))
            {
                _sessionOwners.TryRemove(kv.Key, out _);
                if (_sessions.TryRemove(kv.Key, out _))
                {
                    removed = true;
                }
                if (_preferredTabId == kv.Key)
                {
                    _preferredTabId = null;
                }
            }
        }
        return removed;
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i + 4;
            }
        }
        return -1;
    }

    private static Dictionary<string, string> ParseHttpHeaders(string requestText)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            dict[name] = value;
        }
        return dict;
    }

    private static bool IsAllowedExtensionOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        return origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase);
    }

    private static PipeSecurity BuildCurrentUserPipeSecurity()
    {
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User;
        if (user is not null)
        {
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        return security;
    }

    private static BrowserPlaybackState ParseState(string? raw) => raw?.ToLowerInvariant() switch
    {
        "playing" => BrowserPlaybackState.Playing,
        "paused" => BrowserPlaybackState.Paused,
        _ => BrowserPlaybackState.None
    };

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }

        List<BridgeClientConnection> snapshot;
        lock (_clientsLock)
        {
            snapshot = [.. _connectedClients];
            _connectedClients.Clear();
        }

        foreach (var c in snapshot)
        {
            await c.DisposeAsync();
        }
    }
}
