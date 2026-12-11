using System.Text.Json;
using System.Text.RegularExpressions;
using AgentManager.Core.Chat;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;

namespace AgentManager.Core.Antigravity;

/// <summary>
/// One line of an Antigravity CLI <c>transcript.jsonl</c> applied to its conversation. A line is one step:
/// <c>{"step_index", "source", "type", "status", "created_at", "content", "thinking", "tool_calls": [{"name", "args"}], "model",
/// "input_tokens", "cache_read_tokens", "output_tokens", "truncated_fields"}</c>, every field optional. A step's status is a
/// <c>CORTEX_STEP_STATUS_*</c> name without its prefix; while it is not final the step is still running (or, <c>WAITING</c>, held
/// for the user), and the same step is written again when it ends.
/// </summary>
public static partial class AntigravityLines
{
    public const string USER_INPUT = "USER_INPUT";

    public const string PLANNER_RESPONSE = "PLANNER_RESPONSE";

    public const string STATUS_WAITING = "WAITING";

    private const string ASK_QUESTION = "ask_question";

    private const string INVOKE_SUBAGENT = "invoke_subagent";

    private const string SEND_MESSAGE = "send_message";

    private const string NOTIFY_USER = "notify_user";

    /// <summary>Steps that are bookkeeping, not the answer to a tool call.</summary>
    private static readonly HashSet<string> NOT_TOOL_STEPS = new(StringComparer.Ordinal)
    {
        USER_INPUT, PLANNER_RESPONSE, "CHECKPOINT", "CONVERSATION_HISTORY", "SYSTEM_MESSAGE", "EPHEMERAL_MESSAGE", "ERROR_MESSAGE",
        "KI_INSERTION", "BRAIN_UPDATE", "DIRECTORY_RULES", "TASK_BOUNDARY", "SUGGESTED_RESPONSES", "CONFIG", "PLAN_INPUT", "MEMORY",
        "RETRIEVE_MEMORY", "UNSPECIFIED", "DUMMY",
    };

    /// <summary>Statuses after which a step changes no more.</summary>
    private static readonly HashSet<string> FINAL = new(StringComparer.Ordinal) { "DONE", "ERROR", "CANCELED", "CLEARED", "HALTED", "INTERRUPTED", "INVALID" };

    /// <summary>The step ended without finishing: the user stopped the turn, or it failed. The turn is over.</summary>
    private static readonly HashSet<string> BROKEN = new(StringComparer.Ordinal) { "ERROR", "CANCELED", "HALTED", "INTERRUPTED" };

    private static readonly string[] ARGUMENT_COMMAND = ["CommandLine", "commandLine", "command_line", "Command", "command", "cmd"];

    private static readonly string[] ARGUMENT_TARGET = ["TargetFile", "AbsolutePath", "Path", "path", "file", "FilePath", "SearchPath", "Query", "query", "Pattern", "Url", "url"];

    private static readonly string[] ARGUMENT_QUESTION = ["Question", "question", "Prompt", "prompt", "Message", "message"];

    private static readonly string[] ARGUMENT_MESSAGE = ["Message", "message", "Content", "content", "Text", "text", "Prompt", "prompt", "Task", "task"];

    private static readonly string[] ARGUMENT_RECIPIENT = ["ConversationId", "ConversationID", "conversationId", "conversation_id", "Recipient", "recipient", "To", "to"];

    private static readonly string[] EFFORTS = ["minimal", "low", "medium", "high", "xhigh", "max"];

    [GeneratedRegex(@"<USER_REQUEST>\s*(.*?)\s*</USER_REQUEST>", RegexOptions.Singleline)]
    private static partial Regex UserRequest();

    [GeneratedRegex(@"<[A-Z_]+>.*?</[A-Z_]+>", RegexOptions.Singleline)]
    private static partial Regex MetadataBlock();

    [GeneratedRegex(@"\bsender\s*=\s*([0-9a-fA-F-]{36})")]
    private static partial Regex Sender();

