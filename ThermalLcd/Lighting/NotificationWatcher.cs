using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace ThermalLcd.Lighting;

/// <summary>
/// Notices new Windows notifications (Discord, Teams, mail…) by polling the notification centre once a second.
/// Windows asks the user once for permission; without it, <see cref="Status"/> says why.
/// </summary>
internal sealed class NotificationWatcher
{
    private Task? _loop;
    private volatile bool _enabled;

    public DateTime LastArrived { get; private set; } = DateTime.MinValue;
    public string Status { get; private set; } = "Off";

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (value) _loop ??= Task.Run(LoopAsync);
        }
    }

    public void Simulate() => LastArrived = DateTime.UtcNow;

    private async Task LoopAsync()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            var access = await listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                Status = "Windows didn't allow reading notifications (Settings › Privacy & security › Notifications)";
                return;
            }
            HashSet<uint>? seen = null;
            while (true)
            {
                if (_enabled)
                {
                    var list = await listener.GetNotificationsAsync(NotificationKinds.Toast);
                    var ids = list.Select(n => n.Id).ToHashSet();
                    if (seen != null && ids.Any(id => !seen.Contains(id))) LastArrived = DateTime.UtcNow;
                    seen = ids;
                    Status = "Watching notifications";
                }
                else
                {
                    seen = null;
                    Status = "Off";
                }
                await Task.Delay(1000);
            }
        }
        catch (Exception ex)
        {
            Status = "Notifications can't be read on this PC: " + ex.Message;
            _loop = null;
        }
    }
}
