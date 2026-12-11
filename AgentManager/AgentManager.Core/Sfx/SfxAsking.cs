using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Sfx;

/// <summary>A request on its way to the SFX agent, about <see cref="Character"/>'s voice; <see cref="At"/> and <see cref="Said"/> find its turn in it.</summary>
public sealed record SfxAskRun(string Said, bool IsTyped, DateTimeOffset At, string TakeId, string Character);

/// <summary>
/// How a request ended. <see cref="Turn"/> is its turn as saved (null when cancelled, or when its conversation was put away by
/// *new voice* meanwhile); <see cref="Problem"/> why the agent did not answer.
/// </summary>
public sealed record SfxAskResult(SfxAskRun Run, SfxAgentTurn? Turn, bool IsCancelled, string? Problem);

/// <summary>
/// The SFX agent's request in flight, kept outside the recorder panel so closing the recorder never loses it (closing the recorder and
/// then the manager mid-request once threw two away). The user's words are saved as an unanswered turn the moment they are sent; the answer is written into that turn on disk
/// when it comes, open recorder or not, with the knobs it chose saved as the next start; an export it asked for waits on the turn
/// (<see cref="SfxAgentTurn.PendingExport"/>) until a recorder can render it. A turn the manager closed on stays unanswered, with the
/// user's words, to send again. One request at a time.
/// </summary>
public sealed class SfxAsking
{
    public delegate Task<SfxAgentReply> AskAgent(string said, Dictionary<string, double> from, IReadOnlyList<SfxAgentTurn> history, IReadOnlyList<string> lessons, SfxClipFacts? facts, CancellationToken cancel);

    private readonly RecordingsStore store;

    private readonly AskAgent ask;

    private readonly object gate = new();

    private CancellationTokenSource? cancel;

    private Task? running;

    public SfxAsking(RecordingsStore store, AskAgent ask)
    {
        this.store = store;
        this.ask = ask;
    }

    /// <summary>The request the agent is working on, null when none.</summary>
    public SfxAskRun? Current { get; private set; }

    /// <summary>Raised on a pool thread once the answer (or the failure) is saved.</summary>
    public event Action<SfxAskResult>? Finished;

    /// <summary>Saves the user's words as an unanswered turn of the character's voice and sends them; null when a request is already on its way.</summary>
    public SfxAskRun? Start(string said, bool isTyped, string character, Dictionary<string, double> from, IReadOnlyList<SfxAgentTurn> history, IReadOnlyList<string> lessons, SfxClipFacts? facts, string takeId)
    {
        lock (gate)
        {
            if (Current is not null)
            {
                return null;
            }

            var at = DateTimeOffset.Now;
            var turns = store.LoadConversation(character);
            turns.Add(new SfxAgentTurn { Said = said, Recipe = new(from), At = at, IsAnswerOnly = true, IsUnanswered = true, IsTyped = isTyped });
            store.SaveConversation(character, turns);
            var run = new SfxAskRun(said, isTyped, at, takeId, character);
            Current = run;
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            var answered = history.Where(turn => !turn.IsUnanswered).ToList();
            running = Task.Run(() => RunAsync(run, from, answered, lessons, facts, token));
            return run;
        }
    }

    /// <summary>The user's cancel: the turn is taken back out, and the words go back into the box.</summary>
    public void Cancel()
    {
        lock (gate)
        {
            cancel?.Cancel();
        }
    }

    /// <summary>For tests: the request's whole run, saving included.</summary>
    public Task WaitAsync()
    {
        lock (gate)
        {
            return running ?? Task.CompletedTask;
        }
    }

    private async Task RunAsync(SfxAskRun run, Dictionary<string, double> from, IReadOnlyList<SfxAgentTurn> history, IReadOnlyList<string> lessons, SfxClipFacts? facts, CancellationToken token)
    {
        SfxAskResult result;
        try
        {
            var reply = await ask(run.Said, from, history, lessons, facts, token);
            result = Answer(run, from, reply);
        }
        catch (OperationCanceledException)
        {
            result = Take(run);
        }
        catch (SfxAgentException exception)
        {
            result = Fail(run, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            result = Fail(run, exception.Message);
        }

        lock (gate)
        {
            Current = null;
            cancel?.Dispose();
            cancel = null;
        }

        Finished?.Invoke(result);
    }

    private SfxAskResult Answer(SfxAskRun run, Dictionary<string, double> from, SfxAgentReply reply)
    {
        var turns = store.LoadConversation(run.Character);
        var turn = Find(turns, run);
        if (turn is null)
        {
            AppLog.Info("sfx", $"the agent's answer to \"{run.Said}\" came after its conversation was put away (new voice); dropped");
            return new SfxAskResult(run, null, false, null);
        }

        var lessons = store.LoadLessons();
        if (reply.Lessons is not null)
        {
            var updated = SfxAgent.KeepUsersRules(lessons, reply.Lessons);
            turn.Learned = updated.Except(lessons).ToList();
            if (!updated.SequenceEqual(lessons))
            {
                store.SaveLessons(updated, DateTimeOffset.Now);
            }
        }

        turn.Reply = reply.Say;
        turn.IsUnanswered = false;

        // A question, a ▲ or a plain "export" gets an answer, not a new version that sounds the same.
        if (!SfxKnobs.SameValues(reply.Recipe, from))
        {
            turn.Recipe = new(reply.Recipe);
            turn.IsAnswerOnly = false;
            store.SaveKnobs(run.Character, reply.Recipe);
        }

        // Only words the user typed may export: a verdict never does, whatever the answer says.
        if (run.IsTyped && reply.Export is { } request)
        {
            turn.PendingExport = request;
            turn.PendingTake = run.TakeId;
        }

        store.SaveConversation(run.Character, turns);
        return new SfxAskResult(run, turn, false, null);
    }

    private SfxAskResult Fail(SfxAskRun run, string problem)
    {
        AppLog.Warn("sfx", "agent failed: " + problem);
        var turns = store.LoadConversation(run.Character);
        var turn = Find(turns, run);
        if (turn is not null)
        {
            turn.Reply = "not answered: " + problem;
            store.SaveConversation(run.Character, turns);
        }

        return new SfxAskResult(run, turn, false, problem);
    }

    private SfxAskResult Take(SfxAskRun run)
    {
        var turns = store.LoadConversation(run.Character);
        if (Find(turns, run) is { } turn)
        {
            turns.Remove(turn);
            store.SaveConversation(run.Character, turns);
        }

        return new SfxAskResult(run, null, true, null);
    }

    private static SfxAgentTurn? Find(List<SfxAgentTurn> turns, SfxAskRun run)
    {
        return turns.LastOrDefault(turn => turn.IsUnanswered && turn.At == run.At && turn.Said == run.Said);
    }
}
