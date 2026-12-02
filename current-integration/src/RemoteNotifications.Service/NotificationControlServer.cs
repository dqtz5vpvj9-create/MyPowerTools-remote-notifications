using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using MyPowerTools.Ipc;

namespace RemoteNotifications.Service;

internal static class NotificationControlServer
{
    internal static async Task ServeControlPipe(
        string name,
        Func<JsonDocument, string, CancellationToken, object?> handle,
        CancellationToken cancellationToken)
    {
        using var first = MptNamedPipePolicy.CreateServer(name);
        using var second = MptNamedPipePolicy.CreateAdditionalServer(name);
        await RunControlListenersAsync(async (index, token) =>
        {
            var server = index == 0 ? first : second;
            while (!token.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(token);
                try { await ServeControlClient(server, handle, token); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException || !token.IsCancellationRequested)
                {
                    if (!token.IsCancellationRequested) Console.Error.WriteLine($"RemoteNotifications.Service pipe error: {ex.Message}");
                }
                finally { server.Disconnect(); }
            }
        }, cancellationToken);
    }

    internal static async Task ServeControlSocket(
        string path,
        Func<JsonDocument, string, CancellationToken, object?> handle,
        CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        HardenSocketPermissions(path);
        listener.Listen(8);
        try
        {
            await RunControlListenersAsync(async (_, token) =>
            {
                while (!token.IsCancellationRequested)
                {
                    using var client = await listener.AcceptAsync(token);
                    await using var stream = new NetworkStream(client, ownsSocket: false);
                    try { await ServeControlClient(stream, handle, token); }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException || !token.IsCancellationRequested)
                    {
                        if (!token.IsCancellationRequested) Console.Error.WriteLine($"RemoteNotifications.Service socket error: {ex.Message}");
                    }
                }
            }, cancellationToken);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // Keep a readiness/state request serviceable while another client waits for a signed pull.
    static async Task RunControlListenersAsync(Func<int, CancellationToken, Task> listen, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var listeners = new[] { Task.Run(() => listen(0, lifetime.Token)), Task.Run(() => listen(1, lifetime.Token)) };
        await Task.WhenAny(listeners);
        await lifetime.CancelAsync();
        try { await Task.WhenAll(listeners); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    static async Task ServeControlClient(
        Stream stream,
        Func<JsonDocument, string, CancellationToken, object?> handle,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var frameDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            frameDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = await ReadFramedMessageAsync(stream, frameDeadline.Token);
            if (request is null)
            {
                return;
            }

            var command = ExtractCommand(request);
            var data = handle(request, command, cancellationToken);
            var ok = data is not null;
            using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            await WriteFramedMessageAsync(stream, new
            {
                ok,
                command,
                data,
                error = ok ? null : $"Unknown command '{command}'."
            }, writeDeadline.Token);
        }
    }

    static void HardenSocketPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
                PlatformNotSupportedException)
        {
            try
            {
                Console.Error.WriteLine(
                    $"RemoteNotifications.Service could not harden socket permissions: {exception.Message}");
            }
            catch
            {
            }
        }
    }

    static async Task<JsonDocument?> ReadFramedMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await stream.ReadAsync(header.AsMemory(read, 4 - read), cancellationToken);
            if (n == 0)
            {
                return read == 0 ? null : throw new EndOfStreamException();
            }
            read += n;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > 1024 * 1024)
        {
            throw new InvalidDataException($"Invalid message length {length}");
        }

        var payload = new byte[length];
        read = 0;
        while (read < length)
        {
            var n = await stream.ReadAsync(payload.AsMemory(read, length - read), cancellationToken);
            if (n == 0)
            {
                throw new EndOfStreamException();
            }
            read += n;
        }

        return JsonDocument.Parse(payload);
    }

    static async Task WriteFramedMessageAsync(Stream stream, object message, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(json, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    static string ExtractCommand(JsonDocument doc)
    {
        foreach (var key in new[] { "command", "type", "action" })
        {
            if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString()?.Trim().ToLowerInvariant() ?? "state";
            }
        }
        return "state";
    }
}
