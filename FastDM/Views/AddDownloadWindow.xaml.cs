using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using FastDM.Core;
using FastDM.Models;
using Microsoft.Win32;

namespace FastDM.Views;

public enum AddDownloadViewMode
{
    Input,
    Progress,
    Completed
}

public partial class AddDownloadWindow : Window
{
    private static readonly SolidColorBrush[] ChunkPaletteBrushes =
    [
        CreateFrozenBrush(38, 166, 154),
        CreateFrozenBrush(59, 130, 246),
        CreateFrozenBrush(99, 102, 241),
        CreateFrozenBrush(34, 197, 94)
    ];

    private static readonly SolidColorBrush DarkDividerBrush = CreateFrozenBrush(26, 32, 46);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly DownloadManager? _manager;
    private readonly AppSettings _settings;
    private readonly Func<AddDownloadWindow, DownloadTaskItem?>? _onConfirm;
    private readonly Action<bool>? _onPopupToTopChanged;
    private readonly Action<bool>? _onCloseAfterOpenChanged;
    private readonly ObservableCollection<ChunkDisplayRow> _chunkRows = new();
    private DispatcherTimer? _progressTimer;
    private DownloadTaskItem? _trackedTask;
    private DateTime _trackingStartedAt;
    private TimeSpan? _frozenCompletedElapsed;
    private double? _frozenAverageSpeed;
    private bool _completedViewRendered;
    private bool _handledCompletion;
    private bool _isChunkDetailsExpanded;
    private bool _suppressPopupCheckEvent;

    public AddDownloadViewMode CurrentMode { get; private set; } = AddDownloadViewMode.Input;
    public string? TrackedTaskId => _trackedTask?.Id;

    public string DownloadUrl { get; private set; } = string.Empty;
    public string SaveDirectory { get; private set; } = string.Empty;
    public string? CustomFileName { get; private set; }
    public int ThreadCount { get; private set; } = 8;
    public bool StartImmediately { get; private set; } = true;
    public bool BringToFrontOnShow { get; set; }

