using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Snap2Board;

/// <summary>
/// 延迟渲染剪贴板：接收图片时只登记「文件路径 + 格式」，不碰像素；
/// 真正粘贴时由系统发 WM_RENDERFORMAT，再按需生成 DIB/PNG。
/// </summary>
internal static class ClipboardWriter
{
    private const int CF_DIB = 8;
    private const int CF_HDROP = 15;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int WM_RENDERFORMAT = 0x0305;
    private const int WM_RENDERALLFORMATS = 0x0306;
    private const int WM_DESTROYCLIPBOARD = 0x0307;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(int format, IntPtr data);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr mem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr mem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr mem);

    private static readonly int PngFormat = (int)RegisterClipboardFormat("PNG");
    private static readonly int FileNameWFormat = (int)RegisterClipboardFormat("FileNameW");
    private static readonly int FileNameFormat = (int)RegisterClipboardFormat("FileName");

    private static OwnerWindow? _owner;
    private static int _uiThread;
    private static System.Windows.Forms.Timer? _trimTimer;
    private static (string Path, string Mime)? _pending;
    private static volatile uint _lastSequence;
    // EmptyClipboard 会同步回调 WM_DESTROYCLIPBOARD，重新登记期间不能被它把新任务清掉
    private static bool _writing;

    /// <summary>最近一次自己写入剪贴板后的序号；监听端先比它，命中就不用再解码整图。</summary>
    public static uint LastSequence => _lastSequence;

    /// <summary>在 UI 线程（STA + 消息循环）调用一次；Write/Flush 会自动补调用。</summary>
    public static void Init()
    {
        if (_owner != null) return;
        _owner = new OwnerWindow();
        _ = _owner.Handle; // 在 UI 线程上建出窗口，跨线程才能 BeginInvoke
        _uiThread = Environment.CurrentManagedThreadId;
        _trimTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer!.Stop();
            TrimWorkingSet();
        };
    }

    public static void Write(string path, string mime) => Write(new[] { path }, path, mime);

    /// <summary>
    /// 图片槽只放 primary（最新一张，兼容所有 AI 站）；
    /// CF_HDROP 放整组文件，支持多文件粘贴的应用可一次带上多页题目。
    /// </summary>
    public static void Write(IReadOnlyList<string> dropPaths, string primaryPath, string primaryMime, string correlationId = "")
    {
        Init();
        var paths = dropPaths.ToArray();
        if (Environment.CurrentManagedThreadId == _uiThread)
        {
            Apply(paths, primaryPath, primaryMime, correlationId);
            return;
        }
        try
        {
            _owner!.BeginInvoke(new Action(() => Apply(paths, primaryPath, primaryMime, correlationId)));
        }
        catch (Exception ex)
        {
            AppLog.Info($"剪贴板登记投递失败: {ex.Message}");
        }
    }

    /// <summary>退出前把延迟内容渲染成真实数据，剪贴板在进程退出后仍可粘贴。</summary>
    public static void FlushOnExit()
    {
        Init();
        var job = _pending;
        if (job == null) return;
        if (GetClipboardSequenceNumber() != _lastSequence) return;
        if (!OpenClipboardWithRetry(3)) return;
        try
        {
            if (job.Value.Mime.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            {
                var png = BuildBytes(job.Value.Path);
                if (png != IntPtr.Zero) SetOwned(PngFormat, png);
            }
            var dib = BuildDib(job.Value.Path);
            if (dib != IntPtr.Zero) SetOwned(CF_DIB, dib);
        }
        catch (Exception ex)
        {
            AppLog.Info($"退出前固化剪贴板失败: {ex.Message}");
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static void Apply(IReadOnlyList<string> dropPaths, string primaryPath, string primaryMime, string correlationId)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var drop = BuildDrop(dropPaths);
        var fileNameW = BuildText(primaryPath, unicode: true);
        var fileName = BuildText(primaryPath, unicode: false);

        if (!OpenClipboardWithRetry(10))
        {
            AppLog.Info("剪贴板被占用，放弃登记");
            Free(drop);
            Free(fileNameW);
            Free(fileName);
            return;
        }

        _writing = true;
        try
        {
            // 必须先 EmptyClipboard 再登记 _pending：清空时系统会同步回调 WM_DESTROYCLIPBOARD，
            // 若先赋值就会被清成 null，延迟渲染拿不到路径，粘贴出来是空图。
            EmptyClipboard();
            _pending = (primaryPath, primaryMime);
            if (!SetOwned(CF_HDROP, drop)) AppLog.Info("剪贴板登记 FileDrop 失败");
            SetOwned(FileNameWFormat, fileNameW);
            SetOwned(FileNameFormat, fileName);
            if (!SetDelayed(CF_DIB)) AppLog.Info("剪贴板登记 DIB 延迟渲染失败");
            if (primaryMime.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            {
                SetDelayed(PngFormat);
            }
        }
        finally
        {
            _writing = false;
            CloseClipboard();
        }

        _lastSequence = GetClipboardSequenceNumber();
        AppLog.Info($"perf stage=clipboard_register id={correlationId} files={dropPaths.Count} ms={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
        AppLog.Info($"剪贴板已登记: {Path.GetFileName(primaryPath)}（延迟渲染，文件 {dropPaths.Count} 个）");
    }

    private static bool OpenClipboardWithRetry(int attempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (OpenClipboard(_owner!.Handle)) return true;
            Thread.Sleep(60);
        }
        return false;
    }

    private static bool SetOwned(int format, IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        if (SetClipboardData(format, handle) != IntPtr.Zero) return true;
        GlobalFree(handle);
        return false;
    }

    // hMem 传 NULL 表示延迟渲染：系统会在需要粘贴时再向我们要数据
    private static bool SetDelayed(int format)
    {
        Marshal.SetLastPInvokeError(0);
        var result = SetClipboardData(format, IntPtr.Zero);
        return result != IntPtr.Zero || Marshal.GetLastPInvokeError() == 0;
    }

    private static void Render(int format)
    {
        var job = _pending;
        if (job is not { } pending || !File.Exists(pending.Path)) return;
        try
        {
            if (format == CF_DIB)
            {
                var dib = BuildDib(pending.Path);
                if (dib != IntPtr.Zero && SetClipboardData(CF_DIB, dib) == IntPtr.Zero)
                {
                    GlobalFree(dib);
                }
                // 4K 解码 + DIB 都是大块内存，渲染完尽快还给系统
                _trimTimer?.Stop();
                _trimTimer?.Start();
            }
            else if (format == PngFormat && pending.Mime.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            {
                var png = BuildBytes(pending.Path);
                if (png != IntPtr.Zero && SetClipboardData(PngFormat, png) == IntPtr.Zero)
                {
                    GlobalFree(png);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"剪贴板渲染失败: {ex.Message}");
        }
    }

    private static void TrimWorkingSet()
    {
        MemoryCleanup.Trim();
    }

    // DROPFILES + 多个 UTF-16 路径（每个 \0 结尾，列表末尾再补一个 \0）
    private static IntPtr BuildDrop(IReadOnlyList<string> paths)
    {
        var files = paths
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0) return IntPtr.Zero;
        var text = Encoding.Unicode.GetBytes(string.Join("\0", files) + "\0\0");
        var size = 20 + text.Length;
        var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)size);
        if (handle == IntPtr.Zero) return IntPtr.Zero;
        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            return IntPtr.Zero;
        }
        try
        {
            Marshal.WriteInt32(target, 0, 20);   // pFiles
            Marshal.WriteInt32(target, 4, 0);    // pt.x
            Marshal.WriteInt32(target, 8, 0);    // pt.y
            Marshal.WriteInt32(target, 12, 0);   // fNC
            Marshal.WriteInt32(target, 16, 1);   // fWide
            Marshal.Copy(text, 0, target + 20, text.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }
        return handle;
    }

    private static IntPtr BuildText(string path, bool unicode)
    {
        var full = Path.GetFullPath(path);
        if (unicode)
        {
            return Alloc(Encoding.Unicode.GetBytes(full + "\0"));
        }
        return Alloc(Encoding.Default.GetBytes(full + "\0"));
    }

    private static IntPtr BuildBytes(string path)
    {
        try
        {
            return Alloc(File.ReadAllBytes(path));
        }
        catch (Exception ex)
        {
            AppLog.Info($"剪贴板读取 PNG 失败: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    private static IntPtr Alloc(byte[] bytes)
    {
        if (bytes.Length == 0) return IntPtr.Zero;
        var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
        if (handle == IntPtr.Zero) return IntPtr.Zero;
        var target = GlobalLock(handle);
        if (target == IntPtr.Zero)
        {
            GlobalFree(handle);
            return IntPtr.Zero;
        }
        Marshal.Copy(bytes, 0, target, bytes.Length);
        GlobalUnlock(handle);
        return handle;
    }

    private static void Free(IntPtr handle)
    {
        if (handle != IntPtr.Zero) GlobalFree(handle);
    }

    /**
     * 按原分辨率生成 CF_DIB。24bpp 源直接逐行倒序拷贝，32bpp 保留 BGRA；
     * 索引色等少见格式先转 24bpp 白底。
     */
    private static IntPtr BuildDib(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var image = Image.FromStream(stream);
        var width = image.Width;
        var height = image.Height;
        Bitmap source;
        Bitmap? converted = null;
        if (image.PixelFormat is PixelFormat.Format24bppRgb or PixelFormat.Format32bppRgb
            or PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb)
        {
            source = (Bitmap)image;
        }
        else
        {
            converted = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using var graphics = Graphics.FromImage(converted);
            graphics.Clear(Color.White);
            graphics.DrawImage(image, 0, 0, width, height);
            source = converted;
        }

        try
        {
            var bpp = Image.GetPixelFormatSize(source.PixelFormat) == 32 ? 32 : 24;
            var rowBytes = width * (bpp / 8);
            var stride = (rowBytes + 3) & ~3;
            var size = 40 + stride * height;
            var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)size);
            if (handle == IntPtr.Zero) throw new OutOfMemoryException("GlobalAlloc 失败");
            var target = GlobalLock(handle);
            if (target == IntPtr.Zero)
            {
                GlobalFree(handle);
                throw new OutOfMemoryException("GlobalLock 失败");
            }

            try
            {
                Marshal.WriteInt32(target, 0, 40);
                Marshal.WriteInt32(target, 4, width);
                Marshal.WriteInt32(target, 8, height);      // 正数 = 自下而上
                Marshal.WriteInt16(target, 12, 1);
                Marshal.WriteInt16(target, 14, (short)bpp);
                Marshal.WriteInt32(target, 16, 0);          // BI_RGB
                Marshal.WriteInt32(target, 20, stride * height);
                for (var offset = 24; offset < 40; offset += 4)
                {
                    Marshal.WriteInt32(target, offset, 0);
                }

                var data = source.LockBits(
                    new Rectangle(0, 0, width, height),
                    ImageLockMode.ReadOnly,
                    bpp == 32 ? source.PixelFormat : PixelFormat.Format24bppRgb);
                try
                {
                    var buffer = new byte[rowBytes];
                    for (var y = 0; y < height; y++)
                    {
                        Marshal.Copy(data.Scan0 + y * data.Stride, buffer, 0, rowBytes);
                        // DIB 行序自下而上，第 y 行写到倒数第 y+1 行
                        Marshal.Copy(buffer, 0, target + 40 + (height - 1 - y) * stride, rowBytes);
                    }
                }
                finally
                {
                    source.UnlockBits(data);
                }
            }
            finally
            {
                GlobalUnlock(handle);
            }
            return handle;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    private sealed class OwnerWindow : Control
    {
        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_RENDERFORMAT:
                    Render((int)m.WParam);
                    return;
                case WM_RENDERALLFORMATS:
                    Render(CF_DIB);
                    if (_pending is { } job && job.Mime.Equals("image/png", StringComparison.OrdinalIgnoreCase))
                    {
                        Render(PngFormat);
                    }
                    return;
                case WM_DESTROYCLIPBOARD:
                    // EmptyClipboard 会先回调这里，而新任务随后才登记；
                    // 重新登记期间（_writing）不能清，否则延迟渲染拿到空路径，粘出来是空图。
                    if (!_writing) _pending = null;
                    return;
            }
            base.WndProc(ref m);
        }
    }
}
