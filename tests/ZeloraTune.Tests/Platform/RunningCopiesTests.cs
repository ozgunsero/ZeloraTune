// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using ZeloraTune.Platform.Windows.Setup;

namespace ZeloraTune.Tests.Platform;

public sealed class RunningCopiesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zt-running-" + Guid.NewGuid().ToString("N"));

    public RunningCopiesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Exit_request_names_are_per_executable_and_ignore_case()
    {
        var a = RunningCopies.ExitEventNameFor(@"C:\Program Files\Zelora Tune with AI\ZeloraTune.exe");
        Assert.Equal(a, RunningCopies.ExitEventNameFor(@"c:\program files\zelora tune with ai\zeloratune.EXE"));
        Assert.NotEqual(a, RunningCopies.ExitEventNameFor(@"D:\Portable\ZeloraTune.exe"));
        Assert.StartsWith(@"Global\ZeloraTune.Exit.", a, StringComparison.Ordinal);
    }

    [Fact]
    public void Ends_a_copy_that_does_not_exit_and_leaves_others_alone()
    {
        // A private copy of ping.exe stands in for an app that ignores the exit request.
        var exe = Path.Combine(_dir, "ZtStandIn.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        var other = Path.Combine(_dir, "other");
        Directory.CreateDirectory(other);
        var otherExe = Path.Combine(other, "ZtStandIn.exe");
        File.Copy(exe, otherExe);

        using var target = Start(exe);
        using var bystander = Start(otherExe);
        try
        {
            Assert.True(RunningCopies.AnyRunningInThisSession(exe));
            Assert.True(RunningCopies.Close(exe, TimeSpan.FromMilliseconds(500)));
            Assert.True(target.HasExited);
            Assert.False(bystander.HasExited);
            Assert.False(RunningCopies.AnyRunningInThisSession(exe));
        }
        finally
        {
            if (!bystander.HasExited)
                bystander.Kill();
            bystander.WaitForExit();
            if (!target.HasExited)
                target.Kill();
            target.WaitForExit();
        }
    }

    [Fact]
    public void Nothing_running_is_closed_at_once() =>
        Assert.True(RunningCopies.Close(Path.Combine(_dir, "NotRunning.exe"), TimeSpan.FromSeconds(30)));

    private static Process Start(string exe)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-n");
        start.ArgumentList.Add("120");
        start.ArgumentList.Add("127.0.0.1");
        return Process.Start(start)!;
    }
}
