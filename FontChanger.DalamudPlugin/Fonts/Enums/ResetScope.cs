namespace FontChanger.DalamudPlugin.Fonts.Enums;

/// <summary>How much is made again, ordered from narrowest to broadest.</summary>
internal enum ResetScope
{
    None = 0,

    /// <summary>Only what keeps text laid out (nameplates, the chat log) lays it out again.</summary>
    Text = 1,

    Glyphs = 2,

    /// <summary>Also everything made from the game's fonts.</summary>
    SizedFonts = 3,

    Atlases = 4,
}

internal static class ResetScopeExtensions
{
    public static ResetScope Combine(this ResetScope a, ResetScope b) => a >= b ? a : b;
}
