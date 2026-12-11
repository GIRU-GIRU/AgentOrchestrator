using AgentManager.Core.Model;

namespace AgentManager.Core.State;

/// <summary>A look the whole window can take; its rules live in <c>wwwroot/css/skin-&lt;Id&gt;.css</c>, scoped on <c>html[data-skin]</c>.
/// <paramref name="Ground"/> is its page background, which the window and WebView2 show before the page first paints.</summary>
public sealed record Skin(string Id, string Name, string Hint, string Ground);

public static class Skins
{
    public const string STANDARD = "default";

    public const string MEDIEVAL_RETRO = "medieval-retro";

    /// <summary>The look a new install starts in, and the one a missing or unknown id falls back to; it comes first in <see cref="ALL"/>.</summary>
    public const string DEFAULT = MEDIEVAL_RETRO;

    public static readonly IReadOnlyList<Skin> ALL =
    [
        new(MEDIEVAL_RETRO, "Medieval Retro", "gold, iron and the sword", "#0C0C0C"),
        new(STANDARD, "Standard", "the plain look", "#0B0F17"),
    ];

    /// <summary>A missing or unknown id, from an older or newer build's state file, is the default look.</summary>
    public static Skin Of(string? id)
    {
        return ALL.FirstOrDefault(skin => skin.Id == id) ?? ALL[0];
    }

    /// <summary>The word a working card's sword line shows in Medieval Retro, in the words of the thinking mod in <c>ClaudeMods/</c>.</summary>
    public static string ForgeWord(Activity activity, bool isOnSubagents)
    {
        if (isOnSubagents)
        {
            return "SUMMONING";
        }

        return activity switch
        {
            Activity.Code => "SCRIBING",
            Activity.Test => "DIVINING",
            Activity.Build => "SMELTING",
            Activity.Tools => "FORGING",
            Activity.Lane => "SMITHING",
            _ => "PONDERING",
        };
    }
}
