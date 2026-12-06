using System.Drawing;
using Forms = System.Windows.Forms;

namespace TaskbarLyrics.App;

public sealed class TrayService : IDisposable
{
    private readonly Icon _icon;
    private readonly Forms.NotifyIcon _notifyIcon;
    private TrayMenuWindow? _menuWindow;
    private Action? _notificationClick;

    public TrayService(
        Action toggleLyricsWindow,
        Action toggleTranslation,
        Action toggleWordScanning,
        Action openSettings,
        Action exitApp)
    {
        _icon = AppIconProvider.LoadTrayIcon();
        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "BarTune",
            Icon = _icon,
            Visible = true
        };

        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            var onClick = _notificationClick;
            _notificationClick = null;
            if (onClick is not null) System.Windows.Application.Current.Dispatcher.BeginInvoke(onClick);
        };
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    _menuWindow?.Close();
                    openSettings();
                });
                return;
            }

            if (e.Button == Forms.MouseButtons.Right)
            {
                var invocationPoint = Forms.Cursor.Position;
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    ShowMenu(
                        toggleLyricsWindow,
                        toggleTranslation,
                        toggleWordScanning,
                        openSettings,
                        exitApp,
                        invocationPoint));
            }
        };
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menuWindow?.Close();
        _icon.Dispose();
    }

    public void ShowNotification(string title, string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info,
        Action? onClick = null)
    {
        if (!_notifyIcon.Visible)
        {
            return;
        }

        _notificationClick = onClick;
        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.BalloonTipIcon = icon;
        _notifyIcon.ShowBalloonTip(7000);
    }

    private void ShowMenu(
        Action toggleLyricsWindow,
        Action toggleTranslation,
        Action toggleWordScanning,
        Action openSettings,
        Action exitApp,
        System.Drawing.Point invocationPoint)
    {
        _menuWindow?.Close();
        _menuWindow = new TrayMenuWindow(
            toggleLyricsWindow,
            toggleTranslation,
            toggleWordScanning,
            openSettings,
            exitApp);
        _menuWindow.Closed += (_, _) => _menuWindow = null;
        _menuWindow.ShowAt(invocationPoint);
    }
}
