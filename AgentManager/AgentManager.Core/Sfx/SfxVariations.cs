namespace AgentManager.Core.Sfx;

/// <summary>One baked variation of a clip: its pitch offset and the seed its noise textures (fry, rasp, room) are drawn from.</summary>
public sealed record SfxVariation(double PitchOffset, int Seed);

/// <summary>
/// Variations are baked into separate files because a project's sound events often pick a file and do not randomise
/// pitch at run time. Offsets are spread evenly across ±spread and jittered, so five variations
/// are five audibly different takes rather than five random draws that may land together; the first is the clip as set.
/// </summary>
public static class SfxVariations
{
    public const int MAX_COUNT = 12;

    private const int FIRST_SEED = 1337;

    public static IReadOnlyList<SfxVariation> Make(int count, double spread, int seed)
    {
        count = Math.Clamp(count, 1, MAX_COUNT);
        var random = new Random(seed);
        var made = new List<SfxVariation>(count) { new(0, FIRST_SEED) };
        if (count == 1)
        {
            return made;
        }

        var others = count - 1;
        var slots = Enumerable.Range(0, others).Select(i => others == 1 ? (random.Next(2) == 0 ? -1.0 : 1.0) : -1 + (2.0 * i / (others - 1))).ToList();
        var step = others == 1 ? 0 : 2.0 / (others - 1);
        foreach (var slot in slots.OrderBy(_ => random.Next()))
        {
            var jittered = Math.Clamp(slot + ((random.NextDouble() - 0.5) * step * 0.5), -1, 1);
            made.Add(new SfxVariation(Math.Round(jittered * spread, 2), random.Next(1, int.MaxValue)));
        }

        return made;
    }
}
