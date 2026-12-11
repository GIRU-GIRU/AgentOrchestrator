using System.Diagnostics;
using AgentManager.Core.Accounts;
using AgentManager.Core.Windows;

namespace AgentManager.Tests;

/// <summary>
/// The sign-in's window closes itself when the manager has the login: only what its script runs is ended, and the script's clean exit
/// closes the window. Real processes, none of them anyone else's.
/// </summary>
public sealed class SignInScriptTests : IDisposable
{
    private const int ENDS_WITHIN_MS = 15000;

    private readonly string root = Path.Combine(Path.GetTempPath(), "am-signin-" + Guid.NewGuid().ToString("N"));

    private readonly List<Process> started = [];

    public SignInScriptTests()
    {
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        foreach (var process in started)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.Dispose();
        }

        Directory.Delete(root, recursive: true);
    }

    private (Process Shell, string Script) StartSignIn()
    {
        var accounts = new ClaudeAccounts(Path.Combine(root, ".claude"), Path.Combine(root, ".claude.json"), Path.Combine(root, "accounts"));
        var folder = accounts.NewLoginFolder();
        var script = accounts.WriteLoginScript(folder, "ping -n 120 127.0.0.1 >nul");
        var shell = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", script]) { UseShellExecute = false, CreateNoWindow = true })!;
        started.Add(shell);
        return (shell, script);
    }

    private static async Task<bool> EndWhenRunningAsync(string script)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (Launcher.EndWhatScriptRuns(script))
            {
                return true;
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return false;
    }

    [Fact]
    public async Task EndingWhatItRunsEndsTheShellCleanly()
    {
        var (shell, script) = StartSignIn();

        Assert.True(await EndWhenRunningAsync(script));

        Assert.True(shell.WaitForExit(ENDS_WITHIN_MS));
        Assert.Equal(0, shell.ExitCode);
    }

    [Fact]
    public async Task AnotherSignInIsLeftRunning()
    {
        var (mine, script) = StartSignIn();
        var (other, _) = StartSignIn();

        Assert.True(await EndWhenRunningAsync(script));

        Assert.True(mine.WaitForExit(ENDS_WITHIN_MS));
        Assert.False(other.WaitForExit(1000));
    }

    [Fact]
    public void AScriptNothingRunsFindsNothing()
    {
        Assert.False(Launcher.EndWhatScriptRuns(Path.Combine(root, "login-nobody.cmd")));
    }
}
