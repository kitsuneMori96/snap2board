using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace Snap2Board;

internal sealed class TrayApp : ApplicationContext
{
    private const long CatchUpMaxAgeMs = 5 * 60 * 1000;
    // 手机热点带宽有限，2 路并行足够把「新图先到」的好处落到实处，又不至于互相抢带宽
    private const int MaxParallelDownloads = 2;
    // 历史本身只留 10 条，一次补课再往下拉也会被裁掉
    private const int MaxCatchUpPerBatch = 10;
    // 单条失败最多跨轮重试几次；到点放弃，绝不长期占着队列
    private const int PendingMaxAttempts = 3;

    // 连拍组：拍摄时间相差 30 秒内的图视为同一组题目，一起放进剪贴板文件列表
    private const long BurstWindowMs = 30 * 1000;

    private sealed record PendingDownload(HubItem Item, int Attempts);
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
    // 跨轮重试的坏图（按 id 去重），只由轮询线程读写
    private readonly Dictionary<string, PendingDownload> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _abandoned = new();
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
            // 先清理再轮询，避免清理和下载临时文件撞车
            PruneMedia();
            await PollLoopAsync(_cts.Token);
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

    private async Task PollLoopAsync(CancellationToken ct)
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
                try
                {
                    await Task.Delay(1000, ct);
                }
                catch
                {
                    return;
                }
            }
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SyncOnceAsync(ct);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) break;
                // HttpClient 自身超时也走这里；手机 hub 假死时不能顺手把轮询线程也结束掉
                AppLog.Info("请求超时，稍后重试");
                _connected = false;
            }
            catch (Exception ex)
            {
                AppLog.Info($"同步异常: {ex.Message}");
                _connected = false;
            }

            try
            {
                await Task.Delay(2000, ct);
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }

        if (!ct.IsCancellationRequested)
        {
            AppLog.Info("轮询线程意外退出，5 秒后重启");
            try
            {
                await Task.Delay(5000, ct);
            }
            catch
            {
                return;
            }
            _ = Task.Run(() => PollLoopAsync(ct));
        }
    }

    private async Task SyncOnceAsync(CancellationToken ct)
    {
        if (!_connected)
        {
            var host = await DiscoverAsync(ct);
            if (host == null)
            {
                SetStatus("未连接");
                return;
            }
        }

        if (string.IsNullOrEmpty(_config.Token))
        {
            SetStatus($"待配对 {_host}");
            return;
        }

        List<HubItem> items;
        var indexStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            items = await _hub.ItemsSinceAsync(_host, _config.Port, _config.Token, _config.Cursor, ct);
            AppLog.Info($"perf stage=index cursor={_config.Cursor} items={items.Count} ms={System.Diagnostics.Stopwatch.GetElapsedTime(indexStarted).TotalMilliseconds:F0}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _connected = false;
            SetStatus("连接中断");
            throw;
        }

        _lastSyncAt = DateTime.Now;

        // ① 分类：旧图/回声/重复全在内存里判定，下载前就丢掉。
        //    这样任何一张慢图都挡不住排在它后面的新图。
        var nowMs = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var seenThisBatch = new HashSet<string>();
        var fresh = new List<HubItem>();
        long batchMaxSeq = 0;
        var expired = 0;
        long expiredMinSeq = 0;
        long expiredMaxSeq = 0;
        long expiredNewestCapturedAt = 0;
        var echo = 0;
        foreach (var item in items)
        {
            batchMaxSeq = Math.Max(batchMaxSeq, item.Seq);
            if (item.Origin == "windows")
            {
                echo++;
                continue;
            }
            if (_abandoned.ContainsKey(item.Id)) continue;
            // 断线补课时不再追太久以前拍的图，只补 5 分钟内的
            if (item.CapturedAt > 0 && nowMs - item.CapturedAt > CatchUpMaxAgeMs)
            {
                AppLog.Info($"perf stage=terminal id={item.Id} seq={item.Seq} reason=expired captured_age_ms={nowMs - item.CapturedAt}");
                expired++;
                if (expiredMinSeq == 0) expiredMinSeq = item.Seq;
                expiredMaxSeq = item.Seq;
                expiredNewestCapturedAt = Math.Max(expiredNewestCapturedAt, item.CapturedAt);
                continue;
            }
            if (item.Sha256.Length > 0 && !seenThisBatch.Add(item.Sha256))
            {
                AppLog.Info($"跳过同批重复 #{item.Seq} {item.Name}");
                continue;
            }
            fresh.Add(item);
        }

        // ② 积压很多时只补最新几张：历史只留 10 条，再旧的下下来也会被裁掉
        if (fresh.Count > MaxCatchUpPerBatch)
        {
            fresh.Sort((a, b) => b.Seq.CompareTo(a.Seq));
            for (var i = MaxCatchUpPerBatch; i < fresh.Count; i++)
            {
                AppLog.Info($"跳过积压旧图 #{fresh[i].Seq} {fresh[i].Name}（只补最新 {MaxCatchUpPerBatch} 张）");
            }
            fresh.RemoveRange(MaxCatchUpPerBatch, fresh.Count - MaxCatchUpPerBatch);
        }

        // ③ 上轮没成功的条目并入队列；它们不占游标，也不会挡新图
        var pendingBefore = new Dictionary<string, PendingDownload>(_pending);
        var ids = new HashSet<string>(fresh.Select(i => i.Id));
        foreach (var pending in pendingBefore.Values)
        {
            if (!ids.Add(pending.Item.Id)) continue;
            if (pending.Item.Sha256.Length > 0 && !seenThisBatch.Add(pending.Item.Sha256)) continue;
            fresh.Add(pending.Item);
        }

        // 汇总日志：一张一行会在断线补课时刷出上百行，反而看不出问题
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

        // 本批全是过期/回声/重复时立刻推进游标并落盘。
        // 否则下一轮会原样拿到同一批，日志里就成了「反复跳过过期条目」的死循环。
        if (fresh.Count == 0)
        {
            AdvanceCursor(batchMaxSeq);
        }

        // ④ 从最新的一张开始拉：新截图/新照片第一时间进剪贴板，旧图随后补齐
        fresh.Sort((a, b) => b.Seq.CompareTo(a.Seq));

        var nextPending = new Dictionary<string, PendingDownload>();
        var results = new List<HistoryEntry>();
        var pulled = 0;
        var writtenSeq = 0L;
        var writtenName = "";
        var writtenCount = 0;
        long failedSeq = 0;
        var stateGate = new object();

        await Parallel.ForEachAsync(
            fresh,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxParallelDownloads,
                CancellationToken = ct
            },
            async (item, token) =>
            {
                var attempts = pendingBefore.TryGetValue(item.Id, out var prev) ? prev.Attempts : 0;
                try
                {
                    var downloadStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    AppLog.Info($"perf stage=discovered id={item.Id} seq={item.Seq} captured_age_ms={(item.CapturedAt > 0 ? nowMs - item.CapturedAt : -1)} bytes={item.Size}");
                    var (path, sha) = await EnsureFileAsync(item, token);
                    AppLog.Info($"perf stage=download_verify id={item.Id} seq={item.Seq} ms={System.Diagnostics.Stopwatch.GetElapsedTime(downloadStarted).TotalMilliseconds:F0} bytes={new FileInfo(path).Length} sha_ok={item.Sha256.Length == 0 || sha == item.Sha256}");
                    AppLog.Info($"拉取 #{item.Seq} {item.Name} ({item.Size} bytes) -> {path}");

                    var entry = new HistoryEntry(
                        item.Seq, item.Name, path, item.Mime, sha, item.CapturedAt);
                    lock (stateGate)
                    {
                        pulled++;
                        // 一定要进 results：历史没记录的话，下面 PruneMedia 会把它当缓存删掉，
                        // 剪贴板延迟渲染时文件已不存在，粘出来就是空图。
                        results.Add(entry);
                    }
                    // 并入当前连拍组：图片槽保持最新一张，文件列表带上整组页面
                    var primary = AddToBurstAndWrite(entry, item.Id);
                    if (primary != null)
                    {
                        lock (stateGate)
                        {
                            writtenSeq = primary.Seq;
                            writtenName = primary.Name;
                            writtenCount = BurstCount;
                        }
                    }
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    _abandoned.TryAdd(item.Id, 0);
                    // 源文件在手机上已不可读：跳过，不挡后面的图
                    AppLog.Info($"跳过失效条目 #{item.Seq} {item.Name}（手机上已无法读取源图）");
                }
                catch (InvalidDataException ex)
                {
                    _abandoned.TryAdd(item.Id, 0);
                    // 手机上索引的还是拍摄中途的半截文件：不能落盘，也不能卡住后面的图
                    AppLog.Info($"跳过损坏条目 #{item.Seq} {item.Name}: {ex.Message}");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var tries = attempts + 1;
                    lock (stateGate)
                    {
                        if (tries >= PendingMaxAttempts)
                        {
                            _abandoned.TryAdd(item.Id, 0);
                            AppLog.Info($"放弃 #{item.Seq} {item.Name}（连续失败 {tries} 次）: {ex.Message}");
                        }
                        else
                        {
                            nextPending[item.Id] = new PendingDownload(item, tries);
                            failedSeq = failedSeq == 0 ? item.Seq : Math.Min(failedSeq, item.Seq);
                            AppLog.Info($"暂存待重试 #{item.Seq} {item.Name}（第 {tries} 次失败）: {ex.Message}");
                        }
                    }
                }
            });

        // 批量写入后按 seq 重排：并行完成顺序不影响「最近 10 张」的时间顺序
        ClipboardHistory.RecordMany(results);

        _pending.Clear();
        foreach (var (key, value) in nextPending) _pending[key] = value;

        if (writtenSeq > 0)
        {
            if (writtenCount > 1)
            {
                AppLog.Info($"本组 {writtenCount} 张已在剪贴板（图片槽 #{writtenSeq}，文件列表 {writtenCount} 个）");
                ShowBalloon($"已复制 {writtenCount} 张，图片为最新 #{writtenSeq}");
            }
            else
            {
                ShowBalloon($"已复制: {writtenName}");
            }
        }
        else if (expired > 0)
        {
            AppLog.Info($"补课跳过 {expired} 张超过 5 分钟的旧图");
        }

        if (pulled > 0) PruneMedia();

        // 游标只越过连续完成的前缀；失败项仍可在重启后从手机索引重新取回。
        AdvanceCursor(failedSeq > 0 ? failedSeq - 1 : batchMaxSeq);

        SetStatus($"已连接 {_host}:{_config.Port}");
    }

    /// <summary>游标只向前推进，每批最多落盘一次。</summary>
    private void AdvanceCursor(long seq)
    {
        if (seq <= _config.Cursor) return;
        var previous = _config.Cursor;
        _config.Cursor = seq;
        if (!_config.Save()) _config.Cursor = previous;
    }

    /// <summary>媒体目录只服务历史里的 10 张；其余下载副本清掉，别让缓存无限长。</summary>
    private static void PruneMedia()
    {
        try
        {
            if (!Directory.Exists(AppLog.MediaRoot)) return;
            var keep = new HashSet<string>(
                ClipboardHistory.All().Select(e => Path.GetFullPath(e.Path)),
                StringComparer.OrdinalIgnoreCase);
            var removed = 0;
            long freed = 0;
            foreach (var file in Directory.EnumerateFiles(AppLog.MediaRoot, "*", SearchOption.AllDirectories))
            {
                if (keep.Contains(Path.GetFullPath(file))) continue;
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
            if (removed > 0)
            {
                AppLog.Info($"清理媒体缓存 {removed} 个文件，释放 {freed / (1024 * 1024)} MB");
            }
            foreach (var dir in Directory.EnumerateDirectories(AppLog.MediaRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                catch
                {
                }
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
        Directory.CreateDirectory(directory);

        var key = item.Sha256.Length > 0 ? item.Sha256 : item.Id;
        var cached = Path.Combine(directory, key + ExtensionFor(item));
        if (File.Exists(cached))
        {
            if (ImageIntegrity.LooksComplete(cached, item.Mime, item.Name))
            {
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

        // 手机侧 Content-Length 现在取真实文件长度；如果仍拿到半截内容，重试后再决定
        // 并行下载时同一批的临时文件必须各用各的，避免互相覆盖
        var tmp = Path.Combine(directory, $"{key}.{item.Id}.download.tmp");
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
        File.Move(tmp, file, true);
        return (file, actual);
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
        _ = Task.Run(async () =>
        {
            try
            {
                await SyncOnceAsync(_cts.Token);
            }
            catch (Exception ex)
            {
                AppLog.Info($"手动同步失败: {ex.Message}");
            }
        });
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
        }

        ClipboardWriter.Write(paths, primary.Path, primary.Mime, correlationId);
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