    /// <summary>Every status the 1.5.29 binary names; anything else is logged once, since it means the format moved.</summary>
    public static readonly HashSet<string> KNOWN_STATUSES = ["CANCELED", "CLEARED", "DONE", "ERROR", "GENERATING", "HALTED", "INTERRUPTED", "INVALID", "PENDING", "QUEUED", "RUNNING", "UNSPECIFIED", "WAITING"];

    public static void Apply(string line, AntigravityConversation conversation, ChatLog? chat, Func<string, string> nameOf, DateTimeOffset fallbackAt)
    {
        conversation.LinesRead++;
        try
        {
            using var document = JsonDocument.Parse(line);
            Step(document.RootElement, conversation, chat, nameOf, fallbackAt);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
        }
    }

    private static void Step(JsonElement step, AntigravityConversation conversation, ChatLog? chat, Func<string, string> nameOf, DateTimeOffset fallbackAt)
    {
        if (step.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var tracker = conversation.Tracker;
        var index = step.TryGetProperty("step_index", out var indexValue) && indexValue.ValueKind == JsonValueKind.Number ? step.Num("step_index") : -1 - conversation.AppliedSteps.Count;
        var type = Bare(step.Str("type"), "CORTEX_STEP_TYPE_");
        var status = Bare(step.Str("status"), "CORTEX_STEP_STATUS_") ?? "DONE";
        conversation.LinesUsed++;
        conversation.SeenTypes.Add(type ?? "(none)");
        conversation.SeenStatuses.Add(status);
        var previous = conversation.AppliedSteps.GetValueOrDefault(index);
        if (previous == status || (previous is not null && FINAL.Contains(previous)))
        {
            return;
        }

        conversation.AppliedSteps[index] = status;
        var at = StepTime(step) ?? tracker.LastEventAt ?? fallbackAt;
        var isFirstSight = previous is null;
        var isFinal = FINAL.Contains(status);
        if (index == 0 && type == "SYSTEM_MESSAGE" && Sender().Match(Content(step) ?? "") is { Success: true } sender)
        {
            conversation.IsSubagent = true;
            conversation.ParentId = sender.Groups[1].Value.ToLowerInvariant();
        }

        switch (type)
        {
            case USER_INPUT:
                if (isFirstSight)
                {
                    UserInput(step, at, tracker);
                }

                break;
            case PLANNER_RESPONSE:
                Planner(step, index, status, at, conversation, chat, nameOf);
                break;
            case null or "CHECKPOINT" or "CONVERSATION_HISTORY":
                tracker.Touch(at);
                break;
            default:
                if (NOT_TOOL_STEPS.Contains(type))
                {
                    tracker.Touch(at);
                    if (type == "ERROR_MESSAGE" && isFirstSight)
                    {
                        tracker.TurnEnd(at);
                    }

                    break;
                }

                ToolStep(status, at, conversation);
                break;
        }

        if (BROKEN.Contains(status) && type != USER_INPUT)
        {
            conversation.OpenCalls.Clear();
            tracker.TurnEnd(at);
        }
    }

    private static void UserInput(JsonElement step, DateTimeOffset at, SessionTracker tracker)
    {
        var source = Bare(step.Str("source"), "CORTEX_STEP_SOURCE_");
        var text = PromptText(Content(step));
        if (source is "USER_IMPLICIT" or "SYSTEM" || string.IsNullOrWhiteSpace(text))
        {
            tracker.TurnResumed(at);
            return;
        }

        tracker.Prompt(at, text);
    }

    /// <summary>The user's words: the CLI wraps them in <c>&lt;USER_REQUEST&gt;</c> and appends metadata blocks it adds itself.</summary>
    internal static string PromptText(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "";
        }

        var request = UserRequest().Match(content);
        return request.Success ? request.Groups[1].Value.Trim() : MetadataBlock().Replace(content, "").Trim();
    }

