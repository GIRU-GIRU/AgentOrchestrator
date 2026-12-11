using System.Globalization;

namespace AgentManager.Core.Sfx;

/// <summary>
/// One effect setting. The page's renderer (<c>wwwroot/js/sfx.js</c>, <c>renderClip</c>) reads every knob by its
/// <see cref="Id"/>, so an id is a contract with it. A switch is a knob that is 0 or 1.
/// </summary>
public sealed record SfxKnob(string Id, string Label, string Group, double Min, double Max, double Step, double Neutral, string Unit, string Tip)
{
    public bool IsSwitch => Min == 0 && Max == 1 && Step == 1;

    public double Clamp(double value)
    {
        return double.IsFinite(value) ? Math.Clamp(value, Min, Max) : Neutral;
    }

    public string Show(double value)
    {
        if (IsSwitch)
        {
            return value >= 0.5 ? "on" : "off";
        }

        if (Id == "gate" && value <= Min)
        {
            return "off";
        }

        var digits = Step >= 1 ? 0 : Step >= 0.1 ? 1 : 2;
        var shown = value.ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return Unit.Length == 0 ? shown : shown + " " + Unit;
    }
}

/// <summary>
/// The recorder's knobs. The user does not set them by hand first: they describe the voice and the SFX agent
/// (<see cref="SfxAgent"/>) moves them; the knobs stay open for fine control.
/// </summary>
public static class SfxKnobs
{
    /// <summary>The panel's knob groups, in the order it shows them; every knob belongs to one.</summary>
    public static readonly IReadOnlyList<string> Groups = ["clean", "edit", "pitch", "voices", "texture", "tone", "space", "out"];

