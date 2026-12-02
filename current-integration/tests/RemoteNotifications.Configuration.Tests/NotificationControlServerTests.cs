using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using RemoteNotifications.Service;

namespace RemoteNotifications.Configuration.Tests;

public sealed class NotificationControlServerTests
{
    [Fact]
    public async Task Partial_frame_cannot_block_readiness_or_occupy_listener_after_deadline()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = $"mpt-inbox-test-{Guid.NewGuid():N}";
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = NotificationControlServer.ServeControlPipe(name, (_, _, _) => true, lifetime.Token);
        try
        {
            using var stalled = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stalled.ConnectAsync(lifetime.Token);
            await stalled.WriteAsync(new byte[] { 1 }, lifetime.Token);

            using var probe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await probe.ConnectAsync(ready.Token);
            var payload = Encoding.UTF8.GetBytes("""{"command":"ping"}""");
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await probe.WriteAsync(header, ready.Token);
            await probe.WriteAsync(payload, ready.Token);
            await probe.ReadExactlyAsync(header, ready.Token);
            var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
            await probe.ReadExactlyAsync(body, ready.Token);
            Assert.Contains("\"ok\":true", Encoding.UTF8.GetString(body));

            Assert.Equal(0, await stalled.ReadAsync(header.AsMemory(), lifetime.Token));
        }
        finally
        {
            await lifetime.CancelAsync();
            await listener;
        }
    }
}
