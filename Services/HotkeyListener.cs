using System;
using System.Diagnostics;
using System.Management;

namespace StarcraftCommand.Services;

public class HotkeyListener : IDisposable
{
    private ManagementEventWatcher? _watcher;
    private bool _isDisposed;

    public event Action? HotkeyTriggered;

    public void Start()
    {
        if (_watcher != null) return;

        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();

            var query = new WqlEventQuery("SELECT * FROM hpqBEvnt WHERE EventID = 29");
            _watcher = new ManagementEventWatcher(scope, query);
            _watcher.EventArrived += OnEventArrived;
            _watcher.Start();
            AppLog.Write("HP key listener subscribed to hpqBEvnt EventID 29");
        }
        catch (Exception ex)
        {
            AppLog.Write($"HP key listener failed to start: {ex.Message}");
        }
    }

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            var eventData = Convert.ToInt32(e.NewEvent.Properties["EventData"]?.Value);
            var now = DateTime.UtcNow;
            // Ignore repeats within 150 ms, in case one physical press raises more than one event
            var repeat = now - _lastEvent < RepeatWindow;
            _lastEvent = now;
            AppLog.Write($"HP key event: EventData={eventData}{(repeat ? " (repeat, ignored)" : "")}");
            // HP Command Center's button sends EventData 8614; any positive value is treated as a press
            if (eventData > 0 && !repeat) HotkeyTriggered?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Write($"HP key event handling failed: {ex.Message}");
        }
    }

    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMilliseconds(150);
    private DateTime _lastEvent;

    public void Stop()
    {
        if (_watcher != null)
        {
            try
            {
                _watcher.Stop();
                _watcher.Dispose();
            }
            catch { }
            _watcher = null;
        }
    }

    public void Dispose()
    {
        if (!_isDisposed)
        {
            Stop();
            _isDisposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
