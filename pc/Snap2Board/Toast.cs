using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Snap2Board;

/// <summary>右下角轻提示：约 500ms 后自行消失，不抢焦点、不点进托盘气泡、不进任务栏。</summary>
internal sealed class Toast : Form
{
    private const int HoldMs = 420;
    private const int FadeStepMs = 16;
    private const int FadeSteps = 5;
    private const int MaxTextWidth = 440;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    private static Toast? _current;

    private readonly Label _label;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = HoldMs };
    private int _fadeStep;
    private double _holdOpacity;

    private Toast()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(30, 30, 30);
        Opacity = 0.94;
        DoubleBuffered = true;
        // 尺寸在 Display 里按设备像素算好；开着自动缩放会和 TextRenderer 的测量结果打架
        AutoScaleMode = AutoScaleMode.None;
        _label = new Label
        {
            AutoSize = true,
            AutoEllipsis = false,
            Location = Point.Empty,
            Margin = Padding.Empty,
            ForeColor = Color.White,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Microsoft YaHei UI", 9F)
        };
        Controls.Add(_label);
        _timer.Tick += (_, _) => Tick();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // 不抢焦点；不进 Alt+Tab；鼠标点穿，500ms 内也不挡托盘点击
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    /// <summary>在 UI 线程建好窗口，之后 Show 可从任意线程调用。</summary>
    public static void Init()
    {
        if (_current != null) return;
        _current = new Toast();
        _ = _current.Handle;
    }

    public static void Show(string text)
    {
        Init();
        if (_current!.InvokeRequired)
        {
            _current.BeginInvoke(new Action(() => _current.Display(text)));
            return;
        }
        _current.Display(text);
    }

    public static void CloseAll()
    {
        _current?.Close();
        _current = null;
    }

    private void Display(string text)
    {
        var scale = DeviceDpi / 96f;
        var padX = (int)(14 * scale);
        var padY = (int)(8 * scale);
        _label.Padding = new Padding(padX, padY, padX, padY);
        _label.MaximumSize = new Size((int)(MaxTextWidth * scale), 0);
        _label.Text = text;
        // 用 Label 自己的排版结果定窗体大小，保证测量和渲染完全一致
        var preferred = _label.PreferredSize;
        Width = preferred.Width;
        Height = Math.Max((int)(36 * scale), preferred.Height);
        using (var path = RoundedPath(ClientRectangle, 10 * scale))
        {
            Region = new Region(path);
        }

        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(Cursor.Position);
        Location = new Point(area.Right - Width - (int)(12 * scale), area.Bottom - Height - (int)(12 * scale));

        _timer.Stop();
        _timer.Interval = HoldMs;
        _fadeStep = 0;
        Opacity = 0.94;
        Show();
        _timer.Start();
    }

    private void Tick()
    {
        if (_fadeStep == 0)
        {
            _holdOpacity = Opacity;
            _timer.Interval = FadeStepMs;
        }
        _fadeStep++;
        if (_fadeStep > FadeSteps)
        {
            _timer.Stop();
            Hide();
            return;
        }
        Opacity = _holdOpacity * (1.0 - (double)_fadeStep / FadeSteps);
    }

    private static GraphicsPath RoundedPath(Rectangle bounds, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d - 1, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d - 1, bounds.Bottom - d - 1, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d - 1, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}