    private static void Planner(JsonElement step, long index, string status, DateTimeOffset at, AntigravityConversation conversation, ChatLog? chat, Func<string, string> nameOf)
    {
        var tracker = conversation.Tracker;
        tracker.TurnResumed(at);
        if (step.Str("model") is { Length: > 0 } model)
        {
            (tracker.Model, var effort) = SplitModel(model);
            tracker.Effort = effort ?? tracker.Effort;
        }

        var calls = step.Items("tool_calls").ToList();
        var isFinal = FINAL.Contains(status);
        if (isFinal)
        {
            var input = step.Num("input_tokens");
            var cacheRead = step.Num("cache_read_tokens");
            var cacheWrite = step.Num("cache_creation_tokens");
            var output = step.Num("output_tokens");
            if (input + cacheRead + cacheWrite + output > 0)
            {
                tracker.Usage(at, "step:" + index, input, cacheRead, cacheWrite, output);
            }

            if (Content(step) is { } content && !string.IsNullOrWhiteSpace(content))
            {
                tracker.Text(at, content);
            }
            else
            {
                tracker.Elapse(at, Activity.Think);
            }
        }

        if (calls.Count > 0 && conversation.StartedTools.Add(index))
        {
            for (var i = 0; i < calls.Count; i++)
            {
                StartCall(calls[i], conversation.Id + ":" + index + ":" + i, at, conversation, chat, nameOf);
            }
        }

        if (isFinal && calls.Count == 0 && !BROKEN.Contains(status))
        {
            tracker.TurnEnd(at);
        }
    }

    private static void StartCall(JsonElement call, string callId, DateTimeOffset at, AntigravityConversation conversation, ChatLog? chat, Func<string, string> nameOf)
    {
        var tracker = conversation.Tracker;
        var name = call.Str("name") ?? "tool";
        var args = Arguments(call);
        var command = First(args, ARGUMENT_COMMAND);
        var detail = Json.OneLine(command ?? First(args, ARGUMENT_TARGET) ?? "", 90);
        tracker.ToolStart(at, callId, name, detail, ActivityRules.ForTool(name, command), ActivityRules.UsesEditor(name, command));
        conversation.OpenCalls.Add(callId);
        if (command is not null)
        {
            tracker.SawCommand(command);
            if (BridgeRules.ListenChannel(command) is { } channel)
            {
                tracker.Listen(callId, channel);
            }
        }

        switch (name)
        {
            case ASK_QUESTION:
                tracker.AskBlocking(at, callId, Json.OneLine(First(args, ARGUMENT_QUESTION) ?? "a question", 300));
                break;
            case NOTIFY_USER when First(args, ARGUMENT_MESSAGE) is { } note:
                tracker.Text(at, note);
                break;
            case INVOKE_SUBAGENT or SEND_MESSAGE when chat is not null && First(args, ARGUMENT_MESSAGE) is { Length: > 0 } message:
                var recipient = First(args, ARGUMENT_RECIPIENT);
                var toKey = recipient is not null && Guid.TryParse(recipient, out _) ? AntigravitySource.KEY_PREFIX + recipient : null;
                var to = toKey is not null ? nameOf(toKey) : conversation.ParentId is { } parent && name == SEND_MESSAGE ? nameOf(AntigravitySource.KEY_PREFIX + parent) : "subagent";
                var fromKey = AntigravitySource.KEY_PREFIX + conversation.Id;
                chat.Add(new ChatMessage("agy:" + callId, at, ChatChannel.Subagent, nameOf(fromKey), to, fromKey,
                    toKey ?? (conversation.ParentId is { } parentId && name == SEND_MESSAGE ? AntigravitySource.KEY_PREFIX + parentId : null),
                    null, name.Replace('_', ' '), message), true);
                break;
        }
    }