    public AddDownloadWindow(
        AppSettings settings,
        string? initialUrl = null,
        string? initialFileName = null,
        DownloadManager? manager = null,
        Func<AddDownloadWindow, DownloadTaskItem?>? onConfirm = null,
        Action<bool>? onPopupToTopChanged = null,
        Action<bool>? onCloseAfterOpenChanged = null)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);

        _settings = settings;
        _manager = manager;
        _onConfirm = onConfirm;
        _onPopupToTopChanged = onPopupToTopChanged;
        _onCloseAfterOpenChanged = onCloseAfterOpenChanged;

        UrlBox.Text = initialUrl ?? string.Empty;
        FileNameBox.Text = initialFileName ?? string.Empty;
        SaveDirBox.Text = settings.DefaultSaveDirectory;
        ThreadsBox.Text = settings.DefaultThreads.ToString();

        _suppressPopupCheckEvent = true;
        PopupOnCompleteCheck.IsChecked = settings.PopupToTopOnComplete;
        CloseAfterOpenCheck.IsChecked = settings.ClosePopupAfterOpen;
        _suppressPopupCheckEvent = false;

        ProgressChunkGrid.ItemsSource = _chunkRows;

        ContentRendered += (_, _) =>
        {
            if (BringToFrontOnShow)
                BringOnlyThisWindowToFront();

            if (CurrentMode == AddDownloadViewMode.Input)
            {
                UrlBox.Focus();
                UrlBox.SelectAll();
            }
        };

        Closed += (_, _) => StopProgressTimer();
    }

    public static bool ShouldAttachToOwner(
        bool preferAttach,
        bool ownerIsVisible,
        WindowState ownerWindowState,
        bool ownerIsActive) =>
        preferAttach &&
        ownerIsVisible &&
        ownerWindowState != WindowState.Minimized &&
        ownerIsActive;

    public static AddDownloadViewMode GetDialogModeForStatus(DownloadStatus status) =>
        status == DownloadStatus.Completed
            ? AddDownloadViewMode.Completed
            : AddDownloadViewMode.Progress;

    public static bool ShouldPopToTopOnCompletion(
        bool popupSettingEnabled,
        bool alreadyHandledCompletion,
        DownloadStatus status) =>
        popupSettingEnabled && !alreadyHandledCompletion && status == DownloadStatus.Completed;

    public static string FormatProgressWindowTitle(DownloadTaskItem task)
    {
        var name = string.IsNullOrWhiteSpace(task.FileName) ? "下载任务" : task.FileName;
        return task.Status switch
        {
            DownloadStatus.Completed => $"下载完成 - {name} - FastDM",
            DownloadStatus.Paused => $"已暂停 - {name} - FastDM",
            DownloadStatus.Error => $"下载失败 - {name} - FastDM",
            DownloadStatus.Queued => $"排队中 - {name} - FastDM",
            DownloadStatus.Connecting => $"连接中 - {name} - FastDM",
            _ when task.TotalSize > 0 => $"{task.ProgressPercent:F1}% - {name} - FastDM",
            _ => $"{DownloadTaskItem.FormatBytes(task.DownloadedBytes)} - {name} - FastDM"
        };
    }

    public static string FormatCompletedSummary(TimeSpan? elapsed, long totalSize, double? averageSpeedBytesPerSec = null)
    {
        if (elapsed.HasValue && elapsed.Value.TotalSeconds > 0 && totalSize > 0)
        {
            double sec = elapsed.Value.TotalSeconds;
            double avgSpeed = averageSpeedBytesPerSec is > 0
                ? averageSpeedBytesPerSec.Value
                : totalSize / Math.Max(sec, 0.01);
            string elapsedText = elapsed.Value.TotalMinutes >= 1
                ? $"{(int)elapsed.Value.TotalMinutes}m {elapsed.Value.Seconds:D2}s"
                : sec < 0.1
                    ? $"{sec:F2}s"
                    : $"{sec:F1}s";
            return $"耗时 {elapsedText} | 平均速度 {DownloadTaskItem.FormatBytes(avgSpeed)}/s";
        }
        return "文件已成功保存至本地";
    }

    public void BringOnlyThisWindowToFront()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Topmost = true;
        Activate();
        Topmost = false;
        Focus();
    }

    public void AttachTaskAndTrack(DownloadTaskItem task)
    {
        _trackedTask = task;
        _trackingStartedAt = DateTime.Now;
        _handledCompletion = task.Status == DownloadStatus.Completed;
        _completedViewRendered = false;
        if (task.Status == DownloadStatus.Completed)
        {
            _frozenCompletedElapsed = task.CompletedDurationSeconds.HasValue
                ? TimeSpan.FromSeconds(task.CompletedDurationSeconds.Value)
                : TimeSpan.Zero;
            _frozenAverageSpeed = task.CompletedAverageSpeedBytesPerSec;
        }
        else
        {
            _frozenCompletedElapsed = null;
            _frozenAverageSpeed = null;
        }

        // 切入进度模式后解除 Owner 并显示在任务栏，确保完全独立于主窗口，完成置顶时不会连带拉起主窗口
        if (Owner is not null)
            Owner = null;
        ShowInTaskbar = true;

        _suppressPopupCheckEvent = true;
        PopupOnCompleteCheck.IsChecked = _settings.PopupToTopOnComplete;
        CloseAfterOpenCheck.IsChecked = _settings.ClosePopupAfterOpen;
        _suppressPopupCheckEvent = false;

        ApplyViewMode(GetDialogModeForStatus(task.Status));
        RefreshTrackedTaskUi();
        StartProgressTimer();
    }

    private void StartProgressTimer()
    {
        StopProgressTimer();
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _progressTimer.Tick += (_, _) => RefreshTrackedTaskUi();
        _progressTimer.Start();
    }

    private void StopProgressTimer()
    {
        if (_progressTimer is not null)
        {
            _progressTimer.Stop();
            _progressTimer = null;
        }
    }

    private void ApplyViewMode(AddDownloadViewMode mode)
    {
        CurrentMode = mode;

        InputPanel.Visibility = mode == AddDownloadViewMode.Input ? Visibility.Visible : Visibility.Collapsed;
        InputButtonsPanel.Visibility = mode == AddDownloadViewMode.Input ? Visibility.Visible : Visibility.Collapsed;

        ProgressPanel.Visibility = mode == AddDownloadViewMode.Progress ? Visibility.Visible : Visibility.Collapsed;
        ProgressButtonsPanel.Visibility = mode == AddDownloadViewMode.Progress ? Visibility.Visible : Visibility.Collapsed;

        CompletedPanel.Visibility = mode == AddDownloadViewMode.Completed ? Visibility.Visible : Visibility.Collapsed;
        CompletedButtonsPanel.Visibility = mode == AddDownloadViewMode.Completed ? Visibility.Visible : Visibility.Collapsed;

        ConfirmDownloadBtn.IsDefault = mode == AddDownloadViewMode.Input;
        OpenFileBtn.IsDefault = mode == AddDownloadViewMode.Completed;
    }

    private void RefreshTrackedTaskUi()
    {
        var task = _trackedTask;
        if (task is null)
            return;

        if (_manager is not null && !_manager.ContainsTask(task.Id))
        {
            StopProgressTimer();
            Close();
            return;
        }

        Title = FormatProgressWindowTitle(task);

        if (task.Status == DownloadStatus.Completed)
        {
            if (_frozenCompletedElapsed is null)
            {
                _frozenCompletedElapsed = task.CompletedDurationSeconds.HasValue
                    ? TimeSpan.FromSeconds(task.CompletedDurationSeconds.Value)
                    : (DateTime.Now - _trackingStartedAt);
                _frozenAverageSpeed = task.CompletedAverageSpeedBytesPerSec;
            }

            if (!_completedViewRendered || CurrentMode != AddDownloadViewMode.Completed)
            {
                DialogTaskbarProgress.ProgressState = TaskbarItemProgressState.None;
                DialogTaskbarProgress.ProgressValue = 0;

                if (CurrentMode != AddDownloadViewMode.Completed)
                    ApplyViewMode(AddDownloadViewMode.Completed);

                UpdateCompletedView(task);
                _completedViewRendered = true;

                if (_progressTimer is not null)
                    _progressTimer.Interval = TimeSpan.FromMilliseconds(500);
            }

            bool shouldPop = ShouldPopToTopOnCompletion(
                PopupOnCompleteCheck.IsChecked == true,
                _handledCompletion,
                task.Status);
            _handledCompletion = true;
            if (shouldPop)
                BringOnlyThisWindowToFront();

            return;
        }

        // 若任务在主窗口被重新下载，自动从完成页切回进度页并重新计时
        if (CurrentMode != AddDownloadViewMode.Progress)
        {
            _handledCompletion = false;
            _completedViewRendered = false;
            _frozenCompletedElapsed = null;
            _frozenAverageSpeed = null;
            _trackingStartedAt = DateTime.Now;
            if (_progressTimer is not null)
                _progressTimer.Interval = TimeSpan.FromMilliseconds(200);
            ApplyViewMode(AddDownloadViewMode.Progress);
        }

        UpdateProgressView(task);
    }

    private void UpdateProgressView(DownloadTaskItem task)
    {
        ProgressFileIcon.Source = task.FileIcon;
        ProgressFileNameText.Text = task.FileName;
        ProgressFileNameText.ToolTip = task.FileName;

        ProgressStatusText.Text = task.StatusDisplay;
        ApplyStatusPillColors(task.Status);

        ProgressUrlText.Text = task.Url;
        ProgressUrlText.ToolTip = task.Url;
        ProgressPathText.Text = task.FullPath;
        ProgressPathText.ToolTip = task.FullPath;

        ProgressSizeText.Text = task.TotalSize > 0
            ? $"{DownloadTaskItem.FormatBytes(task.DownloadedBytes)} / {task.TotalSizeDisplay}"
            : $"{DownloadTaskItem.FormatBytes(task.DownloadedBytes)} / 未知";
        ProgressSpeedText.Text = task.SpeedDisplay;
        ProgressEtaText.Text = task.EtaDisplay;
        ProgressResumeText.Text = task.SupportsRange
            ? $"是 ({task.ThreadCount} 线程)"
            : (task.Status == DownloadStatus.Connecting ? "探测中..." : "否 (单线程)");

        ProgressPercentText.Text = task.ProgressDisplay;
        MainProgressBar.Value = task.ProgressPercent;
        ApplyProgressBarVisuals(task);

        if (task.Status == DownloadStatus.Error)
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorMessageText.Text = string.IsNullOrWhiteSpace(task.StatusMessage)
                ? "下载发生错误，可点击重试或刷新下载地址。"
                : task.StatusMessage;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }

        PauseResumeBtn.Content = task.IsActive
            ? "暂停"
            : (task.Status == DownloadStatus.Error ? "重试" : "继续");

        var snapshot = task.SnapshotChunks();
        int activeChunks = snapshot.Count(c => !c.IsCompleted && c.Status.Contains("下载"));
        ProgressChunkSummaryText.Text = snapshot.Count > 0
            ? $"分块下载进度（共 {snapshot.Count} 块，活跃 {activeChunks} 块）"
            : "分块下载进度";

        DrawChunkBar(task.TotalSize, snapshot);
        if (_isChunkDetailsExpanded)
            ChunkDisplayRow.SyncCollection(_chunkRows, snapshot);
    }

    private void UpdateCompletedView(DownloadTaskItem task)
    {
        CompletedFileIcon.Source = task.FileIcon;
        CompletedFileNameText.Text = task.FileName;
        CompletedFileNameText.ToolTip = task.FileName;
        CompletedSizeText.Text = task.TotalSizeDisplay;
        CompletedUrlText.Text = task.Url;
        CompletedUrlText.ToolTip = task.Url;
        CompletedPathText.Text = task.FullPath;
        CompletedPathText.ToolTip = task.FullPath;
        CompletedSummaryText.Text = FormatCompletedSummary(
            _frozenCompletedElapsed,
            task.TotalSize,
            _frozenAverageSpeed);
    }

    private void ApplyStatusPillColors(DownloadStatus status)
    {
        (string bgKey, string fgKey) = status switch
        {
            DownloadStatus.Downloading or DownloadStatus.Connecting => ("PrimarySoftBrush", "PrimaryBrush"),
            DownloadStatus.Completed => ("SuccessSoftBrush", "SuccessBrush"),
            DownloadStatus.Reconnecting or DownloadStatus.Queued => ("WarningSoftBrush", "WarningBrush"),
            DownloadStatus.Error => ("DangerSoftBrush", "DangerBrush"),
            _ => ("NeutralSoftBrush", "TextSecondaryBrush")
        };

        ProgressStatusPill.SetResourceReference(Border.BackgroundProperty, bgKey);
        ProgressStatusText.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
    }

    private void ApplyProgressBarVisuals(DownloadTaskItem task)
    {
        string fgKey = task.Status switch
        {
            DownloadStatus.Completed => "SuccessBrush",
            DownloadStatus.Reconnecting or DownloadStatus.Queued => "WarningBrush",
            DownloadStatus.Paused => "TextSecondaryBrush",
            DownloadStatus.Error => "DangerBrush",
            _ => "PrimaryBrush"
        };
        MainProgressBar.SetResourceReference(ForegroundProperty, fgKey);

        switch (task.Status)
        {
            case DownloadStatus.Downloading:
            case DownloadStatus.Reconnecting:
            case DownloadStatus.Connecting:
                if (task.TotalSize > 0)
                {
                    DialogTaskbarProgress.ProgressState = TaskbarItemProgressState.Normal;
                    DialogTaskbarProgress.ProgressValue = Math.Clamp(task.ProgressPercent / 100.0, 0.0, 1.0);
                }
                else
                {
                    DialogTaskbarProgress.ProgressState = TaskbarItemProgressState.Indeterminate;
                }
                break;
            case DownloadStatus.Paused:
            case DownloadStatus.Queued:
                DialogTaskbarProgress.ProgressState = TaskbarItemProgressState.Paused;
                DialogTaskbarProgress.ProgressValue = Math.Clamp(task.ProgressPercent / 100.0, 0.0, 1.0);
                break;
            case DownloadStatus.Error:
                DialogTaskbarProgress.ProgressState = TaskbarItemProgressState.Error;
                DialogTaskbarProgress.ProgressValue = Math.Max(0.1, Math.Clamp(task.ProgressPercent / 100.0, 0.0, 1.0));
                break;
            default:
                DialogTaskbarProgress.ProgressState = TaskbarItemProgressState.None;
                DialogTaskbarProgress.ProgressValue = 0;
                break;
        }
    }

    private void DrawChunkBar(long totalSize, List<ChunkState> chunks)
    {
        ProgressChunkCanvas.Children.Clear();
        double width = ProgressChunkCanvas.ActualWidth;
        double height = ProgressChunkCanvas.ActualHeight;
        if (width <= 2 || height <= 2 || totalSize <= 0 || chunks.Count == 0)
            return;

        var dividerBrush = ThemeManager.IsDarkMode ? DarkDividerBrush : Brushes.White;

        for (int i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            double x0 = (double)c.Start / totalSize * width;
            double doneEnd = Math.Min(c.Current, c.End + 1);
            double fillX = doneEnd / totalSize * width;

            if (fillX > x0)
            {
                var rect = new Rectangle
                {
                    Width = Math.Max(1, fillX - x0),
                    Height = height,
                    Fill = ChunkPaletteBrushes[i % ChunkPaletteBrushes.Length]
                };
                Canvas.SetLeft(rect, x0);
                Canvas.SetTop(rect, 0);
                ProgressChunkCanvas.Children.Add(rect);
            }

            if (i > 0)
            {
                var line = new Line
                {
                    X1 = x0,
                    X2 = x0,
                    Y1 = 0,
                    Y2 = height,
                    Stroke = dividerBrush,
                    StrokeThickness = 1
                };
                ProgressChunkCanvas.Children.Add(line);
            }
        }
    }

    private void ProgressChunkCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_trackedTask is not null && CurrentMode == AddDownloadViewMode.Progress)
            DrawChunkBar(_trackedTask.TotalSize, _trackedTask.SnapshotChunks());
    }

    private void ToggleChunkDetails_Click(object sender, RoutedEventArgs e)
    {
        _isChunkDetailsExpanded = !_isChunkDetailsExpanded;
        ProgressChunkGrid.Visibility = _isChunkDetailsExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleChunkDetailsBtn.Content = _isChunkDetailsExpanded ? "隐藏分块详情" : "显示分块详情";
        if (_isChunkDetailsExpanded && _trackedTask is not null)
            ChunkDisplayRow.SyncCollection(_chunkRows, _trackedTask.SnapshotChunks());
    }

    public static bool ShouldCloseAfterOpen(bool closePopupAfterOpen, bool openedSuccessfully) =>
        closePopupAfterOpen && openedSuccessfully;

    private void PopupOnCompleteCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPopupCheckEvent)
            return;
        bool enabled = PopupOnCompleteCheck.IsChecked == true;
        _settings.PopupToTopOnComplete = enabled;
        _onPopupToTopChanged?.Invoke(enabled);
    }

    private void CloseAfterOpenCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPopupCheckEvent)
            return;
        bool enabled = CloseAfterOpenCheck.IsChecked == true;
        _settings.ClosePopupAfterOpen = enabled;
        _onCloseAfterOpenChanged?.Invoke(enabled);
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择下载保存目录",
            InitialDirectory = SaveDirBox.Text
        };
        if (dlg.ShowDialog() == true)
            SaveDirBox.Text = dlg.FolderName;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(this, "请输入有效的 HTTP / HTTPS 下载地址。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(ThreadsBox.Text.Trim(), out int threads) || threads < 1 || threads > 64)
        {
            MessageBox.Show(this, "线程数必须为 1 到 64 之间的整数。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DownloadUrl = url;
        SaveDirectory = SaveDirBox.Text.Trim();
        CustomFileName = string.IsNullOrWhiteSpace(FileNameBox.Text) ? null : FileNameBox.Text.Trim();
        ThreadCount = threads;
        StartImmediately = StartNowCheck.IsChecked == true;

        if (_onConfirm is null)
        {
            DialogResult = true;
            return;
        }

        var task = _onConfirm(this);
        if (task is null)
        {
            Close();
            return;
        }

        // 若用户取消勾选“添加后立即开始下载”且任务处于暂停态（类似 IDM 稍后下载），直接关闭对话框
        if (!StartImmediately && task.Status == DownloadStatus.Paused)
        {
            Close();
            return;
        }

        AttachTaskAndTrack(task);
    }

    private void CancelInput_Click(object sender, RoutedEventArgs e) => Close();

    private void HideToBackground_Click(object sender, RoutedEventArgs e) => Close();

    private void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (_trackedTask is null || _manager is null)
            return;

        if (_trackedTask.IsActive)
            _manager.PauseTask(_trackedTask);
        else if (_trackedTask.CanTogglePauseResume)
            _manager.StartOrQueueTask(_trackedTask);

        RefreshTrackedTaskUi();
    }

    private void StopAndClose_Click(object sender, RoutedEventArgs e)
    {
        if (_trackedTask is not null && _manager is not null && _trackedTask.IsActive)
            _manager.PauseTask(_trackedTask);
        Close();
    }

    private async void RefreshUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_trackedTask is null || _manager is null)
            return;

        string? clipUrl = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                var txt = Clipboard.GetText().Trim();
                if (Uri.TryCreate(txt, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    clipUrl = txt;
                }
            }
        }
        catch { }

        var dlg = new RefreshUrlWindow(_trackedTask, clipUrl) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            await _manager.RefreshTaskAddressAsync(
                _trackedTask,
                dlg.NewUrl,
                dlg.NewCookie,
                dlg.NewReferer,
                dlg.ResumeImmediately);
            RefreshTrackedTaskUi();
        }
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_trackedTask is null)
            return;
        if (!File.Exists(_trackedTask.FullPath))
        {
            MessageBox.Show(this, "文件不存在或已被移动。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(_trackedTask.FullPath) { UseShellExecute = true });
            if (ShouldCloseAfterOpen(_settings.ClosePopupAfterOpen, openedSuccessfully: true))
                Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件：\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_trackedTask is null)
            return;
        try
        {
            bool opened = false;
            if (File.Exists(_trackedTask.FullPath))
            {
                Process.Start("explorer.exe", $"/select,\"{_trackedTask.FullPath}\"");
                opened = true;
            }
            else if (Directory.Exists(_trackedTask.SaveDirectory))
            {
                Process.Start(new ProcessStartInfo(_trackedTask.SaveDirectory) { UseShellExecute = true });
                opened = true;
            }
            else
            {
                MessageBox.Show(this, "目标文件夹不存在或已被移动。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            if (ShouldCloseAfterOpen(_settings.ClosePopupAfterOpen, opened))
                Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开所在文件夹：\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void VerifyHash_Click(object sender, RoutedEventArgs e)
    {
        if (_trackedTask is null)
            return;
        if (!File.Exists(_trackedTask.FullPath))
        {
            MessageBox.Show(this, "文件不存在或已被移动，无法校验哈希。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new HashVerifyWindow(_trackedTask.FullPath) { Owner = this };
        dlg.ShowDialog();
    }

    private void CloseCompleted_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && CurrentMode is AddDownloadViewMode.Input or AddDownloadViewMode.Completed)
        {
            e.Handled = true;
            Close();
        }
    }
}
