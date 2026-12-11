namespace AgentManager.App;

/// <summary>
/// Lets the window save a take that is still being recorded when the manager closes: the take lives only in the page until it
/// stops, and closing the window tears the page down. The open SFX panel keeps <see cref="IsRecording"/> and <see cref="StopAndSave"/>.
/// </summary>
public sealed class SfxRecorderLink
{
    public bool IsRecording { get; set; }

    /// <summary>Stops the recording and returns once the take is saved; null while the panel is closed.</summary>
    public Func<Task>? StopAndSave { get; set; }
}
