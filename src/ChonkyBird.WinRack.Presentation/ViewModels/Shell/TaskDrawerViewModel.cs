using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Shell;

/// <summary>
/// Execution lifecycle state displayed by the bottom task output drawer.
/// </summary>
public enum TaskExecutionState
{
    /// <summary>
    /// No active or completed task is currently shown.
    /// </summary>
    Idle = 0,

    /// <summary>
    /// A supervised background task is currently executing.
    /// </summary>
    Running = 1,

    /// <summary>
    /// The latest task completed with success.
    /// </summary>
    Succeeded = 2,

    /// <summary>
    /// The latest task terminated with a structured failure.
    /// </summary>
    Failed = 3,

    /// <summary>
    /// The latest task was cancelled by user action or shutdown.
    /// </summary>
    Cancelled = 4,
}

/// <summary>
/// Single ANSI-stripped, secret-redacted log line shown inside <see cref="TaskDrawerViewModel"/>.
/// </summary>
/// <param name="TimestampUtc">Line emission timestamp in UTC.</param>
/// <param name="Text">Sanitized human-readable message text.</param>
/// <param name="IsError">Whether the line originated from <c>stderr</c>.</param>
public sealed record TaskLogEntry(
    DateTimeOffset TimestampUtc,
    string Text,
    bool IsError);

/// <summary>
/// Completed task execution snapshot stored in <see cref="TaskDrawerViewModel.RecentTasks"/> for post-run inspection.
/// </summary>
/// <param name="TaskId">Unique history entry identifier.</param>
/// <param name="Title">Task display title.</param>
/// <param name="CommandLine">Optional secret-redacted command line associated with the task.</param>
/// <param name="State">Final execution outcome state.</param>
/// <param name="StatusMessage">Localized status summary at completion.</param>
/// <param name="StartedAtUtc">Task start timestamp in UTC.</param>
/// <param name="CompletedAtUtc">Task completion timestamp in UTC.</param>
/// <param name="Logs">Captured sanitized log lines for this execution.</param>
public sealed record TaskHistoryItem(
    string TaskId,
    string Title,
    string? CommandLine,
    TaskExecutionState State,
    string StatusMessage,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<TaskLogEntry> Logs);

