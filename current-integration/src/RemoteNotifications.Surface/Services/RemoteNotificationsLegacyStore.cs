using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using Microsoft.Win32;
using MyPowerTools.RemoteNotifications.Configuration;

namespace RemoteNotifications.Surface.Services;

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
sealed record RemoteNotificationRecord(
    string Id,
    string Channel,
    string Message,
    string Icon,
    string Timestamp,
    string ServerTimestamp = "",
    string SessionId = "",
    string SessionName = "",
    string SourceClient = "",
    string SourceEventId = "",
    string SourceMessageId = "",
    string ContentKind = "",
    string StopReason = "");

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
sealed record RemoteNotificationsSnapshot(
    IReadOnlyList<RemoteNotificationRecord> MessagesOldestFirst,
    IReadOnlyList<string> KnownLabels,
    string? FilterLabel,
    bool PersistentWindowsToasts,
    IReadOnlyList<string>? SeenMessageIds = null);

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
sealed record RemoteNotificationPullResult(
    string State,
    IReadOnlyList<RemoteNotificationRecord> Notifications,
    string Error)
{
    public bool IsSuccess => State is "ok" or "idle";
}

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
interface IRemoteNotificationsStore
{
    RemoteNotificationsSnapshot Load();
    void SaveMessages(IReadOnlyList<RemoteNotificationRecord> messagesOldestFirst);
    void SaveFilter(string? label);
    void SaveKnownLabels(IReadOnlyList<string> labels);
    void SavePersistentWindowsToasts(bool enabled);
    void SaveSeenMessageIds(IReadOnlyList<string> messageIdsOldestFirst)
    {
    }
    void ClearMessages();
}

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
interface IRemoteNotificationPoller
{
    Task<RemoteNotificationPullResult> PullAsync(string since, CancellationToken cancellationToken = default);
}

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
sealed class RemoteNotificationNoopPoller : IRemoteNotificationPoller
{
    public Task<RemoteNotificationPullResult> PullAsync(string since, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new RemoteNotificationPullResult("idle", [], ""));
    }
}

#if ANDROID_TOOLS_ADAPTER
internal
#else
public
#endif
sealed class RemoteNotificationsLegacyStore : IRemoteNotificationsStore
{
    public const string DefaultChannel = "default";
    public const string FilterAll = "__all__";
    public const string ClaudeTaskLabel = "Claude Task";
    public const string TaskCompletedText = "Task completed";
    public const string QuotedRequestReferenceHeading = "For reference";
    public const int MaximumMessages = 500;
    public const int MaximumRecentHashes = 200;
    public const int MaximumSeenMessageIds = 5000;
    public const int ClaudeDuplicateWindowMinutes = 15;
    public const string CodexCampaignCallbackMarker = "[AutoDroid Campaign callback subagent]";

