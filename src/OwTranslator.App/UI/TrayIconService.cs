using System.Drawing;
using System.Windows.Forms;

namespace OwTranslator.App.UI;

internal sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon notifyIcon;
    private readonly Icon appIcon;
    private readonly ToolStripMenuItem pauseItem;
    private readonly ToolStripMenuItem overlayItem;
    private bool disposed;

    public TrayIconService(
        Action onShowMain,
        Action onTogglePause,
        Action onToggleOverlay,
        Action onOpenReply,
        Action onExit)
    {
        appIcon = LoadAppIcon();
        var menu = new ContextMenuStrip();

        var showItem = new ToolStripMenuItem("显示主控面板", null, (_, _) => onShowMain());
        showItem.Font = new Font(showItem.Font, FontStyle.Bold);
        pauseItem = new ToolStripMenuItem("暂停 / 继续监控 (F8)", null, (_, _) => onTogglePause());
        overlayItem = new ToolStripMenuItem("显示 / 隐藏悬浮窗 (F9)", null, (_, _) => onToggleOverlay());
        var replyItem = new ToolStripMenuItem("打开安全回话条 (F6)", null, (_, _) => onOpenReply());
        var exitItem = new ToolStripMenuItem("退出 OW Translator", null, (_, _) => onExit());

        menu.Items.Add(showItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(pauseItem);
        menu.Items.Add(overlayItem);
        menu.Items.Add(replyItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        notifyIcon = new NotifyIcon
        {
            Icon = appIcon,
            Text = "OW Translator · 守望先锋实时翻译",
            ContextMenuStrip = menu,
            Visible = true
        };
        notifyIcon.DoubleClick += (_, _) => onShowMain();
    }

    public void UpdateLabels(bool isPaused, bool overlayVisible, string statusSummary)
    {
        if (disposed) return;
        pauseItem.Text = isPaused ? "继续监控 (F8)" : "暂停监控 (F8)";
        overlayItem.Text = overlayVisible ? "隐藏悬浮窗 (F9)" : "显示悬浮窗 (F9)";
        string tip = $"OW Translator · {statusSummary}";
        notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void ShowBalloon(string title, string text)
    {
        if (disposed) return;
        notifyIcon.ShowBalloonTip(2500, title, text, ToolTipIcon.Info);
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/OwTranslator.App;component/Resources/app.ico", UriKind.Absolute));
            if (streamInfo != null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream, new Size(32, 32));
            }
        }
        catch { /* Fallback to exe icon */ }

        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                using var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return (Icon)extracted.Clone();
            }
        }
        catch { }

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        notifyIcon.Visible = false;
        notifyIcon.ContextMenuStrip?.Dispose();
        notifyIcon.Dispose();
        appIcon.Dispose();
    }
}
