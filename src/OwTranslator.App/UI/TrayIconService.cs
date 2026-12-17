using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OwTranslator.App.UI;

internal sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon notifyIcon;
    private readonly Icon appIcon;
    private readonly Font showItemFont;
    private readonly ToolStripMenuItem pauseItem;
    private readonly ToolStripMenuItem overlayItem;
    private readonly ToolStripMenuItem replyItem;
    private string? replyHotkey, calibrateHotkey, pauseHotkey, overlayHotkey;
    private bool paused, overlayVisible;
    private string summary = "";
    private bool disposed;
    private Action? balloonClick;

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
        showItemFont = new Font(showItem.Font, FontStyle.Bold);
        showItem.Font = showItemFont;
        pauseItem = new ToolStripMenuItem("暂停 / 继续监控", null, (_, _) => onTogglePause());
        overlayItem = new ToolStripMenuItem("显示 / 隐藏悬浮窗", null, (_, _) => onToggleOverlay());
        replyItem = new ToolStripMenuItem("打开安全回话条", null, (_, _) => onOpenReply());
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
        notifyIcon.BalloonTipClicked += (_, _) =>
        {
            var action = balloonClick;
            balloonClick = null;
            action?.Invoke();
        };
    }

    internal string Tooltip => notifyIcon.Text;

    public void UpdateLabels(bool isPaused, bool overlayVisible, string statusSummary)
    {
        if (disposed) return;
        paused = isPaused;
        this.overlayVisible = overlayVisible;
        summary = statusSummary;
        RefreshLabels();
    }

    internal void SetHotkeys(string? reply, string? calibrate, string? pause, string? overlay)
    {
        if (disposed) return;
        (replyHotkey, calibrateHotkey, pauseHotkey, overlayHotkey) = (reply, calibrate, pause, overlay);
        RefreshLabels();
    }

    private void RefreshLabels()
    {
        pauseItem.Text = WithHotkey(paused ? "继续监控" : "暂停监控", pauseHotkey);
        overlayItem.Text = WithHotkey(overlayVisible ? "隐藏悬浮窗" : "显示悬浮窗", overlayHotkey);
        replyItem.Text = WithHotkey("打开安全回话条", replyHotkey);
        string keys = string.Join(" / ", new[] { replyHotkey, calibrateHotkey, pauseHotkey, overlayHotkey }.OfType<string>());
        string tip = keys.Length == 0 ? $"OW Translator · {summary}" : $"{keys} · {summary}";
        notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private static string WithHotkey(string label, string? key) => key == null ? label : $"{label} ({key})";

    public void ShowBalloon(string title, string text, Action? onClick = null)
    {
        if (disposed) return;
        balloonClick = onClick;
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or ArgumentException or InvalidOperationException)
        {
            Trace.TraceInformation("Tray resource icon fallback ({0}).", ex.GetType().Name);
        }

        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                using var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return (Icon)extracted.Clone();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or ArgumentException or InvalidOperationException)
        {
            Trace.TraceInformation("Tray executable icon fallback ({0}).", ex.GetType().Name);
        }

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        balloonClick = null;
        notifyIcon.Visible = false;
        notifyIcon.ContextMenuStrip?.Dispose();
        notifyIcon.Dispose();
        showItemFont.Dispose();
        appIcon.Dispose();
    }
}
