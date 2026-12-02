using Avalonia.Headless.XUnit;
using MyPowerTools.RemoteNotifications.Configuration;
using RemoteNotifications.Surface.Services;
using RemoteNotifications.Surface.ViewModels;
using Xunit;

namespace PersonalUx.Tests;

public sealed class PersonalUxNotificationSearchTests
{
    [AvaloniaTheory]
    [InlineData("Status(StatusCode=\"Cancelled\", Detail=\"\", DebugException=\"System.OperationCanceledException: The operation was canceled.\")", "Sync was canceled. Retry when you're ready.")]
    [InlineData("Status(StatusCode=\"Unavailable\", Detail=\"connection failed\")", "The notification service is temporarily unavailable. Try again shortly.")]
    [InlineData("System.InvalidOperationException: unexpected diagnostic", "Check the connection and try again.")]
    public async Task Failed_sync_keeps_diagnostics_in_collapsed_details(string diagnostic, string summary)
    {
        var snapshot = Snapshot();
        var vm = new RemoteNotificationsViewModel(snapshot, new MemoryStore(snapshot),
            new FailedPoller(diagnostic), new RemoteNotificationNoopToastPublisher(), new SettingsStore());

        await vm.PollAsync();

        Assert.True(vm.ShowSyncError);
        Assert.Equal(summary, vm.ErrorSummary);
        Assert.False(vm.IsErrorDetailsExpanded);
        vm.ToggleErrorDetailsCommand.Execute(null);
        Assert.True(vm.IsErrorDetailsExpanded);
        Assert.Contains(diagnostic, vm.TechnicalErrorDetails);
    }

    [AvaloniaFact]
    public async Task Canceled_manual_sync_releases_running_state()
    {
        using var cancellation = new CancellationTokenSource();
        var snapshot = Snapshot();
        var service = new ControlledService();
        var vm = new RemoteNotificationsViewModel(snapshot, new MemoryStore(snapshot),
            settingsStore: new SettingsStore(), serviceClient: service);
        var previousState = vm.ConnectionState;
        var poll = vm.PollAsync(cancellation.Token);
        cancellation.Cancel();
        service.Response.SetException(new IOException("Cancelled RPC"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        Assert.False(vm.IsPolling);
        Assert.Equal(previousState, vm.ConnectionState);
    }

    [AvaloniaFact]
    public async Task Detached_observer_cannot_publish_late_transport_failure()
    {
        var snapshot = Snapshot();
        var service = new ControlledService();
        var vm = new RemoteNotificationsViewModel(snapshot, new MemoryStore(snapshot),
            settingsStore: new SettingsStore(), serviceClient: service);
        vm.Activate();
        var old = service.Response;
        vm.Deactivate();
        service.Response = new();
        vm.Activate();
        old.SetException(new IOException("Cancelled RPC"));
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        Assert.DoesNotContain("Cancelled RPC", vm.LastError);
        vm.Deactivate();
        service.Response.SetCanceled();
    }

    private sealed class ControlledService : IRemoteNotificationsServiceClient
    {
        public TaskCompletionSource<RemoteNotificationsServiceState> Response { get; set; } = new();
        public Task<RemoteNotificationsServiceState> GetStateAsync(CancellationToken cancellationToken = default) => Response.Task;
        public Task<RemoteNotificationsServiceState> PollAsync(CancellationToken cancellationToken = default) => Response.Task;
    }

    private sealed class FailedPoller(string diagnostic) : IRemoteNotificationPoller
    {
        public Task<RemoteNotificationPullResult> PullAsync(string since, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteNotificationPullResult("error", [], diagnostic));
    }

    [AvaloniaFact]
    public void Global_search_includes_other_labels_and_tasks_without_losing_the_original_filter()
    {
        var snapshot = Snapshot();
        var store = new MemoryStore(snapshot);
        var vm = Create(snapshot, store);
        var collection = vm.VisibleMessages;
        vm.OpenSearch();
        vm.SearchQuery = "build";
        Assert.Single(vm.VisibleMessages);
        vm.SearchAllNotifications = true;
        Assert.Equal(3, vm.VisibleMessages.Count);
        Assert.Same(collection, vm.VisibleMessages);
        Assert.Equal("alpha", vm.FilterLabel);
        Assert.Equal("All labels and Claude Task", vm.SearchScopeText);
        vm.CloseSearch();
        Assert.Single(vm.VisibleMessages);
        Assert.Equal("alpha", vm.FilterLabel);
        Assert.False(vm.SearchAllNotifications);
        Assert.Equal(0, store.FilterWrites);
    }

    [AvaloniaFact]
    public void Closing_global_search_returns_to_the_task_page_and_blank_search_keeps_scope()
    {
        var snapshot = Snapshot();
        var vm = Create(snapshot, new MemoryStore(snapshot));
        vm.ShowClaudeTaskCommand.Execute(null);
        Assert.Single(vm.VisibleMessages);
        vm.SearchAllNotifications = true;
        Assert.Single(vm.VisibleMessages);
        vm.SearchQuery = "build";
        Assert.Equal(3, vm.VisibleMessages.Count);
        vm.CloseSearch();
        Assert.True(vm.IsClaudeTaskVisible);
        Assert.Single(vm.VisibleMessages);
        Assert.Equal(RemoteNotificationsViewModel.ClaudeTaskLabel, vm.VisibleMessages[0].Label);
    }

    private static RemoteNotificationsSnapshot Snapshot() => new(
        [new("1", "default", "[alpha] build passed", "", "2026-09-05 10:00:00"),
         new("2", "default", "[beta] build passed", "", "2026-09-05 10:01:00"),
         new("3", "default", "[Claude Task] build passed", "", "2026-09-05 10:02:00"),
         new("4", "default", "[CHRS 健康] build passed", "", "2026-09-05 10:03:00", ContentKind: "system_health")],
        ["alpha", "beta", "Claude Task"], "alpha", false);

    private static RemoteNotificationsViewModel Create(RemoteNotificationsSnapshot snapshot, MemoryStore store) => new(
        snapshot, store, new RemoteNotificationNoopPoller(), new RemoteNotificationNoopToastPublisher(), new SettingsStore());

    private sealed class SettingsStore : IRemoteNotificationSettingsStore
    {
        public string SettingsPath => "unused";
        public RemoteNotificationSettings Load() => RemoteNotificationSettings.Default;
        public void Save(RemoteNotificationSettings settings) { }
    }

    private sealed class MemoryStore(RemoteNotificationsSnapshot snapshot) : IRemoteNotificationsStore
    {
        public int FilterWrites { get; private set; }
        public RemoteNotificationsSnapshot Load() => snapshot;
        public void SaveMessages(IReadOnlyList<RemoteNotificationRecord> messagesOldestFirst) { }
        public void SaveFilter(string? label) => FilterWrites++;
        public void SaveKnownLabels(IReadOnlyList<string> labels) { }
        public void SavePersistentWindowsToasts(bool enabled) { }
        public void ClearMessages() { }
    }
}
