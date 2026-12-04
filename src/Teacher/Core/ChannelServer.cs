using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassroomCast.Teacher.Core;

public class ChannelServer
{
    private class OutMsg
    {
        public byte[]? Bin;
        public string? Text;
    }

    private class WsState
    {
        public required StudentSession Session;
        public required Channel<OutMsg> Outbox;
    }

    private WebApplication? _app;
    private readonly ConcurrentDictionary<string, StudentSession> _students = new();
    private readonly List<SharedFile> _files = new();
    private readonly object _filesLock = new();
    private readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public readonly StreamBroadcaster Broadcaster = new();
    public readonly Recorder Recorder = new();
    public AppSettings Settings;

    public bool IsRunning => _app != null;

    public event Action? StudentsChanged;
    public event Action<ChatMessage>? MessageReceived;
    public event Action<string>? Log;
    public event Action? FilesChanged;

    public void LogMessage(string text) => Log?.Invoke(text);

    public ChannelServer()
    {
        Settings = SettingsStore.Load();
        LoadFiles();
        LoadSessions();

        Broadcaster.InitReady += init =>
        {
            Recorder.Write(init);
            // 开播/画质切换/降级后：通知客户端按真实音轨情况重建播放器，并补发新的初始化段
            _ = BroadcastJsonAsync(new { type = "reinit", hasAudio = CurrentHasAudio });
            foreach (var s in _students.Values)
                GetOutbox(s.Token)?.Writer.TryWrite(new OutMsg { Bin = init });
        };
        Broadcaster.SegmentReady += seg =>
        {
            Interlocked.Increment(ref _segmentCount);
            Recorder.Write(seg);
            var msg = new OutMsg { Bin = seg };
            foreach (var kv in _students)
                if (kv.Value.Socket != null)
                    GetOutbox(kv.Value.Token)?.Writer.TryWrite(msg);
        };
        Broadcaster.Stopped += OnBroadcastStopped;

        // 学生名单任何变化都持久化，保证教师端重启后会话可恢复
        StudentsChanged += () => SaveSessions();
    }

    private readonly ConcurrentDictionary<string, WsState> _wsStates = new();

    private Channel<OutMsg>? GetOutbox(string token)
        => _wsStates.TryGetValue(token, out var s) ? s.Outbox : null;

    public IReadOnlyList<StudentSession> Students => _students.Values.ToList();
    public int StudentCount => _students.Count;

    public IReadOnlyList<SharedFile> Files { get { lock (_filesLock) return _files.ToList(); } }

    // ---------- 生命周期 ----------