/// <summary>
/// Manages streaming command execution logs, bounded log retention, recent task history, user cancellation,
/// and deterministic shutdown drainage for the desktop bottom task drawer.
/// </summary>
public sealed partial class TaskDrawerViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Maximum number of log lines retained in the drawer ring buffer.
    /// </summary>
    public const int MaxLogEntries = 500;

    /// <summary>
    /// Maximum number of completed tasks retained in <see cref="RecentTasks"/>.
    /// </summary>
    public const int MaxHistoryEntries = 5;

    private readonly IUiDispatcher _uiDispatcher;
    private readonly IClipboardService _clipboardService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _taskSync = new();
    private readonly bool _isInitializing;
    private readonly List<TrackedWriteEntry> _trackedWrites = [];

    private CancellationTokenSource? _activeCts;
    private Task? _activeTaskExecution;
    private bool _disposed;

    private sealed record TrackedWriteEntry(
        CancellationTokenSource? CancellationSource,
        TaskCompletionSource Completion);

    private sealed class TrackedWriteScope(TaskDrawerViewModel owner, TrackedWriteEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseTrackedWrite(entry);
            }
        }
    }

    /// <summary>
    /// Initializes a new <see cref="TaskDrawerViewModel"/>.
    /// </summary>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="clipboardService">Clipboard abstraction for copying redacted logs.</param>
    /// <param name="errorCodeLocalizer">Error and resource localizer.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    public TaskDrawerViewModel(
        IUiDispatcher uiDispatcher,
        IClipboardService clipboardService,
        ErrorCodeLocalizer errorCodeLocalizer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ArgumentNullException.ThrowIfNull(clipboardService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);

        _uiDispatcher = uiDispatcher;
        _clipboardService = clipboardService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _timeProvider = timeProvider ?? TimeProvider.System;

        _isInitializing = true;
        TaskTitle = string.Empty;
        ActiveCommandLine = null;
        StatusMessage = string.Empty;
        State = TaskExecutionState.Idle;
        IsRunning = false;
        IsExpanded = false;
        IsVisible = false;
        LineCount = 0;
        HistoryCount = 0;
        SelectedHistoryTask = null;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the active or most recent task title.
    /// </summary>
    [ObservableProperty]
    public partial string TaskTitle { get; set; }

    /// <summary>
    /// Gets the optional secret-redacted command line associated with the displayed task.
    /// </summary>
    [ObservableProperty]
    public partial string? ActiveCommandLine { get; set; }

    /// <summary>
    /// Gets the localized status summary of the current or latest task.
    /// </summary>
    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    /// <summary>
    /// Gets the lifecycle state of the active or latest task.
    /// </summary>
    [ObservableProperty]
    public partial TaskExecutionState State { get; set; }

    /// <summary>
    /// Gets a value indicating whether a task is currently running.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the bottom log drawer is expanded.
    /// </summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>
    /// Gets a value indicating whether the drawer header bar is currently shown.
    /// </summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    /// <summary>
    /// Gets the count of log entries currently buffered in <see cref="LogEntries"/>.
    /// </summary>
    [ObservableProperty]
    public partial int LineCount { get; set; }

    /// <summary>
    /// Gets the count of completed task runs retained in <see cref="RecentTasks"/>.
    /// </summary>
    [ObservableProperty]
    public partial int HistoryCount { get; set; }

    /// <summary>
    /// Gets the currently inspected completed task entry from <see cref="RecentTasks"/>, if any.
    /// </summary>
    [ObservableProperty]
    public partial TaskHistoryItem? SelectedHistoryTask { get; set; }

    /// <summary>
    /// Gets the observable collection of sanitized task log lines.
    /// </summary>
    public ObservableCollection<TaskLogEntry> LogEntries { get; } = [];

    /// <summary>
    /// Gets up to <see cref="MaxHistoryEntries"/> recently completed task snapshots, ordered newest first.
    /// </summary>
    public ObservableCollection<TaskHistoryItem> RecentTasks { get; } = [];

    /// <summary>
    /// Gets a value indicating whether any drawer task or external lock-holding write operation is currently active.
    /// </summary>
    public bool HasActiveBlockingOperation
    {
        get
        {
            lock (_taskSync)
            {
                return IsRunning
                    || _activeTaskExecution is { IsCompleted: false }
                    || _trackedWrites.Count > 0;
            }
        }
    }

    /// <summary>
    /// Registers an in-flight background write operation outside the task drawer so window close checks
    /// and shutdown cancellation treat it identically to an active drawer task.
    /// </summary>
    /// <param name="cancellationSource">Optional cancellation source triggered if the user confirms closing mid-operation.</param>
    /// <returns>An <see cref="IDisposable"/> scope that removes the tracked operation upon completion.</returns>
    public IDisposable TrackWriteOperation(CancellationTokenSource? cancellationSource = null)
    {
        var entry = new TrackedWriteEntry(
            cancellationSource,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        lock (_taskSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _trackedWrites.Add(entry);
        }

        return new TrackedWriteScope(this, entry);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> while streaming sanitized stdout/stderr output lines to <see cref="LogEntries"/>.
    /// Concurrent invocations while a task is already active fail immediately with <see cref="WinRackErrorCode.LockBusy"/>.
    /// </summary>
    /// <param name="title">Display title shown in the task drawer header.</param>
    /// <param name="operation">Asynchronous task body receiving a streaming line handler and linked cancellation token.</param>
    /// <param name="externalCancellationToken">Caller cancellation token.</param>
    /// <returns>The task outcome.</returns>
    public Task<WinRackResult> RunTaskAsync(
        string title,
        Func<Action<ProcessOutputLine>, CancellationToken, Task<WinRackResult>> operation,
        CancellationToken externalCancellationToken = default)
        => RunTaskAsync(title, commandLine: null, operation, externalCancellationToken);

    /// <summary>
    /// Runs <paramref name="operation"/> with an optional redacted command line while streaming sanitized
    /// stdout/stderr output lines to <see cref="LogEntries"/> and recording a bounded history entry on completion.
    /// </summary>
    /// <param name="title">Display title shown in the task drawer header.</param>
    /// <param name="commandLine">Optional CLI command string (automatically redacted before storage).</param>
    /// <param name="operation">Asynchronous task body receiving a streaming line handler and linked cancellation token.</param>
    /// <param name="externalCancellationToken">Caller cancellation token.</param>
    /// <returns>The task outcome.</returns>
    public async Task<WinRackResult> RunTaskAsync(
        string title,
        string? commandLine,
        Func<Action<ProcessOutputLine>, CancellationToken, Task<WinRackResult>> operation,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(operation);

        var redactedCommandLine = string.IsNullOrWhiteSpace(commandLine)
            ? null
            : SensitiveDataRedactor.Redact(commandLine.Trim());
        var startedAtUtc = _timeProvider.GetUtcNow();

        CancellationTokenSource linkedCts;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_taskSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_activeTaskExecution is { IsCompleted: false })
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.LockBusy,
                    _errorCodeLocalizer.GetErrorMessage(WinRackErrorCode.LockBusy));
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken);
            _activeCts = linkedCts;
            _activeTaskExecution = completion.Task;
        }

        try
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                LogEntries.Clear();
                LineCount = 0;
                TaskTitle = title;
                ActiveCommandLine = redactedCommandLine;
                SelectedHistoryTask = null;
                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback("TaskDrawer_Running", "Running...");
                State = TaskExecutionState.Running;
                IsRunning = true;
                IsVisible = true;
                IsExpanded = true;
            }).ConfigureAwait(false);

            WinRackResult outcome;
            try
            {
                outcome = await operation(OnProcessOutputLine, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                outcome = WinRackResult.Fail(
                    WinRackErrorCode.Cancelled,
                    _errorCodeLocalizer.GetErrorMessage(WinRackErrorCode.Cancelled));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var failureOutcome = WinRackResult.Fail(
                    WinRackErrorCode.GeneralError,
                    SensitiveDataRedactor.Redact(ex.Message));
                ReleaseActiveCts(linkedCts);
                try
                {
                    await FinalizeTaskUiStateAsync(title, redactedCommandLine, startedAtUtc, failureOutcome).ConfigureAwait(false);
                }
                catch (Exception finalizeEx) when (finalizeEx is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                {
                    // Preserve the original task exception if the UI dispatcher rejects finalization.
                }

                throw;
            }

            ReleaseActiveCts(linkedCts);
            try
            {
                await FinalizeTaskUiStateAsync(title, redactedCommandLine, startedAtUtc, outcome).ConfigureAwait(false);
            }
            catch (Exception finalizeEx) when (finalizeEx is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
            {
                // Preserve completed task outcome if UI finalization cannot run during teardown.
            }

            return outcome;
        }
        finally
        {
            ReleaseActiveCts(linkedCts);
            completion.TrySetResult();
        }
    }

    /// <summary>
    /// Cancels any currently running task and waits up to <paramref name="timeout"/> for completion during window close.
    /// </summary>
    /// <param name="timeout">Maximum shutdown wait budget (e.g., 300 ms).</param>
    /// <returns><see langword="true"/> if no active task remains; <see langword="false"/> if shutdown timeout elapsed.</returns>
    public async Task<bool> CancelAndWaitForShutdownAsync(TimeSpan timeout)
    {
        var budget = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        List<CancellationTokenSource> cancelSources = [];
        List<Task> pendingTasks = [];
        lock (_taskSync)
        {
            if (_activeCts is not null)
            {
                cancelSources.Add(_activeCts);
            }

            if (_activeTaskExecution is { IsCompleted: false } running)
            {
                pendingTasks.Add(running);
            }

            foreach (var entry in _trackedWrites)
            {
                if (entry.CancellationSource is not null)
                {
                    cancelSources.Add(entry.CancellationSource);
                }

                if (!entry.Completion.Task.IsCompleted)
                {
                    pendingTasks.Add(entry.Completion.Task);
                }
            }
        }

        List<Task> cancelTasks = [];
        foreach (var cts in cancelSources)
        {
            try
            {
                var cancelTask = cts.CancelAsync();
                if (cancelTask.IsFaulted)
                {
                    _ = cancelTask.Exception;
                }
                else if (!cancelTask.IsCompleted)
                {
                    _ = cancelTask.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    cancelTasks.Add(cancelTask);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Operation finished concurrently or cancellation callback faulted; continue to drain check.
            }
        }

        if (cancelTasks.Count > 0)
        {
            var remainingCancelBudget = GetRemainingBudget(startedAt, budget);
            if (remainingCancelBudget > TimeSpan.Zero)
            {
                try
                {
                    await Task.WhenAll(cancelTasks).WaitAsync(remainingCancelBudget, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Continue with remaining shutdown budget so operation drain is still verified.
                }
            }
        }

        if (pendingTasks.Count == 0)
        {
            return true;
        }

        var remainingWaitBudget = GetRemainingBudget(startedAt, budget);
        if (remainingWaitBudget <= TimeSpan.Zero)
        {
            return pendingTasks.TrueForAll(static t => t.IsCompleted);
        }

        try
        {
            await Task.WhenAll(pendingTasks).WaitAsync(remainingWaitBudget, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return pendingTasks.TrueForAll(static t => t.IsCompleted);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_taskSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = _activeCts;
            _activeCts = null;
        }

        cts?.Dispose();
    }

    partial void OnIsRunningChanged(bool value)
    {
        if (!_isInitializing)
        {
            CancelCurrentTaskCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void CancelCurrentTask()
    {
        lock (_taskSync)
        {
            if (_disposed || _activeCts is null)
            {
                return;
            }

            try
            {
                _activeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Operation already completed concurrently.
            }
        }
    }

    [RelayCommand]
    private void ToggleExpanded()
        => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleDrawerVisibility()
    {
        if (IsVisible && IsExpanded)
        {
            IsExpanded = false;
            if (!IsRunning)
            {
                IsVisible = false;
            }

            return;
        }

        IsVisible = true;
        IsExpanded = true;
    }

    [RelayCommand]
    private void SelectHistoryTask(TaskHistoryItem? item)
    {
        if (item is null || IsRunning)
        {
            return;
        }

        SelectedHistoryTask = item;
        TaskTitle = item.Title;
        ActiveCommandLine = item.CommandLine;
        State = item.State;
        StatusMessage = item.StatusMessage;

        LogEntries.Clear();
        foreach (var entry in item.Logs)
        {
            LogEntries.Add(entry);
        }

        LineCount = LogEntries.Count;
        IsVisible = true;
        IsExpanded = true;
    }

    [RelayCommand]
    private void CloseDrawer()
    {
        IsExpanded = false;
        if (!IsRunning)
        {
            IsVisible = false;
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        LogEntries.Clear();
        LineCount = 0;
        if (!IsRunning)
        {
            StatusMessage = string.Empty;
        }
    }

    [RelayCommand]
    private void CopyLogs()
    {
        if (LogEntries.Count == 0)
        {
            return;
        }

        var builder = new StringBuilder();
        foreach (var entry in LogEntries)
        {
            var stamp = entry.TimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            builder.Append('[')
                .Append(stamp)
                .Append("] ")
                .AppendLine(entry.Text);
        }

        _clipboardService.SetText(builder.ToString().TrimEnd());
    }

    private void OnProcessOutputLine(ProcessOutputLine line)
    {
        if (_disposed || line is null)
        {
            return;
        }

        var stripped = AnsiLogParser.StripAnsi(line.Text);
        var redacted = SensitiveDataRedactor.Redact(stripped);
        var timestamp = _timeProvider.GetUtcNow();
        var entry = new TaskLogEntry(timestamp, redacted, line.IsStandardError);

        _ = _uiDispatcher.EnqueueAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            AppendBoundedEntry(entry);
        });
    }

    private void AppendBoundedEntry(TaskLogEntry entry)
    {
        while (LogEntries.Count >= MaxLogEntries)
        {
            LogEntries.RemoveAt(0);
        }

        LogEntries.Add(entry);
        LineCount = LogEntries.Count;
    }

    private Task FinalizeTaskUiStateAsync(
        string title,
        string? redactedCommandLine,
        DateTimeOffset startedAtUtc,
        WinRackResult outcome)
        => _uiDispatcher.EnqueueAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsRunning = false;
            if (outcome.IsSuccess)
            {
                State = TaskExecutionState.Succeeded;
                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback("TaskDrawer_Succeeded", "Completed");
            }
            else
            {
                outcome.TryGetFailure(out var failure);
                if (failure.Code == WinRackErrorCode.Cancelled)
                {
                    State = TaskExecutionState.Cancelled;
                    StatusMessage = _errorCodeLocalizer.GetErrorMessage(WinRackErrorCode.Cancelled);
                }
                else
                {
                    State = TaskExecutionState.Failed;
                    StatusMessage = _errorCodeLocalizer.FormatFailure(failure);
                }
            }

            var historyItem = new TaskHistoryItem(
                Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                title,
                redactedCommandLine,
                State,
                StatusMessage,
                startedAtUtc,
                _timeProvider.GetUtcNow(),
                [.. LogEntries]);

            RecentTasks.Insert(0, historyItem);
            while (RecentTasks.Count > MaxHistoryEntries)
            {
                RecentTasks.RemoveAt(RecentTasks.Count - 1);
            }

            HistoryCount = RecentTasks.Count;
            SelectedHistoryTask = historyItem;
        });

    private void ReleaseTrackedWrite(TrackedWriteEntry entry)
    {
        lock (_taskSync)
        {
            _trackedWrites.Remove(entry);
        }

        entry.Completion.TrySetResult();
    }

    private void ReleaseActiveCts(CancellationTokenSource linkedCts)
    {
        var shouldDispose = false;
        lock (_taskSync)
        {
            if (ReferenceEquals(_activeCts, linkedCts))
            {
                _activeCts = null;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            linkedCts.Dispose();
        }
    }

    private static TimeSpan GetRemainingBudget(long startedAt, TimeSpan budget)
    {
        var remaining = budget - System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}
