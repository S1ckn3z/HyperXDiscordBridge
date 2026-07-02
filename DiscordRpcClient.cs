using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HyperXDiscordBridge;

/// <summary>
/// Verbindet sich mit dem lokalen Discord-Client über dessen RPC Named Pipe
/// (discord-ipc-0..9), authentifiziert sich per OAuth2 und abonniert
/// VOICE_SETTINGS_UPDATE, um Mute/Deafen-Änderungen in Echtzeit zu erhalten.
/// </summary>
public class DiscordRpcClient : IDisposable
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;
    private const int OpPing = 3;
    private const int OpPong = 4;

    private const string WriteScope = "rpc.voice.write";
    private static readonly string[] OAuthScopes = { "rpc", "rpc.voice.read", WriteScope };

    private static readonly HttpClient Http = new();

    private readonly AppConfig _config;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _pendingLock = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonDocument>> _pending = new();

    private NamedPipeClientStream? _pipe;
    private bool? _lastReportedMuted;

    /// <summary>true = gemutet oder deafened.</summary>
    public event Action<bool>? MuteChanged;
    public event Action<bool>? ConnectedChanged;
    public event Action<string>? StatusChanged;

    public DiscordRpcClient(AppConfig config)
    {
        _config = config;
    }

    public void Start() => _ = Task.Run(() => RunLoopAsync(_cts.Token));

    /// <summary>
    /// Setzt Discords Self-Mute (Mikrofonsymbol) per RPC. Fire-and-forget;
    /// scheitert still, wenn gerade keine Verbindung besteht.
    /// </summary>
    public void RequestSelfMute(bool mute)
    {
        if (_pipe == null)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var _ = await SendCommandAsync("SET_VOICE_SETTINGS", new { mute }, _cts.Token);
                Log.Info($"Discord Self-Mute gesetzt: {mute}");
            }
            catch (Exception ex)
            {
                Log.Error("Discord-Mute konnte nicht gesetzt werden", ex);
            }
        });
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SessionAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error("RPC-Sitzung beendet", ex);
            }

            ConnectedChanged?.Invoke(false);
            StatusChanged?.Invoke("Warte auf Discord…");
            try { await Task.Delay(5000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task SessionAsync(CancellationToken ct)
    {
        using var pipe = await TryOpenPipeAsync(ct);
        if (pipe == null) return; // Discord läuft nicht

        _pipe = pipe;
        _lastReportedMuted = null; // neue Session -> Zustand einmal frisch melden
        try
        {
            Log.Info("Mit Discord-Pipe verbunden, sende Handshake");
            await SendFrameAsync(pipe, OpHandshake,
                JsonSerializer.Serialize(new { v = 1, client_id = _config.ClientId }), ct);

            while (!ct.IsCancellationRequested)
            {
                var (op, payload) = await ReadFrameAsync(pipe, ct);
                switch (op)
                {
                    case OpFrame:
                        HandleFrame(payload, ct);
                        break;
                    case OpPing:
                        await SendFrameAsync(pipe, OpPong, payload, ct);
                        break;
                    case OpClose:
                        Log.Info("Discord hat die Verbindung geschlossen: " + payload);
                        return;
                }
            }
        }
        finally
        {
            _pipe = null;
            FailAllPending(new IOException("Verbindung zu Discord verloren"));
        }
    }

    private void HandleFrame(string payload, CancellationToken ct)
    {
        var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        string? cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() : null;
        string? evt = root.TryGetProperty("evt", out var e) ? e.GetString() : null;
        string? nonce = root.TryGetProperty("nonce", out var n) ? n.GetString() : null;

        if (cmd == "DISPATCH")
        {
            switch (evt)
            {
                case "READY":
                    Log.Info("Discord RPC READY");
                    _ = Task.Run(() => AuthenticateAndSubscribeAsync(ct), ct);
                    break;
                case "VOICE_SETTINGS_UPDATE":
                    ApplyVoiceSettings(root.GetProperty("data"));
                    break;
            }
            doc.Dispose();
            return;
        }

        if (nonce != null)
        {
            TaskCompletionSource<JsonDocument>? tcs;
            lock (_pendingLock)
            {
                _pending.Remove(nonce, out tcs);
            }
            if (tcs != null)
            {
                if (evt == "ERROR")
                {
                    string msg = root.TryGetProperty("data", out var d) && d.TryGetProperty("message", out var m)
                        ? m.GetString() ?? "unbekannt" : "unbekannt";
                    tcs.TrySetException(new InvalidOperationException($"RPC-Fehler bei {cmd}: {msg}"));
                    doc.Dispose();
                }
                else
                {
                    tcs.TrySetResult(doc); // Empfänger disposed das Dokument
                }
                return;
            }
        }

        doc.Dispose();
    }

    private void ApplyVoiceSettings(JsonElement data)
    {
        bool mute = data.TryGetProperty("mute", out var m) && m.GetBoolean();
        bool deaf = data.TryGetProperty("deaf", out var d) && d.GetBoolean();
        bool muted = mute || deaf;

        // Nur bei tatsächlicher Änderung melden: der zyklische Abgleich soll
        // verpasste Events korrigieren, aber keine manuellen Eingriffe
        // (z. B. Tap-Mute am Mikro) alle 15 Sekunden überschreiben.
        if (_lastReportedMuted == muted) return;
        _lastReportedMuted = muted;

        Log.Info($"Voice-Status: mute={mute}, deaf={deaf}");
        MuteChanged?.Invoke(muted);
    }

    private async Task AuthenticateAndSubscribeAsync(CancellationToken ct)
    {
        try
        {
            string? accessToken = await GetValidAccessTokenAsync(ct);

            if (accessToken != null && !await TryAuthenticateAsync(accessToken, ct))
            {
                accessToken = null; // gespeichertes Token ungültig -> neu autorisieren
                TokenStore.Delete();
            }

            if (accessToken == null)
            {
                StatusChanged?.Invoke("Bitte Zugriff im Discord-Popup erlauben…");
                Log.Info("Starte OAuth-Autorisierung (Discord zeigt ein Popup)");

                using var authResp = await SendCommandAsync("AUTHORIZE", new
                {
                    client_id = _config.ClientId,
                    scopes = OAuthScopes
                }, ct);

                string code = authResp.RootElement.GetProperty("data").GetProperty("code").GetString()!;
                var tokens = await ExchangeCodeAsync(code, ct);
                tokens.Save();

                if (!await TryAuthenticateAsync(tokens.AccessToken, ct))
                {
                    throw new InvalidOperationException("AUTHENTICATE nach Autorisierung fehlgeschlagen");
                }
            }

            using (await SendCommandAsync("SUBSCRIBE", new { }, ct, evt: "VOICE_SETTINGS_UPDATE"))
            {
                Log.Info("VOICE_SETTINGS_UPDATE abonniert");
            }

            // Initialen Zustand abholen, damit wir nicht auf die erste Änderung warten müssen
            using (var settings = await SendCommandAsync("GET_VOICE_SETTINGS", new { }, ct))
            {
                ApplyVoiceSettings(settings.RootElement.GetProperty("data"));
            }

            ConnectedChanged?.Invoke(true);
            StatusChanged?.Invoke("Verbunden mit Discord");

            // Failsafe: Zustand regelmäßig aktiv abgleichen, damit ein verpasstes
            // Event nie zu einem falsch angezeigten Mute-Status führen kann
            var currentPipe = _pipe;
            if (currentPipe != null)
            {
                _ = Task.Run(() => PollLoopAsync(currentPipe, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("Authentifizierung/Subscribe fehlgeschlagen", ex);
            StatusChanged?.Invoke("Discord-Autorisierung fehlgeschlagen – siehe Log");
            ClosePipe();
        }
    }

    private async Task PollLoopAsync(NamedPipeClientStream sessionPipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ReferenceEquals(_pipe, sessionPipe))
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (!ReferenceEquals(_pipe, sessionPipe)) break;

                using var settings = await SendCommandAsync("GET_VOICE_SETTINGS", new { }, ct);
                ApplyVoiceSettings(settings.RootElement.GetProperty("data"));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error("Zyklischer Statusabgleich fehlgeschlagen", ex);
                break; // Session ist vermutlich tot; RunLoop kümmert sich um Reconnect
            }
        }
    }

    private async Task<string?> GetValidAccessTokenAsync(CancellationToken ct)
    {
        var tokens = TokenStore.Load();
        if (tokens == null || string.IsNullOrEmpty(tokens.AccessToken)) return null;

        // Fehlt der Schreib-Scope (z. B. Token aus einer älteren Version),
        // neu autorisieren, damit SET_VOICE_SETTINGS erlaubt ist
        if (!tokens.HasScope(WriteScope))
        {
            Log.Info("Gespeichertes Token ohne rpc.voice.write -> Neu-Autorisierung nötig");
            return null;
        }

        if (tokens.ExpiresAt < DateTimeOffset.UtcNow.AddHours(1) && !string.IsNullOrEmpty(tokens.RefreshToken))
        {
            Log.Info("Access-Token läuft ab, versuche Refresh");
            var refreshed = await RequestTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = tokens.RefreshToken,
            }, ct);
            if (refreshed == null) return null;
            refreshed.Save();
            return refreshed.AccessToken;
        }

        return tokens.AccessToken;
    }

    private async Task<bool> TryAuthenticateAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var resp = await SendCommandAsync("AUTHENTICATE", new { access_token = accessToken }, ct);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Info("AUTHENTICATE abgelehnt: " + ex.Message);
            return false;
        }
    }

    private async Task<TokenStore> ExchangeCodeAsync(string code, CancellationToken ct)
    {
        var tokens = await RequestTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = _config.RedirectUri,
        }, ct);
        return tokens ?? throw new InvalidOperationException(
            "OAuth-Token-Austausch fehlgeschlagen (Client Secret und Redirect-URI prüfen)");
    }

    private async Task<TokenStore?> RequestTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        try
        {
            form["client_id"] = _config.ClientId;
            form["client_secret"] = _config.ClientSecret;

            using var response = await Http.PostAsync("https://discord.com/api/oauth2/token",
                new FormUrlEncodedContent(form), ct);
            string body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                Log.Error($"Token-Request fehlgeschlagen ({(int)response.StatusCode}): {body}");
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return new TokenStore
            {
                AccessToken = root.GetProperty("access_token").GetString()!,
                RefreshToken = root.TryGetProperty("refresh_token", out var r) ? r.GetString() ?? "" : "",
                Scope = root.TryGetProperty("scope", out var s) ? s.GetString() ?? "" : "",
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32()),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error("Token-Request fehlgeschlagen", ex);
            return null;
        }
    }

    private async Task<JsonDocument> SendCommandAsync(string cmd, object args, CancellationToken ct, string? evt = null)
    {
        var pipe = _pipe ?? throw new InvalidOperationException("Nicht mit Discord verbunden");
        string nonce = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock)
        {
            _pending[nonce] = tcs;
        }

        object envelope = evt == null
            ? new { nonce, cmd, args }
            : new { nonce, cmd, evt, args };
        await SendFrameAsync(pipe, OpFrame, JsonSerializer.Serialize(envelope), ct);

        // Großzügiger Timeout: bei AUTHORIZE muss der Nutzer erst im Popup klicken
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        await using var reg = timeout.Token.Register(() => tcs.TrySetCanceled());
        return await tcs.Task;
    }

    private async Task<NamedPipeClientStream?> TryOpenPipeAsync(CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}",
                PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(200, ct);
                return pipe;
            }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                throw;
            }
            catch
            {
                pipe.Dispose();
            }
        }
        return null;
    }

    private async Task SendFrameAsync(NamedPipeClientStream pipe, int op, string payload, CancellationToken ct)
    {
        byte[] json = Encoding.UTF8.GetBytes(payload);
        byte[] buffer = new byte[8 + json.Length];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), op);
        BitConverter.TryWriteBytes(buffer.AsSpan(4, 4), json.Length);
        json.CopyTo(buffer, 8);

        await _writeLock.WaitAsync(ct);
        try
        {
            await pipe.WriteAsync(buffer, ct);
            await pipe.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<(int Op, string Payload)> ReadFrameAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        byte[] header = await ReadExactAsync(pipe, 8, ct);
        int op = BitConverter.ToInt32(header, 0);
        int length = BitConverter.ToInt32(header, 4);
        if (length < 0 || length > 1_000_000)
        {
            throw new IOException($"Ungültige Framelänge: {length}");
        }
        byte[] body = await ReadExactAsync(pipe, length, ct);
        return (op, Encoding.UTF8.GetString(body));
    }

    private static async Task<byte[]> ReadExactAsync(NamedPipeClientStream pipe, int count, CancellationToken ct)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await pipe.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0)
            {
                throw new EndOfStreamException("Discord hat die Pipe geschlossen");
            }
            offset += read;
        }
        return buffer;
    }

    private void FailAllPending(Exception ex)
    {
        lock (_pendingLock)
        {
            foreach (var tcs in _pending.Values)
            {
                tcs.TrySetException(ex);
            }
            _pending.Clear();
        }
    }

    private void ClosePipe()
    {
        try { _pipe?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        ClosePipe();
        _cts.Dispose();
    }
}