    public static readonly IReadOnlyList<SfxKnob> All =
    [
        new("gate", "gate", "clean", -90, -25, 1, -90, "dB", "Silences the room between sounds: everything quieter than this is cut. Distortion would bring the room noise up."),
        new("denoise", "denoise", "clean", 0, 1, 0.05, 0, "", "Takes the room's hiss out from under the voice too, using the quietest part of the take as its noise print. High values sound watery."),
        new("lowCut", "low cut", "clean", 20, 400, 5, 60, "Hz", "Cuts rumble and handling noise below this."),
        new("fadeIn", "fade in", "edit", 0, 1000, 5, 3, "ms", "A swell at the start of the clip."),
        new("fadeOut", "fade out", "edit", 0, 2000, 10, 15, "ms", "Fades the end of the finished sound, tail included."),
        new("pitch", "pitch", "pitch", -12, 7, 0.5, 0, "st", "Semitones, and the throat moves with it: down is bigger and older."),
        new("tape", "tape", "pitch", 0, 1, 1, 0, "", "Pitch like a slowed tape: lower is also slower and heavier. Off keeps the length knob."),
        new("length", "length", "pitch", 0.6, 1.8, 0.05, 1, "×", "Stretches the take without changing its pitch (ignored with tape on)."),
        new("throat", "throat", "pitch", -8, 8, 0.5, 0, "st", "Moves the throat without moving the pitch: down is a giant's chest at your own note, up a small withered thing."),
        new("bend", "bend", "pitch", -12, 12, 0.5, 0, "st", "The pitch glides this far by the end of the clip: down for a dying groan, up for a shriek."),
        new("wobble", "wobble", "pitch", 0, 100, 1, 0, "ct", "Vibrato depth: a shaky, unstable voice."),
        new("wobbleHz", "wobble rate", "pitch", 1, 14, 0.5, 5, "Hz", "Vibrato speed."),
        new("voice", "voice", "voices", 0, 1, 0.05, 1, "", "The voice itself. Turn it down and rasp up for a whisper."),
        new("sub", "sub", "voices", 0, 1, 0.05, 0, "", "A second voice an octave below."),
        new("throats", "throats", "voices", 0, 1, 0.05, 0, "", "Two detuned copies a few milliseconds late: several throats at once."),
        new("spread", "spread", "voices", 4, 60, 1, 18, "ct", "How far apart the throats are tuned, in cents."),
        new("growl", "growl", "texture", 0, 1, 0.05, 0, "", "A low flutter that roughens the voice."),
        new("growlHz", "growl rate", "texture", 15, 120, 1, 40, "Hz", "How fast the growl flutters. Around 30 to 70 reads as rough."),
        new("fry", "fry", "texture", 0, 1, 0.05, 0, "", "Creaky voice: the sound broken into ragged glottal pulses, like a dead throat."),
        new("fryHz", "fry rate", "texture", 10, 80, 1, 30, "Hz", "Pulses a second. Lower is slower, crackling creak."),
        new("rasp", "rasp", "texture", 0, 1, 0.05, 0, "", "Breath noise shaped by the voice's own vowels: the hiss of air through a rotten throat."),
        new("drive", "drive", "texture", 0, 1, 0.05, 0, "", "Saturation. Lopsided, so it adds throaty even harmonics."),
        new("crush", "crush", "texture", 0, 1, 0.05, 0, "", "Fewer bits and a lower sample rate: grit and decay."),
        new("low", "low", "tone", -12, 12, 0.5, 0, "dB", "Body, below 180 Hz."),
        new("mid", "mid", "tone", -12, 12, 0.5, 0, "dB", "Around 1.1 kHz. Down for hollow, up for nasal and rotten."),
        new("high", "high", "tone", -12, 12, 0.5, 0, "dB", "Presence and hiss, above 3.8 kHz."),
        new("air", "air", "tone", 2000, 20000, 250, 20000, "Hz", "Cuts everything above this. Saturation makes fizz up here."),
        new("squash", "squash", "tone", 0, 1, 0.05, 0, "", "Compression: evens the take out and brings the rasp forward."),
        new("reverb", "reverb", "space", 0, 1, 0.05, 0, "", "A dark stone room. Keep it low: the project's own reverb adds more."),
        new("room", "room", "space", 0.3, 4, 0.1, 1.2, "s", "How long the room rings."),
        new("echo", "echo", "space", 0, 1, 0.05, 0, "", "Repeats that darken as they fade."),
        new("echoTime", "echo time", "space", 40, 900, 10, 220, "ms", "Time between repeats."),
        new("reverse", "reverse", "space", 0, 1, 1, 0, "", "Plays the take backwards before everything else."),
        new("peak", "peak", "out", -12, -1, 0.5, -3, "dB", "The loudest sample of the export. The game's audio pipeline levels each sound again; this only keeps exports off full scale."),
        new("vary", "vary", "out", 0, 4, 0.25, 1, "st", "How far apart in pitch the exported variations are spread, either way. Each also gets its own fry and breath."),
    ];

    public static SfxKnob? Find(string id)
    {
        return All.FirstOrDefault(knob => knob.Id == id);
    }

    /// <summary>Every knob at its neutral value: the clip as recorded.</summary>
    /// <summary>Every knob at the same value, a missing one read as neutral: two recipes that sound the same.</summary>
    public static bool SameValues(IReadOnlyDictionary<string, double> values, IReadOnlyDictionary<string, double> expected)
    {
        return All.All(knob => Math.Abs(values.GetValueOrDefault(knob.Id, knob.Neutral) - expected.GetValueOrDefault(knob.Id, knob.Neutral)) < 1e-9);
    }

    public static Dictionary<string, double> Neutral()
    {
        return All.ToDictionary(knob => knob.Id, knob => knob.Neutral);
    }

    /// <summary>A saved recipe made whole: knobs it lacks (added since) are neutral, unknown ones are dropped, values are clamped.</summary>
    public static Dictionary<string, double> Complete(IReadOnlyDictionary<string, double>? saved)
    {
        return All.ToDictionary(knob => knob.Id, knob => knob.Clamp(saved is not null && saved.TryGetValue(knob.Id, out var value) ? value : knob.Neutral));
    }
}