    /// <summary>A tool step answers the oldest open call; <c>WAITING</c> holds it for the user (an approval), which counts as a question it blocks on.</summary>
    private static void ToolStep(string status, DateTimeOffset at, AntigravityConversation conversation)
    {
        var tracker = conversation.Tracker;
        var callId = conversation.OpenCalls.FirstOrDefault();
        if (status == STATUS_WAITING)
        {
            tracker.AskBlocking(at, callId ?? "approval:" + at.ToUnixTimeMilliseconds(), "waiting for your approval");
            return;
        }

        if (!FINAL.Contains(status))
        {
            if (tracker.PendingQuestionId is { } pending && pending == callId && !IsAskCall(conversation, pending))
            {
                tracker.Answered(at);
            }

            tracker.Touch(at);
            return;
        }

        if (callId is null)
        {
            tracker.Elapse(at, Activity.Tools);
            return;
        }

        conversation.OpenCalls.RemoveAt(0);
        tracker.ToolEnd(at, callId, status != "DONE");
    }

    /// <summary>An <c>ask_question</c> call waits for the user while its step runs; any other call that runs again was approved.</summary>
    private static bool IsAskCall(AntigravityConversation conversation, string callId)
    {
        return conversation.Tracker.RecentTools.LastOrDefault(tool => tool.Id == callId)?.Name == ASK_QUESTION;
    }

    /// <summary>The step's text: a string, or the text of each part when it comes as a list of parts.</summary>
    private static string? Content(JsonElement step)
    {
        var content = step.Obj("content");
        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                .Select(part => part.ValueKind == JsonValueKind.String ? part.GetString() : part.Str("text"))
                .Where(text => !string.IsNullOrEmpty(text))) is { Length: > 0 } joined ? joined : null,
            JsonValueKind.Object => content.Str("text"),
            _ => null,
        };
    }

    /// <summary><c>created_at</c> as ISO text, or as Unix seconds or milliseconds.</summary>
    private static DateTimeOffset? StepTime(JsonElement step)
    {
        if (step.Time("created_at") is { } parsed)
        {
            return parsed;
        }

        var number = step.Real("created_at");
        return number switch
        {
            > 1e11 => Json.FromUnixMilliseconds((long)number),
            > 1e8 => Json.FromUnixSeconds(number),
            _ => null,
        };
    }

    private static JsonElement Arguments(JsonElement call)
    {
        var args = call.Obj("args");
        if (args.ValueKind == JsonValueKind.Undefined)
        {
            args = call.Obj("arguments");
        }

        if (args.ValueKind == JsonValueKind.String)
        {
            try
            {
                return JsonDocument.Parse(args.GetString() ?? "").RootElement.Clone();
            }
            catch (JsonException)
            {
                return default;
            }
        }

        return args;
    }

    private static string? First(JsonElement args, string[] names)
    {
        foreach (var name in names)
        {
            if (args.Str(name) is { Length: > 0 } value)
            {
                return value;
            }
        }

        return null;
    }

    private static string? Bare(string? value, string prefix)
    {
        return value is not null && value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;
    }

    /// <summary>
    /// <c>gemini-9-neon-high</c> is Gemini 9 Neon at high effort; <c>gemini-pro-test-neon</c> has no effort. The model id is kept
    /// whole apart from the effort, and the card's text is <see cref="PrettyModel"/>.
    /// </summary>
    internal static (string Model, string? Effort) SplitModel(string model)
    {
        var dash = model.LastIndexOf('-');
        if (dash > 0 && EFFORTS.Contains(model[(dash + 1)..], StringComparer.OrdinalIgnoreCase))
        {
            return (model[..dash], model[(dash + 1)..].ToLowerInvariant());
        }

        return (model, null);
    }

    /// <summary><c>gemini-9-neon</c> reads Gemini 9 Neon.</summary>
    public static string PrettyModel(string? model)
    {
        if (string.IsNullOrEmpty(model))
        {
            return "";
        }

        var words = model.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..]);
        return string.Join(' ', words);
    }
}
