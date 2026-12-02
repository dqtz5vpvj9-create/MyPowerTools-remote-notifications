extern alias AndroidAdapter;

using System.Diagnostics;

using AndroidAdapter::AndroidTools.MyPowerTools;
using MyPowerTools.Abstractions;

namespace RemoteNotifications.Configuration.Tests;

public sealed class CommandStreamLifetimeTests
{
    [Fact]
    public async Task Disposing_the_reader_stops_the_shell_before_the_command_timeout()
    {
        using var directory = TestDirectory.Create();
        var data = Path.Combine(directory.Path, "modules", "test", "data");
        var context = new ModuleContext("test", "1", "test", "test", data, data, data, "test", []);
        var runtime = AndroidToolsSharedRuntime.Get(context);
        var script = OperatingSystem.IsWindows() ? "Write-Output $PID; Start-Sleep -Seconds 30" : "echo $$; sleep 30";
        var command = new PowerToolCommand("test", "test", script, "", "shell");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = runtime.RunShellCommandStreamAsync(new CommandRequest("test", "test", new()), command,
            TimeSpan.FromSeconds(40), deadline.Token).GetAsyncEnumerator();
        Process? child = null;
        try
        {
            while (await events.MoveNextAsync())
            {
                if (events.Current.State == "stdout" && int.TryParse(events.Current.Message, out var pid))
                {
                    child = Process.GetProcessById(pid);
                    break;
                }
            }
            Assert.NotNull(child);
            await events.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            await child!.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (child is { HasExited: false }) child.Kill(entireProcessTree: true);
            child?.Dispose();
            await events.DisposeAsync();
        }
    }
}
