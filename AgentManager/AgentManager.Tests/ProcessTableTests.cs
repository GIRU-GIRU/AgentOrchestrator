using System.Diagnostics;
using AgentManager.Core.Windows;

namespace AgentManager.Tests;

public sealed class ProcessTableTests
{
    [Fact]
    public void ThisProcessIsListedWithItsExeParentAndStart()
    {
        using var self = Process.GetCurrentProcess();
        var table = ProcessTable.Capture();
        var entry = table.Get(Environment.ProcessId);

        Assert.NotNull(entry);
        Assert.Equal(self.ProcessName + ".exe", entry.Exe, ignoreCase: true);
        Assert.True(table.Exists(entry.ParentPid));
        Assert.Equal(self.StartTime.ToFileTime(), table.StartTime(Environment.ProcessId), (long)TimeSpan.TicksPerSecond);
    }

    [Fact]
    public void AProcessThisUserCannotOpenIsStillNamed()
    {
        var table = ProcessTable.Capture();

        Assert.NotEmpty(table.Named("services.exe"));
    }

    [Fact]
    public void APidStartedBeforeThisBootIsNotAliveEvenWhenItsHolderCannotBeOpened()
    {
        var table = ProcessTable.Capture();
        var services = table.Named("services.exe").First();
        var beforeBoot = ProcessTable.BootedAt - TimeSpan.TicksPerHour;

        Assert.Equal(0, table.StartTime(services.Pid));
        Assert.False(table.IsAlive(services.Pid, beforeBoot));
    }

    [Fact]
    public void ThisProcessIsAliveAgainstItsOwnStart()
    {
        var table = ProcessTable.Capture();

        Assert.True(table.IsAlive(Environment.ProcessId, table.StartTime(Environment.ProcessId)));
    }

    [Fact]
    public void AChildIsOneStartedAfterItsParent()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var table = ProcessTable.Capture();
            var parentStart = table.StartTime(Environment.ProcessId);

            Assert.Contains(table.Children(Environment.ProcessId), entry => entry.Pid == child.Id);
            Assert.All(table.Children(Environment.ProcessId), entry => Assert.True(table.StartTime(entry.Pid) >= parentStart));
        }
        finally
        {
            child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void AParentWhoseStartCannotBeReadNamesNoChildren()
    {
        var table = ProcessTable.Capture();
        var services = table.Named("services.exe").First();

        Assert.Empty(table.Children(services.Pid));
    }
}
