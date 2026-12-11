using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentManager.Core.Sfx;

/// <summary>
/// The sfx MCP server behind <c>sfx-mcp.exe</c>: MCP's stdio transport (one JSON-RPC message per line), two tools, each a request to
/// the running Agent Manager's export service (<see cref="SfxExportServer"/>). Registered for the user's own Claude Code and Codex
/// (user scope, never the project's shared <c>.mcp.json</c>).
/// </summary>
public sealed class SfxMcp
{
    public const string LIST = "sfx_list";

    public const string EXPORT = "sfx_export";

    private const string FALLBACK_PROTOCOL = "2025-06-18";

    private readonly Func<SfxPipeRequest, CancellationToken, Task<SfxPipeResponse>> ask;

    public SfxMcp(Func<SfxPipeRequest, CancellationToken, Task<SfxPipeResponse>> ask)
    {
        this.ask = ask;
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken token)
    {
        while (await input.ReadLineAsync(token) is { } line)
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }

            if (await HandleAsync(line, token) is { } reply)
            {
                await output.WriteLineAsync(reply);
                await output.FlushAsync(token);
            }
        }
    }

    /// <summary>The answer to one message, or null for a notification.</summary>
    public async Task<string?> HandleAsync(string line, CancellationToken token)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return Error(null, -32700, "Parse error");
        }

        var id = message?["id"]?.DeepClone();
        var method = message?["method"]?.GetValue<string>() ?? "";
        if (id is null)
        {
            return null;
        }

        var parameters = message?["params"];
        return method switch
        {
            "initialize" => Result(id, new JsonObject
            {
                ["protocolVersion"] = parameters?["protocolVersion"]?.GetValue<string>() ?? FALLBACK_PROTOCOL,
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "sfx", ["version"] = "1.0" },
                ["instructions"] = "The user's SFX recorder in Agent Manager: sfx_list shows the recorded takes and the voice's versions, sfx_export renders takes with the voice into finished WAV files. Never open a second Agent Manager to export.",
            }),
            "ping" => Result(id, new JsonObject()),
            "tools/list" => Result(id, new JsonObject { ["tools"] = Tools() }),
            "tools/call" => Result(id, await CallAsync(parameters, token)),
            _ => Error(id, -32601, "Method not found: " + method),
        };
    }

    private async Task<JsonObject> CallAsync(JsonNode? parameters, CancellationToken token)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? "";
        var arguments = parameters?["arguments"] as JsonObject ?? [];
        SfxPipeRequest request;
        switch (name)
        {
            case LIST:
                request = new SfxPipeRequest("list");
                break;
            case EXPORT:
                request = new SfxPipeRequest("export", new SfxExportAsk(
                    Strings(arguments["takes"]),
                    arguments["character"]?.GetValue<string>() ?? "",
                    arguments["folder"]?.GetValue<string>() ?? "",
                    arguments["version"] is { } version ? (int)version.GetValue<double>() : null,
                    arguments["variations"] is { } count ? (int)count.GetValue<double>() : 1,
                    arguments["name"]?.GetValue<string>() ?? "",
                    arguments["clips"] is JsonArray clips ? clips.Select(clip => (int)(clip?.GetValue<double>() ?? 0)).ToList() : []));
                break;
            default:
                return Text("Unknown tool: " + name, true);
        }

        try
        {
            var response = await ask(request, token);
            return Text(response.Text, !response.Ok);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return Text("The SFX export service failed: " + exception.Message, true);
        }
    }

    private static JsonArray Tools()
    {
        return
        [
            new JsonObject
            {
                ["name"] = LIST,
                ["description"] = "The user's SFX recorder (Agent Manager): each character's own voice (its versions v1, v2…: what the user told the SFX agent for each, and which they liked; and the version its knobs are on now), and every recorded take by character and folder with its id, name, length and clip count. Call it before sfx_export.",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false },
            },
            new JsonObject
            {
                ["name"] = EXPORT,
                ["description"] = "Render the user's recorded takes with the SFX recorder's voice into finished WAV files (mono 48 kHz 24-bit, peak-normalised by the voice's peak knob, each beside a JSON saying how it was made) in the recorder's exports folder, and return their paths. Choose takes by id, or a character (every take in it) and optionally one of its folders. Each file is named after the name given, else its take's folder, else its character, numbered _01, _02… never over an earlier file. Each take is rendered with its own character's voice, its knobs as last set in the recorder unless version names one of its versions. Renders in the user's running Agent Manager, with no window; never open another Agent Manager to export.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["takes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Take ids from sfx_list (take-YYYYMMDD-HHMMSS)." },
                        ["character"] = new JsonObject { ["type"] = "string", ["description"] = "Every take of this character, as sfx_list names it (any case)." },
                        ["folder"] = new JsonObject { ["type"] = "string", ["description"] = "With character: only this folder of it." },
                        ["version"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "A version (the N of vN) of the takes' character's voice, for takes of one character; leave it out for each take's character's voice as last set." },
                        ["variations"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = SfxVariations.MAX_COUNT, ["description"] = "Files per clip, each at a slightly different pitch (the voice's vary knob), so a sound does not repeat in game. Default 1." },
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "File name stem; default each take's folder, else its character." },
                        ["clips"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 }, ["description"] = "Clip numbers from 1 (the take's sounds, split at its silences); default all." },
                    },
                    ["additionalProperties"] = false,
                },
            },
        ];
    }

    private static List<string> Strings(JsonNode? node)
    {
        return node is JsonArray array ? array.Select(item => item?.GetValue<string>() ?? "").Where(item => item.Length > 0).ToList() : [];
    }

    private static JsonObject Text(string text, bool isError)
    {
        return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = isError };
    }

    private static string Result(JsonNode id, JsonObject result)
    {
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();
    }

    private static string Error(JsonNode? id, int code, string text)
    {
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = text } }.ToJsonString();
    }
}
