using System;
using System.Collections.Generic;
using System.Text;

using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

using FontChanger.DalamudPlugin.Fonts.Faces;
using FontChanger.DalamudPlugin.Fonts.Records;
using FontChanger.DalamudPlugin.Utilities;

namespace FontChanger.DalamudPlugin.Fonts;

/// <summary>Shared by the copies of a family's fonts of one size, such as a font and its lobby version.</summary>
/// <remarks>A bold one keeps the upright one's line metrics, so that lines partly in bold line up.</remarks>
internal sealed unsafe class SizedFont(
    float px,
    int ascent,
    int lineHeight,
    GlyphAtlas atlas,
    IReadOnlyList<(LoadedFont Font, Pointer<AtkFontManager.Font> Game)> fonts,
    bool bold,
    FrameState state)
{
    private readonly Dictionary<Rune, GlyphPick> _picks = [];

    public bool Bold { get; } = bold;

    public GlyphAtlas Atlas { get; } = atlas;

    public float Px { get; } = px;

    public int Ascent { get; } = ascent;

    public int LineHeight { get; } = lineHeight;

    /// <summary>Largest first; only the font itself at the size of one of the family's fonts.</summary>
    public IReadOnlyList<(LoadedFont Font, Pointer<AtkFontManager.Font> Game)> Fonts { get; } = fonts;

    /// <summary>A character's glyph, whatever made it, by packed UTF-8 value; 0 if none could be made.</summary>
    /// <remarks>Holds each glyph once. The registry sweeps it, against one capacity for every sized font.</remarks>
    public AgedMap<uint, Pointer<AtkFontManager.Glyph>> Glyphs { get; } = new(state, int.MaxValue);

    /// <summary>
    /// Of several fonts, the largest whose element other than the game's has the grapheme, else the game's, else one without
    /// any for it.
    /// </summary>
    public GlyphPick Pick(ReadOnlySpan<Rune> grapheme)
    {
        if (grapheme.Length == 1 && this._picks.TryGetValue(grapheme[0], out var known))
            return known;

        GlyphPick? none = null, game = null, own = null;
        foreach (var (font, original) in this.Fonts)
        {
            font.TryGetElement(grapheme, original, out var element);
            if (element is { DrawsGame: false })
            {
                own = new(font, original, element);
                break;
            }

            if (element is null)
                none ??= new(font, original, null);
            else
                game ??= new(font, original, element);
        }

        var pick = own ?? game ?? none ?? new GlyphPick(this.Fonts[0].Font, this.Fonts[0].Game, null);
        if (grapheme.Length == 1)
            this._picks.Add(grapheme[0], pick);
        return pick;
    }
}