    public async Task StartAsync(int port)
    {
        if (_app != null) return;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

        var app = builder.Build();

        // 把静态文件等中间件的异常记录到 data/error.log（WinExe 无控制台）
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (Exception ex)
            {
                App.LogError($"HTTP {ctx.Request.Path}", ex);
                throw;
            }
        });

        // 学生端静态页：优先物理目录（开发调试），否则用嵌入资源（单文件发布）
        var physicalWwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        IFileProvider fileProvider = Directory.Exists(physicalWwwroot)
            ? new CompositeFileProvider(
                new PhysicalFileProvider(physicalWwwroot),
                new EmbeddedWwwrootProvider())
            : new EmbeddedWwwrootProvider();

        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            OnPrepareResponse = ctx =>
            {
                ctx.Context.Response.Headers.CacheControl = "no-store, no-cache";
                ctx.Context.Response.Headers.Pragma = "no-cache";
            }
        });
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

        // 根路径直接返回学生端首页（不依赖 DefaultFiles 的目录探测）
        app.MapGet("/", async (HttpContext ctx) =>
        {
            var fi = fileProvider.GetFileInfo("index.html");
            if (!fi.Exists) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-store, no-cache";
            await using var s = fi.CreateReadStream();
            await s.CopyToAsync(ctx.Response.Body);
        });

        app.MapGet("/api/info", () => Results.Json(new
        {
            name = "ClassroomCast",
            live = Broadcaster.IsLive,
            viewers = StudentCount
        }));

        app.MapPost("/api/join", async (HttpContext ctx) =>
        {
            JoinRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<JoinRequest>(_json); }
            catch { return Results.BadRequest(new { error = "请求格式错误" }); }
            if (req == null) return Results.BadRequest(new { error = "请求格式错误" });

            var nick = (req.Nickname ?? "").Trim();
            if (nick.Length == 0) return Results.BadRequest(new { error = "请输入昵称" });
            if (nick.Length > 20) nick = nick[..20];
            if (req.Password != Settings.Password)
                return Results.Json(new { error = "频道密码错误" }, statusCode: 403);
            if (_students.Values.Any(s => string.Equals(s.Nickname, nick, StringComparison.OrdinalIgnoreCase)))
                return Results.Json(new { error = "昵称已被占用，请换一个" }, statusCode: 409);

            var session = new StudentSession
            {
                Token = Guid.NewGuid().ToString("N"),
                Nickname = nick,
                Ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?"
            };
            _students[session.Token] = session;
            StudentsChanged?.Invoke();
            EmitSystem($"{nick} 加入了频道");
            Log?.Invoke($"{nick} ({session.Ip}) 加入，在线 {_students.Count} 人");
            // 30 秒内未建立 WebSocket 的会话自动清理（防止刷新/只调接口造成的幽灵会话）
            ScheduleSessionExpiry(session, 30);
            return Results.Json(new { token = session.Token });
        });

        app.MapGet("/api/files", (string? token) =>
        {
            if (!ValidToken(token)) return Results.Unauthorized();
            lock (_filesLock)
                return Results.Json(_files.Select(f => f.ToDto()));
        });

        app.MapGet("/api/files/{id}/download", (string id, string? token) =>
        {
            if (!ValidToken(token)) return Results.Unauthorized();
            SharedFile? f;
            lock (_filesLock) f = _files.FirstOrDefault(x => x.Id == id);
            if (f == null || !File.Exists(f.Path)) return Results.NotFound();
            return Results.File(f.Path, "application/octet-stream", f.Name);
        });

        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            var token = ctx.Request.Query["token"].ToString();
            if (!_students.TryGetValue(token, out var session))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await HandleWebSocketAsync(session, ws, ctx.RequestAborted);
        });

        _app = app;
        await app.StartAsync();
        Log?.Invoke($"服务器已启动，端口 {port}");
    }

    public async Task StopAsync()
    {
        StopBroadcast();
        if (_app == null) return;
        foreach (var s in _students.Values)
            await CloseSessionSocketAsync(s, "服务器已关闭");
        _students.Clear();
        _wsStates.Clear();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
        StudentsChanged?.Invoke();
        Log?.Invoke("服务器已停止");
    }

    // ---------- 推流控制 ----------

    private bool _stopIntended;
    private QualityPreset _lastQuality;
    private string _lastMic = "";
    private bool _lastWithAudio;
    private long _segmentCount;
    private long _segmentCountAtStart;

    /// <summary>当前推流是否含音轨（降级后变为 false），客户端据此选择 MSE 解码参数。</summary>
    public bool CurrentHasAudio { get; private set; }

    public void StartBroadcast(QualityPreset quality, string micDevice, bool withAudio)
    {
        _stopIntended = false;
        _lastQuality = quality;
        _lastMic = micDevice;
        _lastWithAudio = withAudio;
        CurrentHasAudio = withAudio;
        _segmentCountAtStart = Interlocked.Read(ref _segmentCount);
        Broadcaster.Start(quality, micDevice, withAudio);
        Log?.Invoke($"开始推流：{quality.DisplayName()}" + (withAudio ? $"，麦克风：{micDevice}" : "（无音频）"));
        if (withAudio) _ = StartupWatchdogAsync();
    }

    // 音频设备「能打开但不出数据」时 ffmpeg 不会退出，20 秒内没有任何分片则降级为无音频
    private async Task StartupWatchdogAsync()
    {
        await Task.Delay(20000);
        if (_stopIntended || !_lastWithAudio || !Broadcaster.IsLive) return;
        if (Interlocked.Read(ref _segmentCount) != _segmentCountAtStart) return;
        _lastWithAudio = false;
        CurrentHasAudio = false;
        Log?.Invoke("20 秒未收到音视频数据，疑似麦克风设备异常，已切换为无音频推流");
        try { Broadcaster.Start(_lastQuality, "", false); } catch (Exception ex) { Log?.Invoke($"重试失败：{ex.Message}"); }
    }

    private void OnBroadcastStopped(string err, int gen)
    {
        // 旧代次的停止事件（主动停播/切换画质引起）不处理
        if (gen != Broadcaster.CurrentGeneration) return;
        Log?.Invoke(string.IsNullOrWhiteSpace(err) ? "推流已停止" : $"推流停止：{err}");
        if (Recorder.IsRecording) Recorder.Stop();
        // 麦克风打开失败时自动降级为无音频重试一次
        if (!_stopIntended && _lastWithAudio)
        {
            _lastWithAudio = false;
            CurrentHasAudio = false;
            Log?.Invoke("麦克风采集失败，已自动切换为无音频推流");
            try { Broadcaster.Start(_lastQuality, "", false); } catch (Exception ex) { Log?.Invoke($"重试失败：{ex.Message}"); }
        }
    }

    public void StopBroadcast()
    {
        _stopIntended = true;
        Broadcaster.Stop();
        if (Recorder.IsRecording)
        {
            var path = Recorder.Stop();
            Log?.Invoke($"录制已保存：{path}");
        }
    }

    public void NotifyReinit()
        => _ = BroadcastJsonAsync(new { type = "reinit" });

    // ---------- 学生管理 ----------

    public bool ValidToken(string? token)
        => token != null && _students.ContainsKey(token);

    public async Task KickAsync(string token)
    {
        if (!_students.TryRemove(token, out var s)) return;
        await CloseSessionSocketAsync(s, "kicked");
        StudentsChanged?.Invoke();
        EmitSystem($"{s.Nickname} 已被教师移出频道");
        Log?.Invoke($"已踢出 {s.Nickname}");
    }

    public async Task SetMuteAsync(string token, bool muted)
    {
        if (!_students.TryGetValue(token, out var s)) return;
        s.Muted = muted;
        StudentsChanged?.Invoke();
        await SendJsonToAsync(s, new { type = "muted", value = muted });
        Log?.Invoke($"{(muted ? "禁言" : "解除禁言")}：{s.Nickname}");
    }

    // ---------- 文件下发 ----------

    public SharedFile AddFile(string sourcePath)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var dest = Path.Combine(SettingsStore.SharedDir, $"{id}_{Path.GetFileName(sourcePath)}");
        File.Copy(sourcePath, dest, overwrite: true);
        var f = new SharedFile
        {
            Id = id,
            Name = Path.GetFileName(sourcePath),
            Path = dest,
            Size = new FileInfo(dest).Length
        };
        lock (_filesLock) _files.Add(f);
        SaveFiles();
        FilesChanged?.Invoke();
        return f;
    }

    public void RemoveFile(string id)
    {
        lock (_filesLock)
        {
            var f = _files.FirstOrDefault(x => x.Id == id);
            if (f == null) return;
            _files.Remove(f);
            try { if (File.Exists(f.Path)) File.Delete(f.Path); } catch { }
        }
        SaveFiles();
        FilesChanged?.Invoke();
    }

    public async Task NotifyFileAsync(SharedFile f)
    {
        await BroadcastJsonAsync(new { type = "file_notice", name = f.Name });
        EmitSystem($"教师分享了文件：{f.Name}（请到「文件」页下载）");
    }

    private string FilesMetaPath => Path.Combine(SettingsStore.SharedDir, "files.json");

    // ---------- 会话持久化（教师端重启后学生刷新页面可免登录恢复） ----------

    private string SessionsPath => Path.Combine(SettingsStore.DataDir, "sessions.json");

    private void SaveSessions()
    {
        try
        {
            var list = _students.Values.Select(s => new PersistedSession
            {
                Token = s.Token,
                Nickname = s.Nickname,
                Ip = s.Ip,
                JoinedAt = s.JoinedAt,
                Muted = s.Muted
            });
            File.WriteAllText(SessionsPath, JsonSerializer.Serialize(list));
        }
        catch { }
    }

    private void LoadSessions()
    {
        try
        {
            if (!File.Exists(SessionsPath)) return;
            var list = JsonSerializer.Deserialize<List<PersistedSession>>(File.ReadAllText(SessionsPath));
            if (list == null) return;
            foreach (var p in list)
            {
                var s = new StudentSession
                {
                    Token = p.Token,
                    Nickname = p.Nickname,
                    Ip = p.Ip,
                    JoinedAt = p.JoinedAt,
                    Muted = p.Muted
                };
                _students[s.Token] = s;
                // 恢复的会话若 5 分钟内未重连则清除
                ScheduleSessionExpiry(s, 300);
            }
        }
        catch { }
    }

    private class PersistedSession
    {
        public string Token { get; set; } = "";
        public string Nickname { get; set; } = "";
        public string Ip { get; set; } = "";
        public DateTime JoinedAt { get; set; }
        public bool Muted { get; set; }
    }

    private void SaveFiles()
    {
        try
        {
            lock (_filesLock)
                File.WriteAllText(FilesMetaPath, JsonSerializer.Serialize(_files));
        }
        catch { }
    }

    private void LoadFiles()
    {
        try
        {
            if (!File.Exists(FilesMetaPath)) return;
            var list = JsonSerializer.Deserialize<List<SharedFile>>(File.ReadAllText(FilesMetaPath));
            if (list == null) return;
            lock (_filesLock)
                _files.AddRange(list.Where(f => File.Exists(f.Path)));
        }
        catch { }
    }

    // ---------- 聊天 / 弹幕 ----------

    public async Task BroadcastJsonAsync(object msg)
    {
        var text = JsonSerializer.Serialize(msg, _json);
        foreach (var s in _students.Values)
            GetOutbox(s.Token)?.Writer.TryWrite(new OutMsg { Text = text });
        await Task.CompletedTask;
    }

    private Task SendJsonToAsync(StudentSession s, object msg)
    {
        GetOutbox(s.Token)?.Writer.TryWrite(new OutMsg { Text = JsonSerializer.Serialize(msg, _json) });
        return Task.CompletedTask;
    }

    private void EmitSystem(string text)
    {
        var msg = new ChatMessage { Kind = "system", Nick = "", Text = text };
        MessageReceived?.Invoke(msg);
        _ = BroadcastJsonAsync(new { type = "system", text });
    }

    // ---------- WebSocket 会话 ----------

    /// <summary>会话在断开 WebSocket 后保留一段时间，允许刷新页面后凭原 token 恢复。</summary>
    private void ScheduleSessionExpiry(StudentSession session, int seconds)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            if (_students.TryGetValue(session.Token, out var s) && s.Socket == null)
            {
                _students.TryRemove(session.Token, out _);
                StudentsChanged?.Invoke();
                EmitSystem($"{s.Nickname} 离开了频道");
                Log?.Invoke($"{s.Nickname} 会话过期，在线 {_students.Count} 人");
            }
        });
    }

    private async Task HandleWebSocketAsync(StudentSession session, WebSocket ws, CancellationToken appAborted)
    {
        var outbox = Channel.CreateBounded<OutMsg>(new BoundedChannelOptions(120)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true
        });
        var state = new WsState { Session = session, Outbox = outbox };
        _wsStates[session.Token] = state;
        // 同一学生重复连接（如开了两个标签页）：顶掉旧连接
        if (session.Socket is { State: WebSocketState.Open } old)
        {
            try { await old.CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced", CancellationToken.None); } catch { }
        }
        session.Socket = ws;
        StudentsChanged?.Invoke();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(appAborted);

        var sender = Task.Run(async () =>
        {
            try
            {
                // 先告知音轨情况（客户端据此选择解码参数），再补发初始化段
                await ws.SendAsync(
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                        new { type = "reinit", hasAudio = CurrentHasAudio }, _json)),
                    WebSocketMessageType.Text, true, cts.Token);
                var init = Broadcaster.InitSegment;
                if (init != null)
                    await ws.SendAsync(init, WebSocketMessageType.Binary, true, cts.Token);

                await foreach (var m in outbox.Reader.ReadAllAsync(cts.Token))
                {
                    if (m.Bin != null)
                        await ws.SendAsync(m.Bin, WebSocketMessageType.Binary, true, cts.Token);
                    else if (m.Text != null)
                        await ws.SendAsync(Encoding.UTF8.GetBytes(m.Text), WebSocketMessageType.Text, true, cts.Token);
                }
            }
            catch { }
        }, cts.Token);

        var buffer = new byte[64 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) continue;

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                await HandleClientMessageAsync(session, text);
            }
        }
        catch { }
        finally
        {
            outbox.Writer.TryComplete();
            try { await sender; } catch { }
            // 只有当前 socket 没被新连接顶替时才进入离线宽限期
            if (session.Socket == ws)
            {
                _wsStates.TryRemove(session.Token, out _);
                session.Socket = null;
                StudentsChanged?.Invoke();
                ScheduleSessionExpiry(session, 90);
                Log?.Invoke($"{session.Nickname} 连接断开，进入 90 秒重连宽限期");
            }
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        }
    }

    private async Task HandleClientMessageAsync(StudentSession session, string json)
    {
        ClientMessage? msg;
        try { msg = JsonSerializer.Deserialize<ClientMessage>(json, _json); }
        catch { return; }
        if (msg == null || string.IsNullOrWhiteSpace(msg.Text)) return;
        var text = msg.Text.Trim();
        if (text.Length > 200) text = text[..200];

        if (session.Muted)
        {
            await SendJsonToAsync(session, new { type = "system", text = "你已被禁言，无法发言" });
            return;
        }

        switch (msg.Type)
        {
            case "chat":
                MessageReceived?.Invoke(new ChatMessage { Kind = "chat", Nick = session.Nickname, Text = text });
                await BroadcastJsonAsync(new { type = "chat", nick = session.Nickname, text, ts = DateTime.Now.ToString("HH:mm:ss") });
                break;
            case "danmaku":
                MessageReceived?.Invoke(new ChatMessage { Kind = "danmaku", Nick = session.Nickname, Text = text });
                await BroadcastJsonAsync(new { type = "danmaku", nick = session.Nickname, text });
                break;
        }
    }

    private async Task CloseSessionSocketAsync(StudentSession s, string reason)
    {
        if (_wsStates.TryGetValue(s.Token, out var state))
            state.Outbox.Writer.TryWrite(new OutMsg { Text = JsonSerializer.Serialize(new { type = reason == "kicked" ? "kicked" : "system", text = reason == "kicked" ? "你已被教师移出频道" : reason }) });
        try
        {
            if (s.Socket is { State: WebSocketState.Open } ws)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None);
        }
        catch { }
    }

    // ---------- 工具 ----------

    public static List<string> GetLocalIPv4Addresses()
    {
        var ips = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;
            foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    ips.Add(addr.Address.ToString());
        }
        return ips;
    }

    private class JoinRequest
    {
        public string? Password { get; set; }
        public string? Nickname { get; set; }
    }

    private class ClientMessage
    {
        public string? Type { get; set; }
        public string? Text { get; set; }
    }
}
