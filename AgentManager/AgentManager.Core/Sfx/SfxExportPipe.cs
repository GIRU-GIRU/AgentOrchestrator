using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Sfx;

/// <summary>One request on the pipe: <c>list</c>, or <c>export</c> with <see cref="Export"/>.</summary>
public sealed record SfxPipeRequest(string Op, SfxExportAsk? Export = null);

public sealed record SfxPipeResponse(bool Ok, string Text);

/// <summary>
/// The running Agent Manager's export service, on a named pipe only this Windows user can open, one JSON line each way per
/// connection. The sfx MCP server (<c>sfx-mcp.exe</c>, <see cref="SfxMcp"/>) is its client; it renders in the manager because the
/// voice exists only as the recorder's page code. Only the user's own copy serves it, unless <c>AGENTMANAGER_SFX_PIPE</c> names
/// another pipe (a scratch run under test).
/// </summary>
public sealed class SfxExportServer : IDisposable
{
    private static readonly JsonSerializerOptions JSON = new(JsonSerializerDefaults.Web);

    private readonly SfxExporter exporter;

    private readonly CancellationTokenSource stop = new();

    public SfxExportServer(SfxExporter exporter, string pipeName)
    {
        this.exporter = exporter;
        PipeName = pipeName;
    }

    public string PipeName { get; }

    /// <summary>The pipe the user's own manager serves; <c>AGENTMANAGER_SFX_PIPE</c> moves both ends to another (tests).</summary>
    public static string DefaultPipeName => Environment.GetEnvironmentVariable("AGENTMANAGER_SFX_PIPE") is { Length: > 0 } name ? name : "AgentManager.Sfx." + Environment.UserName;

    public void Start()
    {
        _ = Task.Run(() => ServeAsync(stop.Token));
        AppLog.Info("sfx", $"export service on pipe {PipeName}");
    }

    private async Task ServeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException exception)
            {
                AppLog.Warn("sfx", $"export service pipe {PipeName}: {exception.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5), token).ContinueWith(_ => { }, TaskScheduler.Default);
                continue;
            }

            _ = Task.Run(() => AnswerAsync(pipe, token));
        }
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1 << 16, leaveOpen: true);
                var line = await reader.ReadLineAsync(token);
                var response = await RespondAsync(line);
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, JSON) + "\n");
                await pipe.WriteAsync(bytes, token);
                await pipe.FlushAsync(token);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
                AppLog.Warn("sfx", "export service: the client went away: " + exception.Message);
            }
        }
    }

    public async Task<SfxPipeResponse> RespondAsync(string? line)
    {
        SfxPipeRequest? request;
        try
        {
            request = line is null ? null : JsonSerializer.Deserialize<SfxPipeRequest>(line, JSON);
        }
        catch (JsonException exception)
        {
            return new SfxPipeResponse(false, "Not a request: " + exception.Message);
        }

        try
        {
            return request switch
            {
                { Op: "list" } => new SfxPipeResponse(true, exporter.List()),
                { Op: "export", Export: { } ask } => new SfxPipeResponse(true, (await exporter.ExportAsync(ask)).Text),
                _ => new SfxPipeResponse(false, "Unknown request; the service answers list and export."),
            };
        }
        catch (Exception exception) when (exception is SfxExportException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Warn("sfx", "export service: " + exception.Message);
            return new SfxPipeResponse(false, exception.Message);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
    }
}

/// <summary>The pipe's client end, used by <c>sfx-mcp.exe</c>.</summary>
public static class SfxExportClient
{
    private static readonly JsonSerializerOptions JSON = new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan CONNECT = TimeSpan.FromSeconds(3);

    public static async Task<SfxPipeResponse> AskAsync(string pipeName, SfxPipeRequest request, CancellationToken token)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(CONNECT, token);
        }
        catch (TimeoutException)
        {
            return new SfxPipeResponse(false, "Agent Manager is not running (or is an old build): the SFX tools render in it. Start it from the desktop shortcut and try again.");
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, JSON) + "\n");
        await pipe.WriteAsync(bytes, token);
        await pipe.FlushAsync(token);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false));
        var line = await reader.ReadLineAsync(token);
        return line is null ? new SfxPipeResponse(false, "Agent Manager closed the connection without an answer.") : JsonSerializer.Deserialize<SfxPipeResponse>(line, JSON) ?? new SfxPipeResponse(false, "An empty answer.");
    }
}
