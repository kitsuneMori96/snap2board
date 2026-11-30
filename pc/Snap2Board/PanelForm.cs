using System.Drawing;
using System.Windows.Forms;

namespace Snap2Board;

/// <summary>只保留连接状态和常用操作；历史/预览已移除。</summary>
internal sealed class PanelForm : Form
{
    private readonly TrayApp _app;
    private readonly Label _statusLabel = new();
    private readonly Label _detailLabel = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private bool _allowClose;

    public PanelForm(TrayApp app)
    {
        _app = app;
        // WinForms 在这块 125% DPI 的屏上按字体比例自动缩到 0.8 倍，
        // 干脆关掉自动缩放：字号本身会跟 DPI 走，像素尺寸按写的来
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Microsoft YaHei UI", 9f);
        Text = "Snap2Board";
        Width = 560;
        Height = 260;
        MinimumSize = new Size(420, 200);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = AppIcon.Get();

        _statusLabel.AutoSize = true;
        _statusLabel.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _statusLabel.Text = "未连接";

        _detailLabel.AutoSize = true;
        _detailLabel.ForeColor = Color.DimGray;

        var header = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(16, 14, 16, 8)
        };
        header.Controls.Add(_statusLabel);
        header.Controls.Add(_detailLabel);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = false,
            Height = 46,
            Padding = new Padding(14, 7, 14, 8)
        };
        buttons.Controls.Add(MakeButton("立即同步", () => _app.ManualSync()));
        buttons.Controls.Add(MakeButton("配对…", () => _app.PromptPair()));
        buttons.Controls.Add(MakeButton("上传剪贴板", () => _app.ManualUpload()));
        buttons.Controls.Add(MakeButton("媒体文件夹", () => _app.OpenMediaFolder()));

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(header, 0, 0);
        root.Controls.Add(new Panel { Dock = DockStyle.Fill }, 0, 1);
        root.Controls.Add(buttons, 0, 2);
        Controls.Add(root);

        _timer.Tick += (_, _) => RefreshView();
        _timer.Start();
        RefreshView();
    }

    private static Button MakeButton(string text, Action action)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(5, 2, 5, 2),
            Margin = new Padding(2, 3, 2, 3)
        };
        button.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppLog.Info($"面板操作失败: {ex.Message}");
            }
        };
        return button;
    }

    private void RefreshView()
    {
        _statusLabel.Text = _app.StatusText;
        _detailLabel.Text = _app.StatusDetail;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            _timer.Start();
            RefreshView();
            return;
        }
        _timer.Stop();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            // 关面板只是收起来，托盘继续跑
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    public void AllowClose()
    {
        _allowClose = true;
    }

    public void StopTimer()
    {
        _timer.Stop();
        _timer.Dispose();
    }
}
