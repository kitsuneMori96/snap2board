using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace Snap2Board;

internal sealed class TrayApp : ApplicationContext
{
    private const long CatchUpMaxAgeMs = 5 * 60 * 1000;
    // 下载与索引发现解耦：热点带宽下最多两路并行，有限队列按最新 seq 优先
    private const int MaxParallelDownloads = 2;
    private const int DownloadQueueCapacity = 64;
    private const int RetryDelayMs = 2000;
    // 服务端约 15s 一次心跳，空闲 45s 视为连接超时
    private const int SseIdleTimeoutMs = 45000;
    // 历史本身只留 10 条，一次补课再往下拉也会被裁掉
    private const int MaxCatchUpPerBatch = 10;
    // 单条失败最多跨轮重试几次；到点放弃，绝不长期占着队列
    private const int PendingMaxAttempts = 3;

    // 连拍组：拍摄时间相差 30 秒内的图视为同一组题目，一起放进剪贴板文件列表
    private const long BurstWindowMs = 30 * 1000;

    private enum TrackState { Queued, InFlight, RetryPending, Terminal }

    private sealed class ItemTrack
    {
        public ItemTrack(HubItem item) => Item = item;
        public HubItem Item { get; }
        public int Attempts { get; set; }
        public TrackState State { get; set; }
        // 参与同批 sha256 去重的条目（过期/回声/放弃/重复项不参与），重拉索引时保持同样语义
        public bool CountedForSha { get; set; }
    }

    private sealed record BurstEntry(long Seq, string Path, string Mime, string Name, long CapturedAt);

    private readonly Config _config;
    private readonly HubClient _hub = new();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pushItem;
    private readonly ToolStripMenuItem _historyItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ClipboardWatcher _watcher;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _syncWake = new(0, 1);
    private readonly SemaphoreSlim _discoveryWake = new(0, 1);
    private readonly string? _autoPairCode;
    private string _host = "";
    private bool _connected;
    private bool _pushEnabled = true;
    private string _lastPushedSha = "";
    private string _statusText = "未连接";
    private DateTime? _lastSyncAt;
    private PanelForm? _panel;
    private DateTime _lastProbeLogAt;
    private string _lastProbeNote = "";
    // 索引分类、下载队列、游标推进都由 _stateGate 串行化
    private readonly object _stateGate = new();
    private readonly Dictionary<string, ItemTrack> _tracksById = new();
    private readonly SortedDictionary<long, ItemTrack> _tracksBySeq = new();
    private readonly SortedDictionary<long, ItemTrack> _downloadQueue = new();
    private readonly HashSet<string> _queuedIds = new();
    private TaskCompletionSource _queueChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, byte> _abandoned = new();
    // 并行剪贴板写入 + 媒体清理期间保护正在落盘/刚落盘但还没进历史的文件
    private readonly object _mediaGate = new();
    private readonly HashSet<string> _protectedMedia = new(StringComparer.OrdinalIgnoreCase);
    // 当前连拍组的文件列表，用来刷新剪贴板里的多文件内容
    private readonly List<BurstEntry> _burst = new();
    private readonly object _burstGate = new();
    private long _lastWrittenSeq;

    internal string StatusText => _statusText;

    internal string StatusDetail
    {
        get
        {
            var sync = _lastSyncAt is { } at ? at.ToString("HH:mm:ss") : "—";
            var origin = string.IsNullOrEmpty(_host) ? "—" : $"{_host}:{_config.Port}";
            return $"hub {origin}   游标 #{_config.Cursor}   最近同步 {sync}";
        }
    }

    public TrayApp(CliOptions options)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        // 剪贴板延迟渲染的宿主窗口必须建在有消息循环的 UI 线程上
        ClipboardWriter.Init();
        Toast.Init();
        _config = Config.Load();
        // 重启后不要把更旧的历史图重新写到剪贴板
        _lastWrittenSeq = ClipboardHistory.All().Select(e => e.Seq).DefaultIfEmpty(0).Max();
        if (!string.IsNullOrWhiteSpace(options.Host))
        {
            ApplyHostArgument(options.Host);
        }
        _autoPairCode = options.PairCode;

        _statusItem = new ToolStripMenuItem("未连接") { Enabled = false };
        _pushItem = new ToolStripMenuItem("上传剪贴板图片", null, (_, _) => TogglePush()) { Checked = true };
        _historyItem = new ToolStripMenuItem("历史（最近 10 张）");
        _autoStartItem = new ToolStripMenuItem("开机自启", null, (_, _) => ToggleAutoStart())
        {
            Checked = AutoStart.IsEnabled()
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("面板…", null, (_, _) => ShowPanel()));
        menu.Items.Add(new ToolStripMenuItem("配对…", null, (_, _) => PromptPair()));
        menu.Items.Add(new ToolStripMenuItem("指定地址…", null, (_, _) => PromptHost()));
        menu.Items.Add(new ToolStripMenuItem("立即同步", null, (_, _) => ManualSync()));
        menu.Items.Add(_pushItem);
        menu.Items.Add(new ToolStripMenuItem("上传当前剪贴板", null, (_, _) => ManualUpload()));
        menu.Items.Add(_historyItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripMenuItem("打开媒体文件夹", null, (_, _) => OpenFolder(AppLog.MediaRoot)));
        menu.Items.Add(new ToolStripMenuItem("打开日志", null, (_, _) => OpenFile(AppLog.LogPath)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => ExitApp()));
        menu.Opening += (_, _) => RebuildHistoryMenu();

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Get(),
            Text = "Snap2Board",
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => ShowPanel();

