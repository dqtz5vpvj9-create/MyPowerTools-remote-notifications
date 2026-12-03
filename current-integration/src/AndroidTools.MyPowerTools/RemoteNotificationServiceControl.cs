using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyPowerTools.Abstractions;

namespace AndroidTools.MyPowerTools;

internal sealed record RemoteNotificationServiceControlResult(
    bool Connected,
    string Endpoint,
    JsonObject? Data,
    string Error);

internal static class RemoteNotificationServiceControl
{
    private const string UnitId = "remote-notifications.service";
    private const string PipeName = "remote-notifications.core";
    private const int MaximumFrameBytes = 1024 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StatusProbeTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(12);

    public static Task<RemoteNotificationServiceControlResult> TrySendAsync(
        string command,
        JsonObject? arguments,
        CancellationToken cancellationToken)
        => TrySendAsync(command, arguments, units: null, cancellationToken);

    public static async Task<RemoteNotificationServiceControlResult> TrySendAsync(
        string command,
        JsonObject? arguments,
        IServiceUnitClient? units,
        CancellationToken cancellationToken)
    {
        var endpoint = OperatingSystem.IsWindows()
            ? PipeName
            : ResolveSocketPath();
        var isPassiveProbe = string.Equals(command, "state", StringComparison.Ordinal);
        var operationTimeout = isPassiveProbe
            ? StatusProbeTimeout
            : CommandTimeout;

        var firstAttempt = await TrySendOnceAsync(endpoint, command, arguments, operationTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (firstAttempt.Connected || units is null || cancellationToken.IsCancellationRequested)
        {
            return firstAttempt;
        }

        var recovered = await TryRecoverUnitAsync(units, isPassiveProbe, cancellationToken)
            .ConfigureAwait(false);
        if (!recovered)
        {
            return firstAttempt;
        }

        // After restarting/starting the unit, allow a short post-recovery connect/read budget.
        var retryTimeout = isPassiveProbe ? TimeSpan.FromSeconds(3) : CommandTimeout;
        return await TrySendOnceAsync(endpoint, command, arguments, retryTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<bool> TryRecoverUnitAsync(
        IServiceUnitClient units,
        bool isPassiveProbe,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RecoveryTimeout);

            var list = await units.ListAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            var unit = list.FirstOrDefault(u => string.Equals(u.Id, UnitId, StringComparison.OrdinalIgnoreCase));
            if (unit is null)
            {
                await units.ReloadAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                list = await units.ListAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                unit = list.FirstOrDefault(u => string.Equals(u.Id, UnitId, StringComparison.OrdinalIgnoreCase));
            }

            if (unit is null)
            {
                return false;
            }

            // On macOS, a passive status probe must not auto-start a deliberately inactive unit.
            if (OperatingSystem.IsMacOS() && isPassiveProbe && unit.State == ServiceUnitState.Inactive)
            {
                return false;
            }

            var updated = unit.State is ServiceUnitState.Active or ServiceUnitState.Degraded
                ? await units.RestartAsync(UnitId, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false)
                : await units.StartAsync(UnitId, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            return updated.State is ServiceUnitState.Active or ServiceUnitState.Degraded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<RemoteNotificationServiceControlResult> TrySendOnceAsync(
        string endpoint,
        string command,
        JsonObject? arguments,
        TimeSpan operationTimeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(operationTimeout);
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            if (ConnectTimeout < operationTimeout)
            {
                connectTimeout.CancelAfter(ConnectTimeout);
            }

            await using var stream = await ConnectAsync(endpoint, connectTimeout.Token)
                .ConfigureAwait(false);
            var request = new JsonObject { ["command"] = command };
            if (arguments is not null)
            {
                foreach (var item in arguments)
                {
                    request[item.Key] = item.Value?.DeepClone();
                }
            }

            await WriteFrameAsync(stream, request, timeout.Token).ConfigureAwait(false);
            if (command == "poll")
                timeout.CancelAfter(RemoteNotifications.Surface.Services.RemoteNotificationHttpPoller.ServicePollDeadline);
            var response = await ReadFrameAsync(stream, timeout.Token).ConfigureAwait(false);
            var ok = response["ok"] is JsonValue okValue &&
                okValue.TryGetValue<bool>(out var accepted) &&
                accepted;
            if (!ok)
            {
                return new RemoteNotificationServiceControlResult(
                    true,
                    endpoint,
                    null,
                    ReadString(response, "error", $"Service rejected '{command}'."));
            }

            var data = response["data"] as JsonObject ?? new JsonObject();
            return new RemoteNotificationServiceControlResult(
                true,
                endpoint,
                (JsonObject)data.DeepClone(),
                "");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RemoteNotificationServiceControlResult(
                false,
                endpoint,
                null,
                $"Remote Notifications Service timed out after {operationTimeout.TotalMilliseconds:0} ms at {endpoint}.");
        }
        catch (Exception exception) when (
            exception is IOException or SocketException or UnauthorizedAccessException or
                JsonException or InvalidDataException)
        {
            return new RemoteNotificationServiceControlResult(
                false,
                endpoint,
                null,
                $"Remote Notifications Service is unavailable at {endpoint}: " +
                exception.Message);
        }
    }

    private static async Task<Stream> ConnectAsync(
        string endpoint,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(
                ".",
                endpoint,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var socket = new Socket(
            AddressFamily.Unix,
            SocketType.Stream,
            ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(
                new UnixDomainSocketEndPoint(endpoint),
                cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string ResolveSocketPath()
    {
        var configured = Environment.GetEnvironmentVariable(
            "MPT_REMOTE_NOTIFICATIONS_SOCKET");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(
                Path.GetTempPath(),
                "mypowertools",
                "remote-notifications.core.sock")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
    }

    private static async Task WriteFrameAsync(
        Stream stream,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonObject> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaximumFrameBytes)
        {
            throw new InvalidDataException(
                $"Remote Notifications Service returned invalid frame length {length}.");
        }

        var body = new byte[length];
        await ReadExactlyAsync(stream, body, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(body) as JsonObject
            ?? throw new InvalidDataException(
                "Remote Notifications Service returned a non-object response.");
    }

    private static async Task ReadExactlyAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var count = await stream.ReadAsync(
                buffer[offset..],
                cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException();
            }
            offset += count;
        }
    }

    private static string ReadString(
        JsonObject values,
        string key,
        string fallback)
    {
        return values[key] is JsonValue value &&
            value.TryGetValue<string>(out var result) &&
            !string.IsNullOrWhiteSpace(result)
                ? result
                : fallback;
    }
}
