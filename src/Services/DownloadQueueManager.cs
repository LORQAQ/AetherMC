using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AetherMC.Models;

namespace AetherMC.Services;

public enum ManagedTaskStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Canceled
}

public class ManagedDownloadTask : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private ManagedTaskStatus _status = ManagedTaskStatus.Queued;
    private string _stage = "等待中";
    private double _percent;
    private string _speedText = "";
    private string _countText = "";
    private string? _errorMessage;

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; init; } = string.Empty;
    public DateTime CreatedAt { get; } = DateTime.Now;
    internal Func<IProgress<DownloadProgressSnapshot>, CancellationToken, Task> Work { get; init; } = null!;
    internal CancellationTokenSource Cts { get; } = new();

    public ManagedTaskStatus Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusColor));
                OnPropertyChanged(nameof(CanCancel));
            }
        }
    }

    public string Stage
    {
        get => _stage;
        set { if (_stage != value) { _stage = value; OnPropertyChanged(); } }
    }

    public double Percent
    {
        get => _percent;
        set { if (Math.Abs(_percent - value) > 0.1) { _percent = value; OnPropertyChanged(); OnPropertyChanged(nameof(PercentText)); } }
    }

    public string SpeedText
    {
        get => _speedText;
        set { if (_speedText != value) { _speedText = value; OnPropertyChanged(); } }
    }

    public string CountText
    {
        get => _countText;
        set { if (_countText != value) { _countText = value; OnPropertyChanged(); } }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set { if (_errorMessage != value) { _errorMessage = value; OnPropertyChanged(); } }
    }

    public string PercentText => $"{Percent:F0}%";
    public bool CanCancel => Status == ManagedTaskStatus.Queued || Status == ManagedTaskStatus.Running;

    public string StatusLabel => Status switch
    {
        ManagedTaskStatus.Queued => "排队中",
        ManagedTaskStatus.Running => "进行中",
        ManagedTaskStatus.Completed => "已完成",
        ManagedTaskStatus.Canceled => "已取消",
        ManagedTaskStatus.Failed => "失败",
        _ => ""
    };

    public string StatusColor => Status switch
    {
        ManagedTaskStatus.Running => "#38BDF8",
        ManagedTaskStatus.Completed => "#10B981",
        ManagedTaskStatus.Failed => "#EF4444",
        ManagedTaskStatus.Canceled => "#94A3B8",
        _ => "#F59E0B"
    };

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Clean FIFO background task queue allowing users to queue multiple installs,
/// Java downloads, modpack imports, and repairs without blocking each other.
/// </summary>
public class DownloadQueueManager
{
    private readonly Queue<ManagedDownloadTask> _pending = new();
    private readonly object _gate = new();
    private readonly Action<Action> _uiInvoke;
    private bool _isProcessing;

    public ObservableCollection<ManagedDownloadTask> Tasks { get; } = new();
    public ManagedDownloadTask? ActiveTask { get; private set; }

    public event Action<ManagedDownloadTask?>? ActiveTaskChanged;
    public event Action<ManagedDownloadTask>? TaskCompleted;
    public event Action<ManagedDownloadTask>? TaskCanceled;
    public event Action<ManagedDownloadTask, Exception>? TaskFailed;

    public DownloadQueueManager(Action<Action> uiInvoke)
    {
        _uiInvoke = uiInvoke;
    }

    public int ActiveOrQueuedCount
    {
        get
        {
            lock (_gate)
                return _pending.Count + (ActiveTask != null && ActiveTask.Status == ManagedTaskStatus.Running ? 1 : 0);
        }
    }

    public ManagedDownloadTask Enqueue(string title, Func<IProgress<DownloadProgressSnapshot>, CancellationToken, Task> work)
    {
        var task = new ManagedDownloadTask { Title = title, Work = work };
        _uiInvoke(() =>
        {
            Tasks.Insert(0, task);
            while (Tasks.Count > 30)
                Tasks.RemoveAt(Tasks.Count - 1);
        });

        bool shouldStart = false;
        lock (_gate)
        {
            _pending.Enqueue(task);
            if (!_isProcessing)
            {
                _isProcessing = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
            _ = ProcessLoopAsync();

        return task;
    }

    public void CancelTask(ManagedDownloadTask task)
    {
        try { task.Cts.Cancel(); } catch { }
        if (task.Status == ManagedTaskStatus.Queued)
        {
            _uiInvoke(() =>
            {
                task.Status = ManagedTaskStatus.Canceled;
                task.Stage = "已取消";
            });
        }
    }

    public void ClearFinished()
    {
        _uiInvoke(() =>
        {
            for (int i = Tasks.Count - 1; i >= 0; i--)
            {
                if (!Tasks[i].CanCancel)
                    Tasks.RemoveAt(i);
            }
        });
    }

    private async Task ProcessLoopAsync()
    {
        while (true)
        {
            ManagedDownloadTask? next;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    _isProcessing = false;
                    ActiveTask = null;
                    _uiInvoke(() => ActiveTaskChanged?.Invoke(null));
                    return;
                }
                next = _pending.Dequeue();
            }

            if (next.Cts.IsCancellationRequested)
            {
                _uiInvoke(() => { next.Status = ManagedTaskStatus.Canceled; next.Stage = "已取消"; });
                continue;
            }

            ActiveTask = next;
            _uiInvoke(() =>
            {
                next.Status = ManagedTaskStatus.Running;
                next.Stage = "准备中...";
                ActiveTaskChanged?.Invoke(next);
            });

            var progress = new Progress<DownloadProgressSnapshot>(snap =>
            {
                _uiInvoke(() =>
                {
                    next.Stage = snap.CurrentStage;
                    next.Percent = snap.Percent;
                    next.SpeedText = snap.BytesPerSecond > 0 ? snap.SpeedText : "";
                    next.CountText = snap.CountText;
                });
            });

            try
            {
                await next.Work(progress, next.Cts.Token);
                _uiInvoke(() =>
                {
                    next.Percent = 100;
                    next.SpeedText = "";
                    next.Status = ManagedTaskStatus.Completed;
                    next.Stage = "已完成";
                    TaskCompleted?.Invoke(next);
                });
            }
            catch (OperationCanceledException)
            {
                _uiInvoke(() =>
                {
                    next.SpeedText = "";
                    next.Status = ManagedTaskStatus.Canceled;
                    next.Stage = "已取消（已清理残留文件）";
                    TaskCanceled?.Invoke(next);
                });
            }
            catch (Exception ex)
            {
                _uiInvoke(() =>
                {
                    next.SpeedText = "";
                    next.Status = ManagedTaskStatus.Failed;
                    next.ErrorMessage = ex.Message;
                    next.Stage = ex.Message;
                    TaskFailed?.Invoke(next, ex);
                });
            }
            finally
            {
                next.Cts.Dispose();
            }
        }
    }
}