        AppLog.Info("托盘程序启动");
        _watcher = new ClipboardWatcher();
        _watcher.ImageCaptured += OnClipboardImage;
        if (options.ShowPanel)
        {
            // 构造函数里还没有消息循环，等 Application.Run 起来再开窗
            _ui.Post(_ => ShowPanel(), null);
        }
        _ = Task.Run(async () =>
        {
            // 先清理再启动发现/索引/下载循环
            PruneMedia();
            var ct = _cts.Token;
            var workers = Enumerable.Range(0, MaxParallelDownloads)
                .Select(_ => Task.Run(() => DownloadWorkerLoopAsync(ct)))
                .ToList();
            var coordinator = Task.Run(() => SyncCoordinatorLoopAsync(ct));
            var discovery = Task.Run(() => DiscoveryLoopAsync(ct));
            await Task.WhenAll(workers.Append(coordinator).Append(discovery));
        });
    }

    internal void ShowPanel()
    {
        if (_panel == null || _panel.IsDisposed)
        {
            _panel = new PanelForm(this);
        }
        if (!_panel.Visible)
        {
            _panel.Show();
        }
        if (_panel.WindowState == FormWindowState.Minimized)
        {
            _panel.WindowState = FormWindowState.Normal;
        }
        _panel.Activate();
    }

    internal void OpenMediaFolder() => OpenFolder(AppLog.MediaRoot);

    internal void OpenLogFile() => OpenFile(AppLog.LogPath);

    private void RebuildHistoryMenu()
    {
        _historyItem.DropDownItems.Clear();
        var all = ClipboardHistory.All();
        if (all.Count == 0)
        {
            _historyItem.DropDownItems.Add(new ToolStripMenuItem("（还没有记录）") { Enabled = false });
            return;
        }
        for (var i = 0; i < all.Count; i++)
        {
            var index = i;
            var entry = all[i];
            var stamp = entry.CapturedAt > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(entry.CapturedAt).LocalDateTime
                : File.GetLastWriteTime(entry.Path);
            var item = new ToolStripMenuItem($"{stamp:MM-dd HH:mm:ss}  #{entry.Seq}  {entry.Name}", null,
                (_, _) => Restore(index));
            if (!File.Exists(entry.Path)) item.Enabled = false;
            _historyItem.DropDownItems.Add(item);
        }
        _historyItem.DropDownItems.Add(new ToolStripSeparator());
        _historyItem.DropDownItems.Add(new ToolStripMenuItem("恢复上一张", null, (_, _) => Restore(1)));
    }

    internal void Restore(int index)
    {
        var entry = ClipboardHistory.Get(index);
        if (entry == null)
        {
            AppLog.Info("历史里没有这一张");
            return;
        }
        if (!File.Exists(entry.Path))
        {
            AppLog.Info($"历史文件已不存在: {entry.Path}");
            return;
        }
        try
        {
            ClipboardWriter.Write(entry.Path, entry.Mime);
            ClipboardHistory.Record(entry);
            AppLog.Info($"恢复历史 #{entry.Seq} {entry.Name}");
            ShowBalloon($"已恢复 #{entry.Seq}");
        }
        catch (Exception ex)
        {
            AppLog.Info($"恢复失败: {ex.Message}");
        }
    }

    private void OnClipboardImage(ClipboardImage image)
    {
        if (!_pushEnabled) return;
        if (image.Sha256 == _lastPushedSha) return;
        if (image.Png.Length > 50 * 1024 * 1024)
        {
            AppLog.Info($"剪贴板图片过大，跳过: {image.Png.Length} bytes");
            return;
        }
        _lastPushedSha = image.Sha256;
        _ = Task.Run(() => PushAsync(image));
    }

    private void ToggleAutoStart()
    {
        var want = !_autoStartItem.Checked;
        if (AutoStart.Set(want))
        {
            _autoStartItem.Checked = want;
            ShowBalloon(want ? "已加入开机启动" : "已取消开机启动");
        }
    }

    private void TogglePush()
    {
        _pushEnabled = !_pushEnabled;
        _pushItem.Checked = _pushEnabled;
        AppLog.Info(_pushEnabled ? "剪贴板上传已开启" : "剪贴板上传已关闭");
    }

    internal void ManualUpload()
    {
        if (!Clipboard.ContainsImage())
        {
            AppLog.Info("剪贴板里没有图片");
            return;
        }
        try
        {
            using var img = Clipboard.GetImage();
            if (img == null) return;
            using var stream = new MemoryStream();
            img.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            var png = stream.ToArray();
            var sha = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();
            _lastPushedSha = sha;
            _ = Task.Run(() => PushAsync(new ClipboardImage(png, sha, img.Width, img.Height)));
        }
        catch (Exception ex)
        {
            AppLog.Info($"读取剪贴板失败: {ex.Message}");
        }
    }

    private async Task PushAsync(ClipboardImage image)
    {
        if (!_connected || string.IsNullOrEmpty(_config.Token))
        {
            AppLog.Info("未连接手机，剪贴板图片未上传");
            return;
        }
        try
        {
            var name = $"clip-{DateTime.Now:yyyyMMdd-HHmmss}.png";
            var ok = await _hub.PushImageAsync(
                _host, _config.Port, _config.Token, image.Png, image.Sha256, name,
                DateTimeOffset.Now.ToUnixTimeMilliseconds(), _cts.Token);
            AppLog.Info(ok
                ? $"已上传剪贴板图片 {image.Width}x{image.Height} ({image.Png.Length} bytes)"
                : "上传剪贴板图片失败");
            if (ok) ShowBalloon("已存入手机相册");
        }
        catch (Exception ex)
        {
            AppLog.Info($"上传异常: {ex.Message}");
        }
        finally
        {
            // PNG 缓冲和大图解码都是几十 MB 的临时分配，上传完把内存还给系统
            MemoryCleanup.Trim();
        }
    }

    private void ApplyHostArgument(string value)
    {
        var parts = value.Trim().Split(':');
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return;
        _config.Host = parts[0].Trim();
        if (parts.Length > 1 && int.TryParse(parts[1], out var port) && port is > 0 and < 65536)
        {
            _config.Port = port;
        }
        _config.Save();
    }

    internal void PromptHost()
    {
        using var dialog = new HostDialog($"{_config.Host}:{_config.Port}");
        if (dialog.ShowDialog() != DialogResult.OK || dialog.Address.Length == 0) return;
        ApplyHostArgument(dialog.Address);
        _connected = false;
        AppLog.Info($"手动指定 hub 地址: {_config.Host}:{_config.Port}");
        _ = Task.Run(async () =>
        {
            try
            {
                var host = await DiscoverAsync(_cts.Token);
                SetStatus(host == null ? "未连接" : $"已连接 {host}:{_config.Port}");
            }
            catch (Exception ex)
            {
                AppLog.Info($"指定地址后连接失败: {ex.Message}");
            }
        });
    }

    private async Task DiscoveryLoopAsync(CancellationToken ct)
    {
        if (_autoPairCode != null)
        {
            for (var i = 0; i < 30 && !ct.IsCancellationRequested; i++)
            {
                if (await DiscoverAsync(ct) != null)
                {
                    await PerformPairAsync(_autoPairCode, ct);
                    break;
                }
                if (!await TaskDelayOrCancel(TimeSpan.FromSeconds(1), ct)) return;
            }
        }

        var backoffMs = 1000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_connected || string.IsNullOrWhiteSpace(_host))
                {
                    var host = await DiscoverAsync(ct);
                    if (host == null)
                    {
                        _connected = false;
                        SetStatus("未连接");
                        if (!await DelayDiscoveryOrCancel(TimeSpan.FromSeconds(2), ct)) break;
                        continue;
                    }
                }
                if (string.IsNullOrEmpty(_config.Token))
                {
                    SetStatus($"待配对 {_host}");
                    if (!await DelayDiscoveryOrCancel(TimeSpan.FromSeconds(2), ct)) break;
                    continue;
                }

                var outcome = await RunEventsSessionAsync(ct);
                if (ct.IsCancellationRequested) break;
                if (outcome.Fallback)
                {
                    backoffMs = 1000;
                    await PollFallbackLoopAsync(ct);
                    continue;
                }
                _connected = false;
                SetStatus("连接中断");
                if (outcome.Healthy) backoffMs = 1000;
                if (!await DelayDiscoveryOrCancel(TimeSpan.FromMilliseconds(backoffMs), ct)) break;
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("SSE 连接超时，稍后重试");
                _connected = false;
                if (!await DelayDiscoveryOrCancel(TimeSpan.FromMilliseconds(backoffMs), ct)) break;
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
            catch (Exception ex)
            {
                AppLog.Info($"SSE 连接异常: {ex.Message}");
                _connected = false;
                SetStatus("连接中断");
                if (!await DelayDiscoveryOrCancel(TimeSpan.FromMilliseconds(backoffMs), ct)) break;
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
        }
    }

    private static async Task<bool> TaskDelayOrCancel(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> DelayDiscoveryOrCancel(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await _discoveryWake.WaitAsync(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task PollFallbackLoopAsync(CancellationToken ct)
    {
        AppLog.Info("使用索引轮询模式（旧版 hub 不支持 SSE）");
        while (!ct.IsCancellationRequested)
        {
            if (!_connected || string.IsNullOrWhiteSpace(_host))
            {
                var host = await DiscoverAsync(ct);
                if (host == null)
                {
                    _connected = false;
                    SetStatus("未连接");
                    if (!await DelayDiscoveryOrCancel(TimeSpan.FromSeconds(2), ct)) return;
                    continue;
                }
            }
            RequestSync();
            if (!await DelayDiscoveryOrCancel(TimeSpan.FromSeconds(2), ct)) return;
        }
    }

    /// <summary>建一条 SSE 长连接并无限读；404/501 返回 Fallback 让调用方回退原有轮询。</summary>
    private async Task<(bool Fallback, bool Healthy)> RunEventsSessionAsync(CancellationToken ct)
    {
        using var response = await _hub.OpenEventsAsync(_host, _config.Port, _config.Token, ct);
        if (response.StatusCode == HttpStatusCode.NotFound ||
            response.StatusCode == HttpStatusCode.NotImplemented)
        {
            AppLog.Info($"SSE 不可用（HTTP {(int)response.StatusCode}），回退索引轮询");
            return (true, false);
        }
        response.EnsureSuccessStatusCode();
        _connected = true;
        _lastProbeNote = "";
        SetStatus($"已连接 {_host}:{_config.Port}");
        AppLog.Info($"SSE 已连接 {_host}:{_config.Port}");
        RequestSync(); // 连接建立/恢复后立刻按持久化游标补拉索引

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var eventName = "";
        var data = new StringBuilder();
        var healthy = false;
        var connectedAt = Stopwatch.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            string? line;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(TimeSpan.FromMilliseconds(SseIdleTimeoutMs));
                try
                {
                    line = await reader.ReadLineAsync(readCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    AppLog.Info($"SSE 空闲超过 {SseIdleTimeoutMs / 1000}s，重连");
                    return (false, healthy || Stopwatch.GetElapsedTime(connectedAt).TotalSeconds >= 5);
                }
            }
            if (line == null)
            {
                AppLog.Info("SSE 连接被服务端关闭");
                return (false, healthy || Stopwatch.GetElapsedTime(connectedAt).TotalSeconds >= 5);
            }
            if (line.Length == 0)
            {
                if (eventName == "heartbeat")
                {
                    healthy = true;
                }
                else if (eventName == "item")
                {
                    healthy = true;
                    long seq = 0;
                    try
                    {
                        using var json = JsonDocument.Parse(data.ToString().Trim());
                        if (json.RootElement.TryGetProperty("seq", out var seqElement))
                        {
                            seq = seqElement.GetInt64();
                        }
                    }
                    catch
                    {
                    }
                    AppLog.Info($"SSE 收到条目通知 seq={seq}");
                    _connected = true;
                    RequestSync();
                }
                eventName = "";
                data.Clear();
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line["data:".Length..].TrimStart());
            }
        }
        return (false, healthy);
    }

    private void RequestSync()
    {
        try
        {
            _syncWake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task SyncCoordinatorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _syncWake.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            try
            {
                await SyncIndexOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("请求超时，稍后重试");
                _connected = false;
            }
            catch (Exception ex)
            {
                AppLog.Info($"同步异常: {ex.Message}");
                _connected = false;
            }
        }
    }

    private async Task SyncIndexOnceAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_host))
        {
            SetStatus("未连接");
            return;
        }
        if (string.IsNullOrEmpty(_config.Token))
        {
            SetStatus($"待配对 {_host}");
            return;
        }

        List<HubItem> items;
        var indexStarted = Stopwatch.GetTimestamp();
        var cursor = _config.Cursor;
        try
        {
            items = await _hub.ItemsSinceAsync(_host, _config.Port, _config.Token, cursor, ct);
            AppLog.Info($"perf stage=index cursor={cursor} items={items.Count} ms={Stopwatch.GetElapsedTime(indexStarted).TotalMilliseconds:F0}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("连接中断");
            throw;
        }

        _lastSyncAt = DateTime.Now;
        _connected = true;
        SetStatus($"已连接 {_host}:{_config.Port}");
        ApplyIndexItems(items);
    }

    private void ApplyIndexItems(List<HubItem> items)
    {
        var nowMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var expired = 0;
        long expiredMinSeq = 0;
        long expiredMaxSeq = 0;
        long expiredNewestCapturedAt = 0;
        var echo = 0;
        var ordered = items.OrderBy(i => i.Seq).ToList();
        lock (_stateGate)
        {
            var seenSha = new HashSet<string>();
            var fresh = new List<ItemTrack>();
            foreach (var item in ordered)
            {
                if (item.Seq <= _config.Cursor) continue;
                // 同一 id 已在跟踪/排队/下载/终态：重拉索引只做去重，不重复入队；
                // 但活跃/已成功条目仍要占用本批 sha，防住游标被阻塞时后一个新 seq 的同图绕过重复判定
                if (_tracksBySeq.TryGetValue(item.Seq, out var existing) ||
                    _tracksById.TryGetValue(item.Id, out existing))
                {
                    if (existing.CountedForSha && item.Sha256.Length > 0) seenSha.Add(item.Sha256);
                    continue;
                }
                var track = new ItemTrack(item);
                _tracksBySeq[item.Seq] = track;
                _tracksById[item.Id] = track;
                if (item.Origin == "windows")
                {
                    track.State = TrackState.Terminal;
                    echo++;
                    continue;
                }
                if (_abandoned.ContainsKey(item.Id))
                {
                    track.State = TrackState.Terminal;
                    continue;
                }
                if (item.CapturedAt > 0 && nowMs - item.CapturedAt > CatchUpMaxAgeMs)
                {
                    track.State = TrackState.Terminal;
                    AppLog.Info($"perf stage=terminal id={item.Id} seq={item.Seq} reason=expired captured_age_ms={nowMs - item.CapturedAt}");
                    expired++;
                    if (expiredMinSeq == 0) expiredMinSeq = item.Seq;
                    expiredMaxSeq = item.Seq;
                    expiredNewestCapturedAt = Math.Max(expiredNewestCapturedAt, item.CapturedAt);
                    continue;
                }
                if (item.Sha256.Length > 0 && !seenSha.Add(item.Sha256))
                {
                    track.State = TrackState.Terminal;
                    AppLog.Info($"跳过同批重复 #{item.Seq} {item.Name}");
                    continue;
                }
                track.CountedForSha = item.Sha256.Length > 0;
                fresh.Add(track);
            }

            if (fresh.Count > MaxCatchUpPerBatch)
            {
                fresh.Sort((a, b) => b.Item.Seq.CompareTo(a.Item.Seq));
                for (var i = MaxCatchUpPerBatch; i < fresh.Count; i++)
                {
                    fresh[i].State = TrackState.Terminal;
                    AppLog.Info($"跳过积压旧图 #{fresh[i].Item.Seq} {fresh[i].Item.Name}（只补最新 {MaxCatchUpPerBatch} 张）");
                }
                fresh.RemoveRange(MaxCatchUpPerBatch, fresh.Count - MaxCatchUpPerBatch);
            }
            foreach (var track in fresh)
            {
                EnqueueTrackLocked(track);
            }
            if (expired > 0)
            {
                var newestAge = expiredNewestCapturedAt > 0
                    ? $"最新一张拍摄于 {(nowMs - expiredNewestCapturedAt) / 60000} 分钟前"
                    : "拍摄时间未知";
                AppLog.Info($"跳过过期条目 {expired} 张（#{expiredMinSeq}…#{expiredMaxSeq}，{newestAge}，超过 5 分钟补课时限）");
            }
            if (echo > 0)
            {
                AppLog.Info($"跳过回传条目 {echo} 张（PC 自己上传的）");
            }
            MaybeAdvanceCursorLocked();
        }
        SignalQueue();
    }

    private void EnqueueTrackLocked(ItemTrack track)
    {
        if (track.State == TrackState.Terminal || track.State == TrackState.InFlight) return;
        if (_queuedIds.Contains(track.Item.Id)) return;
        _downloadQueue[track.Item.Seq] = track;
        _queuedIds.Add(track.Item.Id);
        track.State = TrackState.Queued;
        // 队列严格有界：满了就跳过最旧的一条并进入终态，把位置让给更新的图
        while (_downloadQueue.Count > DownloadQueueCapacity)
        {
            var oldest = _downloadQueue.First();
            _downloadQueue.Remove(oldest.Key);
            _queuedIds.Remove(oldest.Value.Item.Id);
            if (oldest.Value.State != TrackState.Terminal)
            {
                oldest.Value.State = TrackState.Terminal;
                AppLog.Info($"下载队列已满，跳过旧图 #{oldest.Value.Item.Seq} {oldest.Value.Item.Name}");
            }
        }
    }

    private ItemTrack? DequeueTrackLocked()
    {
        if (_downloadQueue.Count == 0) return null;
        var newest = _downloadQueue.Last();
        _downloadQueue.Remove(newest.Key);
        _queuedIds.Remove(newest.Value.Item.Id);
        newest.Value.State = TrackState.InFlight;
        return newest.Value;
    }

    private void SignalQueue()
    {
        TaskCompletionSource previous;
        lock (_stateGate)
        {
            previous = _queueChanged;
            _queueChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult();
    }

    private async Task DownloadWorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ItemTrack? track;
            Task waitTask;
            lock (_stateGate)
            {
                track = DequeueTrackLocked();
                waitTask = track == null ? _queueChanged.Task : Task.CompletedTask;
            }
            if (track == null)
            {
                try
                {
                    await waitTask.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            try
            {
                await ProcessDownloadAsync(track, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Info($"下载线程异常: {ex.Message}");
            }
        }
    }

    private async Task ProcessDownloadAsync(ItemTrack track, CancellationToken ct)
    {
        var item = track.Item;
        string? protectedPath = null;
        try
        {
            var nowMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            AppLog.Info($"perf stage=discovered id={item.Id} seq={item.Seq} captured_age_ms={(item.CapturedAt > 0 ? nowMs - item.CapturedAt : -1)} bytes={item.Size}");
            var downloadStarted = Stopwatch.GetTimestamp();
            var (path, sha) = await EnsureFileAsync(item, ct);
            protectedPath = path;
            AppLog.Info($"perf stage=download_verify id={item.Id} seq={item.Seq} ms={Stopwatch.GetElapsedTime(downloadStarted).TotalMilliseconds:F0} bytes={new FileInfo(path).Length} sha_ok={item.Sha256.Length == 0 || sha == item.Sha256}");
            AppLog.Info($"拉取 #{item.Seq} {item.Name} ({item.Size} bytes) -> {path}");

            var entry = new HistoryEntry(item.Seq, item.Name, path, item.Mime, sha, item.CapturedAt);
            // 先落盘历史再解除文件保护：清理线程不会删掉还没记入历史的图
            ClipboardHistory.RecordMany(new[] { entry });
            UnprotectMedia(path);
            protectedPath = null;

            var primary = AddToBurstAndWrite(entry, item.Id);
            if (primary != null)
            {
                var count = BurstCount;
                if (count > 1)
                {
                    AppLog.Info($"本组 {count} 张已在剪贴板（图片槽 #{primary.Seq}，文件列表 {count} 个）");
                    ShowBalloon($"已复制 {count} 张，图片为最新 #{primary.Seq}");
                }
                else
                {
                    ShowBalloon($"已复制: {primary.Name}");
                }
            }

            lock (_stateGate)
            {
                if (_tracksById.TryGetValue(item.Id, out var current) &&
                    ReferenceEquals(current, track) && current.State == TrackState.InFlight)
                {
                    current.State = TrackState.Terminal;
                    MaybeAdvanceCursorLocked();
                }
            }
            PruneMedia();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            MarkAbandoned(track, $"跳过失效条目 #{item.Seq} {item.Name}（手机上已无法读取源图）");
        }
        catch (InvalidDataException ex)
        {
            MarkAbandoned(track, $"跳过损坏条目 #{item.Seq} {item.Name}: {ex.Message}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                if (_tracksById.TryGetValue(item.Id, out var current) &&
                    ReferenceEquals(current, track) && current.State == TrackState.InFlight)
                {
                    var tries = current.Attempts + 1;
                    current.Attempts = tries;
                    if (tries >= PendingMaxAttempts)
                    {
                        _abandoned.TryAdd(item.Id, 0);
                        current.State = TrackState.Terminal;
                        AppLog.Info($"放弃 #{item.Seq} {item.Name}（连续失败 {tries} 次）: {ex.Message}");
                        MaybeAdvanceCursorLocked();
                    }
                    else
                    {
                        current.State = TrackState.RetryPending;
                        AppLog.Info($"暂存待重试 #{item.Seq} {item.Name}（第 {tries} 次失败）: {ex.Message}");
                        ScheduleRetry(current);
                    }
                }
            }
        }
        finally
        {
            if (protectedPath != null) UnprotectMedia(protectedPath);
        }
    }

    private void ScheduleRetry(ItemTrack track)
    {
        var id = track.Item.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RetryDelayMs, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            var signal = false;
            var reschedule = false;
            lock (_stateGate)
            {
                if (!_tracksById.TryGetValue(id, out var current) ||
                    !ReferenceEquals(current, track) ||
                    current.State != TrackState.RetryPending) return;
                // 重试项也让位于更高优先级的新图，但队列有空位时必须回来，避免永久饿死
                if (_downloadQueue.Count < DownloadQueueCapacity)
                {
                    EnqueueTrackLocked(current);
                    signal = true;
                }
                else
                {
                    reschedule = true;
                }
            }
            if (signal) SignalQueue();
            else if (reschedule) ScheduleRetry(track);
        });
    }

    private void MarkAbandoned(ItemTrack track, string message)
    {
        var id = track.Item.Id;
        _abandoned.TryAdd(id, 0);
        AppLog.Info(message);
        lock (_stateGate)
        {
            if (_tracksById.TryGetValue(id, out var current) &&
                ReferenceEquals(current, track) && current.State == TrackState.InFlight)
            {
                current.State = TrackState.Terminal;
                MaybeAdvanceCursorLocked();
            }
        }
    }

    /// <summary>
    /// 只推进已经连续到达终态的前缀；前缀之后还有排队/下载/待重试项时停在它们之前，
    /// 这样失败项仍保留在持久化游标之后，重启或重试时能重新从索引取得。
    /// 必须在 _stateGate 内调用。
    /// </summary>
    private void MaybeAdvanceCursorLocked()
    {
        var next = _config.Cursor;
        foreach (var pair in _tracksBySeq)
        {
            if (pair.Key <= _config.Cursor) continue;
            if (pair.Value.State != TrackState.Terminal) break;
            next = pair.Key;
        }
        if (next <= _config.Cursor) return;
        AdvanceCursor(next);
        if (_config.Cursor < next) return; // 落盘失败：保留跟踪项，下一轮继续尝试推进
        var done = _tracksBySeq
            .Where(p => p.Key <= _config.Cursor && p.Value.State == TrackState.Terminal)
            .Select(p => p.Key)
            .ToList();
        foreach (var seq in done)
        {
            if (!_tracksBySeq.TryGetValue(seq, out var track)) continue;
            _tracksBySeq.Remove(seq);
            if (_tracksById.TryGetValue(track.Item.Id, out var byId) && ReferenceEquals(byId, track))
            {
                _tracksById.Remove(track.Item.Id);
            }
        }
    }

    /// <summary>游标只向前推进，并先持久化；写入失败时回退内存值。</summary>
    private void AdvanceCursor(long seq)
    {
        if (seq <= _config.Cursor) return;
        var previous = _config.Cursor;
        _config.Cursor = seq;
        if (!_config.Save()) _config.Cursor = previous;
    }

    private void UnprotectMedia(string path)
    {
        var full = Path.GetFullPath(path);
        lock (_mediaGate) _protectedMedia.Remove(full);
    }

    /// <summary>
    /// 媒体目录只服务历史里的 10 张；其余下载副本清掉，别让缓存无限长。
    /// 与并行下载/历史写入共用 _mediaGate：正在落盘或刚落盘尚未进历史的文件受保护。
    /// </summary>
    private void PruneMedia()
    {
        try
        {
            if (!Directory.Exists(AppLog.MediaRoot)) return;
            var removed = 0;
            long freed = 0;
            lock (_mediaGate)
            {
                // 在锁内取历史快照与保护集，避免「刚落盘并已解除保护但快照还没看到」的竞态
                var keep = new HashSet<string>(
                    ClipboardHistory.All().Select(e => Path.GetFullPath(e.Path)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var protectedPath in _protectedMedia) keep.Add(protectedPath);
                foreach (var file in Directory.EnumerateFiles(AppLog.MediaRoot, "*", SearchOption.AllDirectories))
                {
                    var full = Path.GetFullPath(file);
                    if (keep.Contains(full)) continue;
                    try
                    {
                        var length = new FileInfo(file).Length;
                        File.Delete(file);
                        removed++;
                        freed += length;
                    }
                    catch
                    {
                    }
                }
                foreach (var dir in Directory.EnumerateDirectories(AppLog.MediaRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var fullDir = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
                        if (_protectedMedia.Any(p => p.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))) continue;
                        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                    }
                    catch
                    {
                    }
                }
            }
            if (removed > 0)
            {
                AppLog.Info($"清理媒体缓存 {removed} 个文件，释放 {freed / (1024 * 1024)} MB");
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"清理媒体缓存失败: {ex.Message}");
        }
    }

    private async Task<(string Path, string Sha)> EnsureFileAsync(HubItem item, CancellationToken ct)
    {
        var stamp = item.CapturedAt > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(item.CapturedAt).LocalDateTime
            : DateTime.Now;
        var directory = Path.Combine(AppLog.MediaRoot, stamp.ToString("yyyyMM"));

        var key = item.Sha256.Length > 0 ? item.Sha256 : item.Id;
        var cached = Path.Combine(directory, key + ExtensionFor(item));
        // 并行下载时同一批的临时文件必须各用各的，避免互相覆盖
        var tmp = Path.Combine(directory, $"{key}.{item.Id}.download.tmp");
        var fullCached = Path.GetFullPath(cached);
        var fullTmp = Path.GetFullPath(tmp);
        var protectedPaths = new List<string>();
        var keepPath = "";
        try
        {
            // 目录创建与登记保护在同一把锁下，避免清理线程删掉空的月目录或刚下的临时文件
            lock (_mediaGate)
            {
                Directory.CreateDirectory(directory);
                _protectedMedia.Add(fullCached);
                protectedPaths.Add(fullCached);
            }
            if (File.Exists(cached))
            {
                if (ImageIntegrity.LooksComplete(cached, item.Mime, item.Name))
                {
                    keepPath = fullCached;
                    return (cached, item.Sha256);
                }
                AppLog.Info($"缓存文件不完整，重新下载: {Path.GetFileName(cached)}");
                try
                {
                    File.Delete(cached);
                }
                catch
                {
                }
            }

            lock (_mediaGate)
            {
                _protectedMedia.Add(fullTmp);
                protectedPaths.Add(fullTmp);
            }

            // 手机侧 Content-Length 现在取真实文件长度；如果仍拿到半截内容，重试后再决定
            var actual = "";
            var hashOk = false;
            var complete = false;
            var attempt = 0;
            for (; attempt < 3; attempt++)
            {
                actual = await _hub.DownloadToFileAsync(_host, _config.Port, _config.Token, item.Id, tmp, ct);
                hashOk = item.Sha256.Length == 0 || actual == item.Sha256;
                complete = ImageIntegrity.LooksComplete(tmp, item.Mime, item.Name);
                if (hashOk && complete) break;
                AppLog.Info($"下载校验未通过 #{item.Seq} {item.Name}（第 {attempt + 1} 次）: " +
                    $"{(complete ? "" : "内容不完整")}" +
                    $"{(hashOk ? "" : $" 哈希不一致 {actual[..12]}…")}");
                if (attempt < 2) await Task.Delay(500, ct);
            }

            if (!complete)
            {
                var length = File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
                try
                {
                    File.Delete(tmp);
                }
                catch
                {
                }
                throw new InvalidDataException($"重试后内容仍不完整（{length} bytes）");
            }
            if (!hashOk)
            {
                AppLog.Info($"手机索引哈希与内容不一致，按实际内容保存 #{item.Seq} {item.Name}（索引可能是拍照写入中的旧值）");
            }

            var file = Path.Combine(directory, actual + ExtensionFor(item));
            var fullFile = Path.GetFullPath(file);
            lock (_mediaGate)
            {
                _protectedMedia.Add(fullFile);
                protectedPaths.Add(fullFile);
                File.Move(tmp, file, true);
            }
            keepPath = fullFile;
            return (file, actual);
        }
        finally
        {
            lock (_mediaGate)
            {
                foreach (var path in protectedPaths)
                {
                    if (!string.Equals(path, keepPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _protectedMedia.Remove(path);
                    }
                }
            }
        }
    }

    private static string ExtensionFor(HubItem item)
    {
        var extension = Path.GetExtension(item.Name);
        if (!string.IsNullOrEmpty(extension)) return extension.ToLowerInvariant();
        return item.Mime switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/heic" => ".heic",
            "image/heif" => ".heif",
            "image/gif" => ".gif",
            _ => ".jpg"
        };
    }

    private async Task<string?> DiscoverAsync(CancellationToken ct)
    {
        // 并行探测：候选里有不通的网关时不用一个个等超时
        var candidates = Discovery.Candidates(_config.Host).ToList();
        var probes = candidates.Select(async candidate =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Tailscale 走中继时首包可能要一两秒，1.5s 容易把在线节点判成离线
            timeout.CancelAfter(TimeSpan.FromMilliseconds(2500));
            var (health, error) = await _hub.ProbeAsync(candidate, _config.Port, timeout.Token);
            return (candidate, health, error);
        }).ToList();
        var results = await Task.WhenAll(probes);

        foreach (var (candidate, health, _) in results)
        {
            if (health == null) continue;
            _host = candidate;
            _connected = true;
            _lastProbeNote = "";
            if (_config.Host != candidate)
            {
                _config.Host = candidate;
                _config.Save();
            }
            AppLog.Info($"发现 hub: {candidate}:{_config.Port} ({health.Device})");
            return candidate;
        }

        // 探测失败每 30 秒记一次，方便对着日志排查「未连接」
        var failures = results
            .Where(r => r.health == null)
            .Select(r => $"{r.candidate}: {r.error}")
            .ToList();
        var note = string.Join("；", failures);
        if (failures.Count > 0 && (note != _lastProbeNote || DateTime.Now - _lastProbeLogAt > TimeSpan.FromSeconds(30)))
        {
            _lastProbeNote = note;
            _lastProbeLogAt = DateTime.Now;
            AppLog.Info($"未发现 hub，候选 {failures.Count} 个：{note}");
        }
        return null;
    }

    internal void PromptPair()
    {
        using var dialog = new PairDialog();
        if (dialog.ShowDialog() == DialogResult.OK && dialog.Code.Length > 0)
        {
            _ = PairFromDialogAsync(dialog.Code);
        }
    }

    private async Task PairFromDialogAsync(string code)
    {
        try
        {
            if (!_connected && await DiscoverAsync(_cts.Token) == null)
            {
                SetStatus("未连接，无法配对");
                return;
            }
            await PerformPairAsync(code, _cts.Token);
        }
        catch (Exception ex)
        {
            AppLog.Info($"配对异常: {ex.Message}");
        }
    }

    private async Task PerformPairAsync(string code, CancellationToken ct)
    {
        var token = await _hub.PairAsync(_host, _config.Port, code, ct);
        if (token == null)
        {
            AppLog.Info("配对失败：配对码不正确");
            SetStatus("配对失败");
            return;
        }
        _config.Token = token;
        _config.Save();
        AppLog.Info("配对成功");
        SetStatus("已配对");
    }

    internal void ManualSync()
    {
        // 手动请求只唤醒唯一的同步协调器，避免并行 processor 争用游标和历史。
        RequestSync();
    }

    private void SetStatus(string text)
    {
        _ui.Post(_ =>
        {
            _statusText = text;
            _statusItem.Text = text;
            var shortText = text.Length > 52 ? text[..52] : text;
            _tray.Text = $"Snap2Board · {shortText}";
        }, null);
    }

    /// <summary>
    /// 把新图并入当前连拍组，再用整组文件刷新剪贴板：
    /// 图片槽永远是组内 seq 最大（最新）的一张，文件列表带上整组页面。
    /// 返回实际写入的组内最新一张；旧补课图不会覆盖更新的剪贴板。
    /// </summary>
    private BurstEntry? AddToBurstAndWrite(HistoryEntry entry, string correlationId)
    {
        var captured = entry.CapturedAt > 0
            ? entry.CapturedAt
            : DateTimeOffset.Now.ToUnixTimeMilliseconds();
        BurstEntry primary;
        string[] paths;
        lock (_burstGate)
        {
            var newestCaptured = _burst.Count > 0 ? _burst.Max(e => e.CapturedAt) : 0;
            if (_burst.Count > 0)
            {
                if (captured > newestCaptured + BurstWindowMs)
                {
                    // 隔得够久，开始新的一组
                    _burst.Clear();
                }
                else if (captured < newestCaptured - BurstWindowMs)
                {
                    // 断线补课追上来的旧图，不并入正在用的这组，也不覆盖剪贴板
                    if (entry.Seq <= _lastWrittenSeq) return null;
                    _burst.Clear();
                }
            }

            if (_burst.All(e => e.Path != entry.Path))
            {
                _burst.Add(new BurstEntry(entry.Seq, entry.Path, entry.Mime, entry.Name, captured));
            }
            if (_burst.Count > 20) _burst.RemoveRange(0, _burst.Count - 20);

            primary = _burst.MaxBy(e => e.Seq)!;
            if (primary.Seq < _lastWrittenSeq) return null;
            _lastWrittenSeq = primary.Seq;
            paths = _burst
                .OrderBy(e => e.CapturedAt)
                .Select(e => e.Path)
                .Where(File.Exists)
                .ToArray();
            // 在组锁内按序投递剪贴板写入，避免并行下载时较小 seq 的旧快照晚到覆盖新图
            ClipboardWriter.Write(paths, primary.Path, primary.Mime, correlationId);
        }

        AppLog.Info($"剪贴板写入 #{primary.Seq} {primary.Name}（本组 {paths.Length} 张）");
        return primary;
    }

    private int BurstCount
    {
        get
        {
            lock (_burstGate) return _burst.Count;
        }
    }

    private void ShowBalloon(string text)
    {
        // 系统托盘气泡最短也会停 5 秒左右，改用自绘轻提示，约 500ms 自动消失
        Toast.Show(text);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Info($"打开文件夹失败: {ex.Message}");
        }
    }

    private static void OpenFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Info($"打开日志失败: {ex.Message}");
        }
    }

    private void ExitApp()
    {
        _cts.Cancel();
        _watcher.Dispose();
        ClipboardWriter.FlushOnExit();
        if (_panel != null)
        {
            _panel.AllowClose();
            _panel.StopTimer();
            _panel.Close();
            _panel.Dispose();
        }
        _tray.Visible = false;
        _tray.Dispose();
        Toast.CloseAll();
        ExitThread();
    }
}