    // Exact source identities confirmed from Claude's explicit task-notification
    // ancestry.  This one-time compatibility set repairs records written before
    // the sender carried content_kind=agent_internal.
    private static readonly IReadOnlySet<string> HistoricalClaudeInternalEventIds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "d814dbaf-30a9-4fb4-a009-c0b178a39b39",
            "6c132e39-35af-4b8e-b5b1-269f78853985",
            "d3ff8b80-ad87-4dee-bc19-0429a8e15912",
            "6e2820e0-2a3e-48f3-a489-8b1c25a9d875",
            "8d2da7e9-e2e0-4308-a99e-9d98e1c3abd2",
            "038a6a87-8162-4f66-96d7-7b4d46ebf12d",
            "7235671c-a2e9-4716-8806-3938c401c2a8",
        };

    private const string RegistryPath = @"Software\AndroidTools\Page1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IRemoteNotificationSettingsStore _settingsStore;
    private readonly string? _statePath;
    private readonly bool _importLegacyRegistry;
    // One bounded inbox snapshot per store; the file remains authoritative across processes.
    private sealed record CachedInbox(RemoteNotificationsSnapshot Snapshot, (DateTime LastWriteUtc, long Length) Stamp);
    private CachedInbox? _cachedInbox;

    private (DateTime LastWriteUtc, long Length) HistoryStamp()
    {
        var file = new FileInfo(_statePath!);
        return (file.LastWriteTimeUtc, file.Length);
    }

    public RemoteNotificationsLegacyStore(
        IRemoteNotificationSettingsStore? settingsStore = null,
        string? dataRoot = null)
    {
        _settingsStore = settingsStore ?? new RemoteNotificationSettingsStore();
        var resolvedDataRoot = string.IsNullOrWhiteSpace(dataRoot)
            ? Environment.GetEnvironmentVariable("MPT_TOOL_DATA_ROOT")
            : dataRoot;
        _statePath = string.IsNullOrWhiteSpace(resolvedDataRoot)
            ? null
            : Path.Combine(
                Path.GetFullPath(Environment.ExpandEnvironmentVariables(resolvedDataRoot)),
                "history.json");
        _importLegacyRegistry = !string.Equals(
            Environment.GetEnvironmentVariable("MPT_REMOTE_NOTIFICATIONS_SKIP_LEGACY_IMPORT"),
            "1",
            StringComparison.Ordinal);
    }

    public RemoteNotificationsSnapshot Load()
    {
        var productSettings = _settingsStore.Load();
        if (_statePath is not null)
        {
            // An unchanged immutable snapshot does not need an OS mutex. The
            // writer invalidates local state before writing; other processes are
            // detected by file metadata before this fast path is used.
            var cached = Volatile.Read(ref _cachedInbox);
            if (cached is not null && File.Exists(_statePath) && cached.Stamp == HistoryStamp() &&
                cached.Snapshot.PersistentWindowsToasts == productSettings.KeepWindowsBanners)
                return cached.Snapshot;
            return WithFileLock(() =>
            {
                if (File.Exists(_statePath))
                {
                    var state = ReadFileStateUnsafe();
                    var before = state.Messages;
                    var beforeSeen = state.SeenMessageIds.ToArray();
                    state.Messages = CleanupClaudeStopNoise(state.Messages).ToList();
                    state.SeenMessageIds = MergeSeenIds(state.SeenMessageIds, state.Messages);
                    if (!state.Messages.SequenceEqual(before) ||
                        !state.SeenMessageIds.SequenceEqual(beforeSeen))
                    {
                        state.KnownLabels = LabelsFor(state.Messages);
                        WriteFileStateUnsafe(state);
                    }
                    var snapshot = ToSnapshot(state, productSettings.KeepWindowsBanners);
                    Volatile.Write(ref _cachedInbox, new CachedInbox(snapshot, HistoryStamp()));
                    return snapshot;
                }

                var imported = _importLegacyRegistry
                    ? LoadRegistry(productSettings)
                    : new RemoteNotificationsSnapshot([], [], null, productSettings.KeepWindowsBanners, []);
                var cleanedMessages = CleanupClaudeStopNoise(imported.MessagesOldestFirst)
                    .Where(message => !message.Id.StartsWith("test-inject-", StringComparison.Ordinal))
                    .ToArray();
                var cleanedLabels = cleanedMessages
                    .Select(message => ExtractLabel(message.Message))
                    .Reverse()
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var cleaned = imported with
                {
                    MessagesOldestFirst = cleanedMessages,
                    KnownLabels = cleanedLabels,
                    SeenMessageIds = MergeSeenIds(imported.SeenMessageIds ?? [], cleanedMessages)
                };
                WriteFileStateUnsafe(FromSnapshot(cleaned));
                return cleaned;
            });
        }

        return LoadRegistry(productSettings);
    }

    private RemoteNotificationsSnapshot LoadRegistry(RemoteNotificationSettings productSettings)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new RemoteNotificationsSnapshot([], [], null, productSettings.KeepWindowsBanners, []);
        }

        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
        if (key is null)
        {
            return new RemoteNotificationsSnapshot([], [], null, productSettings.KeepWindowsBanners, []);
        }

        var messages = CleanupClaudeStopNoise(ParseMessages(ReadText(key.GetValue("messages"))));
        var knownLabels = ReadText(key.GetValue("known_labels"))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Page1 replays the oldest-first history and moves the latest active
        // session to the front. Reproduce that ordering even when known_labels
        // came from an older build.
        foreach (var message in messages)
        {
            var label = ExtractLabel(message.Message);
            knownLabels.Remove(label);
            knownLabels.Insert(0, label);
        }

        var savedFilter = ReadText(key.GetValue("filter_label"));
        var filter = string.IsNullOrWhiteSpace(savedFilter) ||
                     string.Equals(savedFilter, FilterAll, StringComparison.Ordinal)
            ? null
            : savedFilter;
        var legacyPersistent = ParseBoolean(key.GetValue("windows_toast_reminder"));
        if (!File.Exists(_settingsStore.SettingsPath) && legacyPersistent)
        {
            productSettings = productSettings with { KeepWindowsBanners = true };
            _settingsStore.Save(productSettings);
        }
        var persistent = productSettings.KeepWindowsBanners;
        var seen = ParseStringList(ReadText(key.GetValue("seen_message_ids")))
            .TakeLast(MaximumSeenMessageIds)
            .ToList();
        foreach (var recent in ParseStringList(ReadText(key.GetValue("recent_hashes"))).TakeLast(MaximumRecentHashes))
        {
            Remember(seen, recent, MaximumSeenMessageIds);
        }
        foreach (var message in messages)
        {
            Remember(seen, StableId(message), MaximumSeenMessageIds);
            Remember(seen, FallbackId(message), MaximumSeenMessageIds);
        }

        return new RemoteNotificationsSnapshot(messages, knownLabels, filter, persistent, seen);
    }

    public void SaveMessages(IReadOnlyList<RemoteNotificationRecord> messagesOldestFirst)
    {
        if (_statePath is not null)
        {
            WithFileLock(() =>
            {
                var state = ReadFileStateUnsafe();
                state.Messages = CleanupClaudeStopNoise(messagesOldestFirst)
                    .TakeLast(MaximumMessages)
                    .ToList();
                state.SeenMessageIds = MergeSeenIds(state.SeenMessageIds, state.Messages);
                WriteFileStateUnsafe(state);
            });
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var collapsed = CleanupClaudeStopNoise(messagesOldestFirst);
        var retained = collapsed.Count <= MaximumMessages
            ? collapsed
            : collapsed.Skip(collapsed.Count - MaximumMessages).ToArray();
        var payload = retained.Select(message => new PersistedNotification
        {
            Id = message.Id,
            Channel = message.Channel,
            Message = message.Message,
            Icon = message.Icon,
            Timestamp = message.Timestamp,
            ServerTimestamp = message.ServerTimestamp,
            SessionId = message.SessionId,
            SessionName = message.SessionName,
            SourceClient = message.SourceClient,
            SourceEventId = message.SourceEventId,
            SourceMessageId = message.SourceMessageId,
            ContentKind = message.ContentKind,
            StopReason = message.StopReason
        }).ToArray();

        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
        key.SetValue("messages", JsonSerializer.Serialize(payload, JsonOptions), RegistryValueKind.String);

        var recent = ParseStringList(ReadText(key.GetValue("recent_hashes")));
        var seen = ParseStringList(ReadText(key.GetValue("seen_message_ids")));
        foreach (var message in retained)
        {
            Remember(recent, StableId(message), MaximumRecentHashes);
            Remember(seen, StableId(message), MaximumSeenMessageIds);
            Remember(recent, FallbackId(message), MaximumRecentHashes);
            Remember(seen, FallbackId(message), MaximumSeenMessageIds);
        }

        key.SetValue("recent_hashes", JsonSerializer.Serialize(recent), RegistryValueKind.String);
        key.SetValue("seen_message_ids", JsonSerializer.Serialize(seen), RegistryValueKind.String);
    }

    public void SaveFilter(string? label)
    {
        if (_statePath is not null)
        {
            WithFileLock(() =>
            {
                var state = ReadFileStateUnsafe();
                state.FilterLabel = string.IsNullOrWhiteSpace(label) ? null : label;
                WriteFileStateUnsafe(state);
            });
            return;
        }
        WriteString("filter_label", string.IsNullOrWhiteSpace(label) ? FilterAll : label);
    }

    public void SaveKnownLabels(IReadOnlyList<string> labels)
    {
        if (_statePath is not null)
        {
            WithFileLock(() =>
            {
                var state = ReadFileStateUnsafe();
                state.KnownLabels = labels.Distinct(StringComparer.Ordinal).ToList();
                WriteFileStateUnsafe(state);
            });
            return;
        }
        WriteString("known_labels", string.Join(',', labels));
    }

    public void SavePersistentWindowsToasts(bool enabled)
    {
        var settings = _settingsStore.Load() with { KeepWindowsBanners = enabled };
        _settingsStore.Save(settings);
        if (_statePath is null)
        {
            WriteString("windows_toast_reminder", enabled ? "true" : "false");
        }
    }

    public void SaveSeenMessageIds(IReadOnlyList<string> messageIdsOldestFirst)
    {
        if (_statePath is not null)
        {
            WithFileLock(() =>
            {
                var state = ReadFileStateUnsafe();
                state.SeenMessageIds = messageIdsOldestFirst
                    .Where(messageId => !string.IsNullOrWhiteSpace(messageId))
                    .Distinct(StringComparer.Ordinal)
                    .TakeLast(MaximumSeenMessageIds)
                    .ToList();
                WriteFileStateUnsafe(state);
            });
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var seen = new List<string>();
        foreach (var messageId in messageIdsOldestFirst.TakeLast(MaximumSeenMessageIds))
        {
            Remember(seen, messageId, MaximumSeenMessageIds);
        }

        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
        key.SetValue("seen_message_ids", JsonSerializer.Serialize(seen), RegistryValueKind.String);
        key.SetValue(
            "recent_hashes",
            JsonSerializer.Serialize(seen.TakeLast(MaximumRecentHashes)),
            RegistryValueKind.String);
    }

    public void ClearMessages()
    {
        if (_statePath is not null)
        {
            WithFileLock(() =>
            {
                var state = ReadFileStateUnsafe();
                state.Messages.Clear();
                WriteFileStateUnsafe(state);
            });
            return;
        }
        WriteString("messages", "[]");
    }

    private T WithFileLock<T>(Func<T> action)
    {
        var mutexName = $"Local\\MyPowerTools.RemoteNotifications.{Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(_statePath!)))[..24]}";
        using var mutex = new Mutex(false, mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                throw new TimeoutException("Remote notification history is busy.");
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private void WithFileLock(Action action) => WithFileLock(() =>
    {
        action();
        return true;
    });

    private PersistedState ReadFileStateUnsafe()
    {
        if (!File.Exists(_statePath))
        {
            return new PersistedState();
        }

        try
        {
            var state = JsonSerializer.Deserialize<PersistedState>(
                File.ReadAllText(_statePath),
                JsonOptions) ?? new PersistedState();
            state.Messages ??= [];
            state.Messages.RemoveAll(message => message is null || string.IsNullOrWhiteSpace(message.Message));
            for (var i = 0; i < state.Messages.Count; i++)
            {
                var message = state.Messages[i];
                if (message.Id is not null && message.Channel is not null && message.Icon is not null &&
                    message.Timestamp is not null && message.ServerTimestamp is not null && message.SessionId is not null &&
                    message.SessionName is not null && message.SourceClient is not null && message.SourceEventId is not null &&
                    message.SourceMessageId is not null && message.ContentKind is not null && message.StopReason is not null)
                    continue;
                state.Messages[i] = message with
                {
                    Id = message.Id ?? "", Channel = message.Channel ?? "", Icon = message.Icon ?? "",
                    Timestamp = message.Timestamp ?? "", ServerTimestamp = message.ServerTimestamp ?? "",
                    SessionId = message.SessionId ?? "", SessionName = message.SessionName ?? "",
                    SourceClient = message.SourceClient ?? "", SourceEventId = message.SourceEventId ?? "",
                    SourceMessageId = message.SourceMessageId ?? "", ContentKind = message.ContentKind ?? "",
                    StopReason = message.StopReason ?? ""
                };
            }
            state.KnownLabels ??= [];
            state.SeenMessageIds ??= [];
            return state;
        }
        catch (JsonException)
        {
            return new PersistedState();
        }
    }

    private void WriteFileStateUnsafe(PersistedState state)
    {
        Volatile.Write(ref _cachedInbox, null);
        var statePath = _statePath
            ?? throw new InvalidOperationException("Remote notification history path is unavailable.");
        var directory = Path.GetDirectoryName(statePath)
            ?? throw new InvalidOperationException("Remote notification history directory is invalid.");
        Directory.CreateDirectory(directory);
        var temporary = $"{statePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(temporary, statePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static PersistedState FromSnapshot(RemoteNotificationsSnapshot snapshot) => new()
    {
        Messages = snapshot.MessagesOldestFirst.TakeLast(MaximumMessages).ToList(),
        KnownLabels = snapshot.KnownLabels.Distinct(StringComparer.Ordinal).ToList(),
        FilterLabel = snapshot.FilterLabel,
        SeenMessageIds = (snapshot.SeenMessageIds ?? [])
            .Distinct(StringComparer.Ordinal)
            .TakeLast(MaximumSeenMessageIds)
            .ToList()
    };

    /// <summary>
    /// Extends the persisted seen-id ring with the ids of the retained
    /// messages. Ids that were already remembered stay in the ring even when
    /// their message was merged, filtered or trimmed out of the visible
    /// history, so those records never toast a second time.
    /// </summary>
    private static List<string> MergeSeenIds(
        IEnumerable<string> knownMessageIds,
        IEnumerable<RemoteNotificationRecord> messages)
    {
        var seen = knownMessageIds
            .Where(messageId => !string.IsNullOrWhiteSpace(messageId))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(MaximumSeenMessageIds)
            .ToList();
        foreach (var message in messages)
        {
            Remember(seen, StableId(message), MaximumSeenMessageIds);
            Remember(seen, FallbackId(message), MaximumSeenMessageIds);
        }

        return seen;
    }

    private static RemoteNotificationsSnapshot ToSnapshot(PersistedState state, bool persistent)
    {
        var messages = CleanupClaudeStopNoise(state.Messages)
            .Where(message => !string.IsNullOrWhiteSpace(message.Message))
            .TakeLast(MaximumMessages)
            .ToArray();
        var labels = state.KnownLabels
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var message in messages)
        {
            var label = ExtractLabel(message.Message);
            labels.Remove(label);
            labels.Insert(0, label);
        }

        var seen = state.SeenMessageIds
            .Where(messageId => !string.IsNullOrWhiteSpace(messageId))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(MaximumSeenMessageIds)
            .ToList();
        foreach (var message in messages)
        {
            Remember(seen, StableId(message), MaximumSeenMessageIds);
            Remember(seen, FallbackId(message), MaximumSeenMessageIds);
        }
        return new RemoteNotificationsSnapshot(messages, labels, state.FilterLabel, persistent, seen);
    }

    /// <summary>
    /// Removes the burst produced when Claude Stop hooks replay one assistant
    /// snapshot while a tool turn is still active.  Identity-aware sender
    /// records are deduped by source event; legacy records use the stable
    /// session/body tuple and a short time window so repeated notifications
    /// from unrelated days remain visible.
    /// </summary>
    public static IReadOnlyList<RemoteNotificationRecord> CollapseClaudeStopDuplicates(
        IReadOnlyList<RemoteNotificationRecord> messagesOldestFirst)
    {
        if (messagesOldestFirst.Count < 2)
        {
            return messagesOldestFirst;
        }

        var kept = new List<RemoteNotificationRecord>(messagesOldestFirst.Count);
        var recent = new Dictionary<string, (int Index, DateTimeOffset Time)>(StringComparer.Ordinal);
        foreach (var message in messagesOldestFirst)
        {
            if (!TryClaudeDuplicateKey(message, out var key) ||
                !TryNotificationTime(message, out var timestamp))
            {
                kept.Add(message);
                continue;
            }

            if (recent.TryGetValue(key, out var previous) &&
                timestamp >= previous.Time &&
                timestamp - previous.Time <= TimeSpan.FromMinutes(ClaudeDuplicateWindowMinutes))
            {
                kept[previous.Index] = message;
                recent[key] = (previous.Index, timestamp);
                continue;
            }

            recent[key] = (kept.Count, timestamp);
            kept.Add(message);
        }

        return kept
            .OrderBy(message => TryNotificationTime(message, out var time) ? time : DateTimeOffset.MinValue)
            .ToArray();
    }

    /// <summary>
    /// Removes records carrying the sender's explicit agent-internal content
    /// kind, plus the exact pre-metadata event identities above.
    /// </summary>
    public static IReadOnlyList<RemoteNotificationRecord> CleanupClaudeStopNoise(
        IReadOnlyList<RemoteNotificationRecord> messagesOldestFirst)
    {
        var cleaned = new List<RemoteNotificationRecord>(messagesOldestFirst.Count);
        foreach (var message in CollapseClaudeStopDuplicates(messagesOldestFirst))
        {
            if (IsInternalAgentCommunication(message) ||
                IsHistoricalClaudeInternalEvent(message) ||
                IsHistoricalCodexInternalCallback(message))
            {
                continue;
            }
            cleaned.Add(message);
        }

        return MergeTaskCompletedRecords(cleaned);
    }

    /// <summary>
    /// Completion-only Claude/Cursor hook records still produce one banner,
    /// yet they carry no conversational content for the inbox. Attach that
    /// status to the nearest reply in the same session, preferring an earlier
    /// reply, and keep the event out of the card list. Seen IDs are tracked by
    /// the caller, so a merged event remains one-shot for banner delivery.
    /// </summary>
    public static IReadOnlyList<RemoteNotificationRecord> MergeTaskCompletedRecords(
        IReadOnlyList<RemoteNotificationRecord> messagesOldestFirst)
    {
        if (messagesOldestFirst.Count == 0)
        {
            return messagesOldestFirst;
        }

        var indexed = messagesOldestFirst
            .Select((record, index) => (Record: record, Index: index))
            .ToArray();
        var replies = indexed
            .Where(entry => !IsTaskCompletedRecord(entry.Record))
            .ToArray();
        var completionForReply = new Dictionary<int, RemoteNotificationRecord>();

        foreach (var entry in indexed.Where(entry => IsTaskCompletedRecord(entry.Record)))
        {
            var sessionId = entry.Record.SessionId?.Trim() ?? "";
            if (sessionId.Length == 0)
            {
                // The event still reaches the banner path, but it has no
                // stable conversation owner for inbox attachment.
                continue;
            }

            var target = replies.LastOrDefault(candidate =>
                candidate.Index < entry.Index &&
                string.Equals(candidate.Record.SessionId?.Trim(), sessionId, StringComparison.Ordinal));
            if (target.Record is null)
            {
                target = replies.FirstOrDefault(candidate =>
                    candidate.Index > entry.Index &&
                    string.Equals(candidate.Record.SessionId?.Trim(), sessionId, StringComparison.Ordinal));
            }
            if (target.Record is not null)
            {
                completionForReply[target.Index] = entry.Record;
            }
        }

        return replies
            .Select(entry =>
            {
                if (!completionForReply.TryGetValue(entry.Index, out var completion))
                {
                    return entry.Record;
                }

                return entry.Record with
                {
                    Message = AppendTaskCompleted(entry.Record.Message),
                    Timestamp = string.IsNullOrWhiteSpace(completion.Timestamp)
                        ? entry.Record.Timestamp
                        : completion.Timestamp,
                    ServerTimestamp = string.IsNullOrWhiteSpace(completion.ServerTimestamp)
                        ? entry.Record.ServerTimestamp
                        : completion.ServerTimestamp
                };
            })
            .ToArray();
    }

    public static bool IsTaskCompletedRecord(RemoteNotificationRecord message)
    {
        var source = message.SourceClient?.Trim() ?? "";
        var icon = message.Icon?.Trim() ?? "";
        var isClaudeFamily = source.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
                             source.Equals("cursor", StringComparison.OrdinalIgnoreCase) ||
                             icon.Equals("claude", StringComparison.OrdinalIgnoreCase) ||
                             icon.Equals("cursor", StringComparison.OrdinalIgnoreCase);
        if (!isClaudeFamily)
        {
            return false;
        }

        var body = StripLeadingQuotedRequest(message.Message ?? "").Trim();
        var label = ExtractLabel(body);
        if (!string.Equals(label, "(unlabeled)", StringComparison.Ordinal) &&
            body.StartsWith($"[{label}]", StringComparison.Ordinal))
        {
            body = body[(label.Length + 2)..].TrimStart();
        }

        return body.Equals(TaskCompletedText, StringComparison.OrdinalIgnoreCase) ||
               body.Equals($"{TaskCompletedText}.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Use the sender-declared content kind for agent-internal turns.</summary>
    public static bool IsInternalAgentCommunication(RemoteNotificationRecord message)
    {
        var kind = message.ContentKind?.Trim() ?? "";
        return kind.Equals("agent_internal", StringComparison.OrdinalIgnoreCase) ||
               kind.Equals("claude_agent_internal", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSystemHealthRecord(RemoteNotificationRecord message)
    {
        if (string.Equals(message.ContentKind?.Trim(), "system_health", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(message.SourceClient?.Trim(), "chris-health", StringComparison.OrdinalIgnoreCase) &&
               (message.Message?.TrimStart().StartsWith("[CHRS 健康", StringComparison.Ordinal) ?? false);
    }

    public static bool IsHistoricalClaudeInternalEvent(RemoteNotificationRecord message)
    {
        return string.Equals(message.SourceClient?.Trim(), "claude", StringComparison.OrdinalIgnoreCase) &&
               HistoricalClaudeInternalEventIds.Contains(message.SourceEventId?.Trim() ?? "");
    }

    /// <summary>
    /// Identifies the provider-authored marker carried by historical Codex
    /// campaign callback rollouts that reached clients before sender-side
    /// thread-source filtering was deployed.
    /// </summary>
    public static bool IsHistoricalCodexInternalCallback(RemoteNotificationRecord message)
    {
        return message.Message?.Contains(CodexCampaignCallbackMarker, StringComparison.Ordinal) ?? false;
    }

    private static string AppendTaskCompleted(string message)
    {
        var parts = SplitQuotedRequest(message);
        var reply = parts.ReplyBody.TrimEnd();
        if (reply.Length == 0 ||
            reply.EndsWith(TaskCompletedText, StringComparison.OrdinalIgnoreCase))
        {
            return AttachQuotedRequest(reply, parts.QuotedRequest);
        }

        return AttachQuotedRequest($"{reply}\n\n{TaskCompletedText}", parts.QuotedRequest);
    }

    private static bool TryClaudeDuplicateKey(RemoteNotificationRecord message, out string key)
    {
        var source = message.SourceClient.Trim().ToLowerInvariant();
        var icon = message.Icon.Trim().ToLowerInvariant();
        if (!string.Equals(source, "claude", StringComparison.Ordinal) &&
            !string.Equals(icon, "claude", StringComparison.Ordinal))
        {
            key = "";
            return false;
        }
        if (string.IsNullOrWhiteSpace(message.SessionId))
        {
            key = "";
            return false;
        }

        var body = StripLeadingQuotedRequest(message.Message ?? "").Trim();
        var label = ExtractLabel(body);
        if (!string.Equals(label, "(unlabeled)", StringComparison.Ordinal) &&
            body.StartsWith($"[{label}]", StringComparison.Ordinal))
        {
            body = body[(label.Length + 2)..].TrimStart();
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            key = "";
            return false;
        }
        key = $"{message.SessionId.Trim()}\0{body}";
        return true;
    }

    private static bool TryNotificationTime(RemoteNotificationRecord message, out DateTimeOffset timestamp)
    {
        return DateTimeOffset.TryParse(
            string.IsNullOrWhiteSpace(message.ServerTimestamp) ? message.Timestamp : message.ServerTimestamp,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    private static List<string> LabelsFor(IEnumerable<RemoteNotificationRecord> messages)
    {
        return messages
            .Select(message => ExtractLabel(message.Message))
            .Reverse()
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static string ExtractLabel(string message)
    {
        if (!string.IsNullOrEmpty(message))
        {
            var openingBracket = message.IndexOf('[');
            while (openingBracket >= 0)
            {
                var isLineStart = openingBracket == 0
                    || message[openingBracket - 1] == '\n'
                    || message[openingBracket - 1] == '\r';
                if (isLineStart)
                {
                    var closingBracket = message.IndexOf(']', openingBracket + 1);
                    if (closingBracket > openingBracket + 1)
                    {
                        return message[(openingBracket + 1)..closingBracket];
                    }
                }
                openingBracket = message.IndexOf('[', openingBracket + 1);
            }
        }

        return "(unlabeled)";
    }

    /// <summary>
    /// Inbox messages may quote the user request as a leading <c>&gt; ...</c>
    /// block, or as a trailing "For reference" appendix. OS banners should
    /// show the <c>[label] result</c>, not the question.
    /// </summary>
    public static string StripLeadingQuotedRequest(string message) =>
        SplitQuotedRequest(message).ReplyBody;

    public readonly record struct QuotedRequestParts(string ReplyBody, string QuotedRequest);

    public static QuotedRequestParts SplitQuotedRequest(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return new QuotedRequestParts(message ?? "", "");
        }

        var lines = message.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var bodyStart = 0;
        var leadingQuote = "";
        var index = 0;
        while (index < lines.Length && IsMarkdownQuoteLine(lines[index]))
        {
            index++;
        }

        if (index > 0)
        {
            var afterQuotes = index;
            while (afterQuotes < lines.Length && string.IsNullOrWhiteSpace(lines[afterQuotes]))
            {
                afterQuotes++;
            }

            var remainder = string.Join('\n', lines.Skip(afterQuotes));
            if (!string.Equals(ExtractLabel(remainder), "(unlabeled)", StringComparison.Ordinal))
            {
                leadingQuote = string.Join('\n', lines.Take(index)).TrimEnd();
                bodyStart = afterQuotes;
            }
        }

        var bodyLines = lines[bodyStart..];
        var (replyLines, trailingQuote) = SplitTrailingReferenceAppendix(bodyLines);
        var reply = string.Join('\n', replyLines).TrimEnd();
        var quote = trailingQuote.Length > 0 ? trailingQuote : leadingQuote;
        return new QuotedRequestParts(reply, quote);
    }

    public static string AttachQuotedRequest(string replyBody, string quotedRequest)
    {
        var body = (replyBody ?? "").TrimEnd();
        var quote = (quotedRequest ?? "").Trim();
        if (quote.Length == 0)
        {
            return body;
        }

        return $"{body}\n\n---\n\n{QuotedRequestReferenceHeading}:\n\n{quote}";
    }

    private static (string[] ReplyLines, string TrailingQuote) SplitTrailingReferenceAppendix(string[] lines)
    {
        var end = lines.Length;
        while (end > 0 && string.IsNullOrWhiteSpace(lines[end - 1]))
        {
            end--;
        }

        var quoteEnd = end;
        var quoteStart = end;
        while (quoteStart > 0 && IsMarkdownQuoteLine(lines[quoteStart - 1]))
        {
            quoteStart--;
        }

        if (quoteStart == quoteEnd)
        {
            return (lines, "");
        }

        var beforeQuotes = quoteStart;
        while (beforeQuotes > 0 && string.IsNullOrWhiteSpace(lines[beforeQuotes - 1]))
        {
            beforeQuotes--;
        }

        if (beforeQuotes == 0 || !IsReferenceHeading(lines[beforeQuotes - 1]))
        {
            return (lines, "");
        }

        var cut = beforeQuotes - 1;
        while (cut > 0 && string.IsNullOrWhiteSpace(lines[cut - 1]))
        {
            cut--;
        }

        if (cut > 0 && IsHorizontalRule(lines[cut - 1]))
        {
            cut--;
            while (cut > 0 && string.IsNullOrWhiteSpace(lines[cut - 1]))
            {
                cut--;
            }
        }

        return (lines[..cut], string.Join('\n', lines[quoteStart..quoteEnd]).TrimEnd());
    }

    private static bool IsMarkdownQuoteLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith('>');
    }

    private static bool IsHorizontalRule(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= 3 &&
               (trimmed.All(character => character == '-') ||
                trimmed.All(character => character == '*') ||
                trimmed.All(character => character == '_'));
    }

    private static bool IsReferenceHeading(string line)
    {
        var trimmed = line.Trim();
        while (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        trimmed = trimmed.Trim('*', '_').Trim();
        if (trimmed.EndsWith(':') || trimmed.EndsWith('：'))
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return trimmed.Equals(QuotedRequestReferenceHeading, StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("原文仅供参考", StringComparison.Ordinal);
    }

    public static string StableId(RemoteNotificationRecord message)
    {
        if (!string.IsNullOrWhiteSpace(message.Id))
        {
            return message.Id;
        }

        return FallbackId(message);
    }

    public static string FallbackId(RemoteNotificationRecord message)
    {
        var channel = string.IsNullOrWhiteSpace(message.Channel) ? DefaultChannel : message.Channel;
        var icon = string.IsNullOrWhiteSpace(message.Icon) ? "info" : message.Icon;
        var payload = string.Join('\0', channel, message.Message ?? "", icon, message.Timestamp ?? "");
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(payload));
        return $"n{Convert.ToHexString(bytes)[..24].ToLowerInvariant()}";
    }

    private static IReadOnlyList<RemoteNotificationRecord> ParseMessages(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<PersistedNotification>>(json, JsonOptions) ?? [];
            return parsed
                .Where(message => !string.IsNullOrWhiteSpace(message.Message))
                .Select(message => new RemoteNotificationRecord(
                    message.Id ?? "",
                    string.IsNullOrWhiteSpace(message.Channel) ? DefaultChannel : message.Channel,
                    message.Message ?? "",
                    string.IsNullOrWhiteSpace(message.Icon) ? "info" : message.Icon,
                    message.Timestamp ?? "",
                    message.ServerTimestamp ?? "",
                    message.SessionId ?? "",
                    message.SessionName ?? "",
                    message.SourceClient ?? "",
                    message.SourceEventId ?? "",
                    message.SourceMessageId ?? "",
                    message.ContentKind ?? "",
                    message.StopReason ?? ""))
                .TakeLast(MaximumMessages)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> ParseStringList(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Remember(List<string> values, string value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || values.Contains(value, StringComparer.Ordinal))
        {
            return;
        }

        values.Add(value);
        if (values.Count > maximum)
        {
            values.RemoveRange(0, values.Count - maximum);
        }
    }

    private static string ReadText(object? value)
    {
        return value switch
        {
            null => "",
            byte[] bytes => Encoding.UTF8.GetString(bytes).TrimEnd('\0'),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
        };
    }

    private static bool ParseBoolean(object? value)
    {
        return ReadText(value).Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    private static void WriteString(string name, string value)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private sealed class PersistedNotification
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("channel")]
        public string? Channel { get; init; }

        [JsonPropertyName("message")]
        public string? Message { get; init; }

        [JsonPropertyName("icon")]
        public string? Icon { get; init; }

        [JsonPropertyName("timestamp")]
        public string? Timestamp { get; init; }

        [JsonPropertyName("server_timestamp")]
        public string? ServerTimestamp { get; init; }

        [JsonPropertyName("session_id")]
        public string? SessionId { get; init; }

        [JsonPropertyName("session_name")]
        public string? SessionName { get; init; }

        [JsonPropertyName("source_client")]
        public string? SourceClient { get; init; }

        [JsonPropertyName("source_event_id")]
        public string? SourceEventId { get; init; }

        [JsonPropertyName("source_message_id")]
        public string? SourceMessageId { get; init; }

        [JsonPropertyName("content_kind")]
        public string? ContentKind { get; init; }

        [JsonPropertyName("stop_reason")]
        public string? StopReason { get; init; }
    }

    private sealed class PersistedState
    {
        public List<RemoteNotificationRecord> Messages { get; set; } = [];
        public List<string> KnownLabels { get; set; } = [];
        public string? FilterLabel { get; set; }
        public List<string> SeenMessageIds { get; set; } = [];
    }
}
