using System;
using System.Collections.Generic;
using System.Linq;

using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Fonts.Faces;
using FontChanger.DalamudPlugin.Fonts.Text;

namespace FontChanger.DalamudPlugin.Fonts;

/// <summary>Fonts made together, sharing their face sources.</summary>
internal sealed class LoadedFontSet : IDisposable
{
    private bool? _hasNamePlateFaces;

    private LoadedFontSet(FaceSourceCache sources) => this.Sources = sources;

    public FaceSourceCache Sources { get; }

    /// <summary>Gets the font of the game fonts the preset has no font of.</summary>
    public LoadedFont Game { get; private set; } = null!;

    public Dictionary<TextFace, Dictionary<string, LoadedFont>> Faces { get; } = [];

    private IEnumerable<LoadedFont> All => this.Faces.Values.SelectMany(f => f.Values).Append(this.Game);

    /// <summary>Only the game font's, to which the others are added.</summary>
    public static LoadedFontSet CreateGame(DirectWriteServices services, bool systemFallback, SystemFallbackFonts fallbackFonts, FaceSourceCache? sources = null)
    {
        var set = new LoadedFontSet(sources ?? new());
        set.Game = LoadedFont.CreateGame(services, systemFallback, fallbackFonts, set.Sources);
        return set;
    }

    public bool HasOwnFonts(TextFace face) => face != TextFace.Default && this.Faces.ContainsKey(face);

    // A plate whose own face has no fonts still picks a copy in the nameplates' atlas, which its title's glyphs must be in. The faces
    // are complete once the set is handed to the main thread.
    public bool HasFonts(TextFace face) =>
        face == TextFace.Default ||
        this.Faces.ContainsKey(face) ||
        (face == TextFace.NamePlate && (this._hasNamePlateFaces ??= this.Faces.Keys.Any(TextFaceNames.IsNamePlates)));

    public TextFace ResolveFace(TextFace face)
    {
        while (!this.HasFonts(face))
            face = TextFaceNames.FallbackOf(face);
        return face;
    }

    public LoadedFont FontOf(string fontName, TextFace face)
    {
        while (true)
        {
            if (this.Faces.TryGetValue(face, out var fonts) && fonts.GetValueOrDefault(fontName) is { } font)
                return font;
            if (face == TextFace.Default)
                return this.Game;
            face = TextFaceNames.FallbackOf(face);
        }
    }

    /// <summary>A game font was rebuilt, possibly from another file.</summary>
    public void ForgetGameFonts()
    {
        foreach (var font in this.All)
            font.ForgetGameFonts();
    }

    public void Dispose() => this.Sources.Dispose();
}
