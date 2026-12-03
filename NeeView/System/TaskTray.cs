using H.NotifyIcon;
using System;
using System.Diagnostics;
using System.Threading;

namespace NeeView;

public partial class TaskTray : IDisposable
{
    private readonly static Mutex _mutex;

    private TaskbarIcon? _notifyIcon;
    private bool _disposedValue;

    static TaskTray()
    {
        using var span = StartupLog.Span("TaskTray.StaticCtor");

        // NOTE: TaskbarIcon を生成せずに Mutex 名の Id を求める。
        //       TaskbarIcon の TrayIcon.Id は、実行ファイルのパスから作られる Guid で、
        //       TrayIcon の既定コンストラクターと同じ値になる
        var trayIconId = H.NotifyIcon.Core.TrayIcon.CreateUniqueGuidForProcessPath();
        var mutexName = "NeeView-" + trayIconId.ToString();

        _mutex = new Mutex(false, mutexName);
    }


    public bool IsEnabled
    {
        get { return _notifyIcon is not null; }
        set
        {
            if (value)
            {
                Open();
            }
            else
            {
                Close();
            }
        }
    }


    public void Open()
    {
        if (_disposedValue) return;

        if (_notifyIcon is not null) return;

        var isOwner = false;
        try
        {
            isOwner = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException ex)
        {
            Debug.WriteLine(ex.Message);
            isOwner = true;
        }

        if (isOwner)
        {
            using var span = StartupLog.Span("TaskTray.Open");
            _notifyIcon = CreateTaskbarIcon();
            _notifyIcon.ForceCreate(enablesEfficiencyMode: false);
        }
    }

    public void Close()
    {
        if (_notifyIcon is null) return;

        _notifyIcon?.Dispose();
        _notifyIcon = null;

        _mutex.ReleaseMutex();
    }

    private static TaskbarIcon CreateTaskbarIcon()
    {
        return (TaskbarIcon)App.Current.FindResource("TaskTrayIcon");
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
            }

            _notifyIcon?.Dispose();
            _notifyIcon = null;

            _mutex.Dispose();

            _disposedValue = true;
        }
    }

    ~TaskTray()
    {
        Dispose(disposing: false);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}

