using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;

using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

using FontChanger.DalamudPlugin.Fonts.Faces.Sources;
using FontChanger.DalamudPlugin.Fonts.Faces.Sources.Nominal;
using FontChanger.DalamudPlugin.Fonts.Records;
using FontChanger.DalamudPlugin.Fonts.Text;
using FontChanger.DalamudPlugin.Game;
using FontChanger.DalamudPlugin.PluginInterface;
using FontChanger.DalamudPlugin.Utilities;
using FontChanger.Presets.Enums;
using FontChanger.Presets.Records;

namespace FontChanger.DalamudPlugin.Fonts.Faces;

/// <summary>
/// As xivres merged_fixed_size_font, elements take codepoints in order: AddNew those no earlier element has, AddAll any,
/// Replace only those an earlier element has.
/// </summary>
internal sealed unsafe class LoadedFont
{
    private readonly DirectWriteServices _services;
    private readonly Font _def;
    private readonly SystemFallbackFonts _fallbackFonts;
    private readonly bool _systemFallback;

    // Shared by the fonts made together, and owns their sources and probes.
    private readonly FaceSourceCache _sources;

    // The font's sizes are relative to its first element's.
    private readonly float _referenceSize;

    // The first installed font's element: system fallback matches its family, and its DWRITE_MEASURING_MODE is the whole font's.
    private readonly LoadedFontElement? _primary;
    private readonly int _measureMode;

    // Without the elements that couldn't be set up.
    private readonly LoadedFontElement[] _elements;
    private readonly LoadedFontElement _gameElement;
    private readonly Dictionary<(string Family, int Weight, int Stretch, int Style, float Scale), LoadedFontElement> _fallbackElements = [];

    // Fallback fonts fitted as chain items would be, on the first character each draws.
    private readonly Dictionary<(string Family, int Weight, int Stretch, int Style), LoadedFontElement[]> _fittedFallback = [];
    private IFontProbe? _drawnProbe;
    private readonly Dictionary<(Pointer<AtkFontManager.Font> Game, Rune Rune), LoadedFontElement?> _elementCache = [];
    private readonly Dictionary<(float Px, Pointer<AtkFontManager.Font> Game), FontAlignment> _alignments = [];
    private int? _ownCodepointCount;

    /// <summary>An element that can't be set up is left out with a warning; throws if none of them can.</summary>
    public LoadedFont(DirectWriteServices services, Font def, bool systemFallback, SystemFallbackFonts fallbackFonts, FaceSourceCache sources)
    {
        this._services = services;
        this._def = def;
        this._systemFallback = systemFallback;
        this._fallbackFonts = fallbackFonts;
        this._sources = sources;
        this._referenceSize = def.Elements.Count != 0 && def.Elements[0].Size > 0 ? def.Elements[0].Size : 1;
        this._gameElement = new(new() { Size = this._referenceSize, Source = ElementSource.Game }, null, this._referenceSize);

        // The first installed font's measuring mode is known before the sources are made with it, as shared sources can't change it afterwards.
        var installed = def.Elements.Select(e => e.Source is ElementSource.DirectWrite or ElementSource.FreeType && services.HasFamily(e.Lookup.FamilyName)).ToArray();
        var first = Array.IndexOf(installed, true);
        this._measureMode = first < 0 ? 0 : def.Elements[first].DirectWrite.MeasureMode;

        var elements = new List<LoadedFontElement>();
        for (var i = 0; i < def.Elements.Count; i++)
        {
            var e = def.Elements[i];
            try
            {
                var element = new LoadedFontElement(e, this.CreateSource(e), this._referenceSize);
                elements.Add(element);
                if (this._primary is null && installed[i])
                    this._primary = element;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "{font}: element {index} ({family}) can't be set up and is left out", def.Name, i + 1, e.Lookup.FamilyName);
            }
        }

        if (elements.Count == 0 && def.Elements.Count != 0)
            throw new InvalidOperationException("None of its elements can be set up.");
        this._elements = elements.ToArray();
    }

    /// <summary>Excludes codepoints drawn with the game's glyphs.</summary>
    public int OwnCodepointCount => this._ownCodepointCount ??= this.CountOwnCodepoints();

    public static LoadedFont CreateGame(DirectWriteServices services, bool systemFallback, SystemFallbackFonts fallbackFonts, FaceSourceCache sources)
    {
        var element = new FontElement { Size = 1, Source = ElementSource.Game, Ranges = RuneRange.From(0, 0x10FFFF) };
        return new(services, new() { Name = "(game)", Elements = [element] }, systemFallback, fallbackFonts, sources);
    }

    /// <summary>A game font was rebuilt, possibly from another file, so which of its glyphs exist is looked up again.</summary>
    public void ForgetGameFonts()
    {
        this._elementCache.Clear();
        this._alignments.Clear();
    }

    /// <summary>Does the slow parts of the first lookups ahead, on the thread the font is made on.</summary>
    public void Prepare()
    {
        _ = this.OwnCodepointCount;
        if (!this._systemFallback || this.GetGameSize() <= 0)
            return;
        try
        {
            _ = this.OpenFittingProbes();
        }
        catch (Exception)
        {
            // GetFittedFallback tries again, and logs why.
        }
    }

    public bool TryGetElement(ReadOnlySpan<Rune> grapheme, AtkFontManager.Font* game, [NotNullWhen(true)] out LoadedFontElement? element)
    {
        element = null;
        if (grapheme.IsEmpty)
            return false;

        if (grapheme.Length == 1)
        {
            var key = ((Pointer<AtkFontManager.Font>)game, grapheme[0]);
            if (!this._elementCache.TryGetValue(key, out element))
            {
                element = this.FindElement(grapheme, game);
                this._elementCache[key] = element;
            }

            return element is not null;
        }

        element = this.FindAssigned(grapheme, game) ?? (this.TryGetElement(grapheme[..1], game, out var first) ? first : null);
        return element is not null;
    }

    public (int Ascent, int LineHeight) GetLineMetrics(float px, AtkFontManager.Font* game)
    {
        var (ascent, lineHeight) = this._elements.Length == 0 ? (0, 0) : GetElementMetrics(this._elements[0], px, game);
        if (lineHeight <= 0)
        {
            // Segoe UI's proportions.
            ascent = (int)MathF.Ceiling(px * 1.08f);
            lineHeight = (int)MathF.Ceiling(px * 1.33f);
        }

        return (ascent, lineHeight);
    }

    public FontAlignment GetAlignment(float px, AtkFontManager.Font* game)
    {
        var key = (px, (Pointer<AtkFontManager.Font>)game);
        if (this._alignments.TryGetValue(key, out var known))
            return known;

        var (ascent, lineHeight) = this.GetLineMetrics(px, game);
        var first = this._elements.Length == 0 ? null : this._elements[0];
        return this._alignments[key] = new(
            ascent,
            lineHeight,
            first?.GetRomanBaselineY(px, ascent) ?? ascent,
            first?.GetIdeographicCenterY(px, ascent, lineHeight) ?? lineHeight / 2f,
            this._def.Alignment);
    }

    /// <summary>False means the game's glyph is used.</summary>
    public bool TryRasterize(Rune rune, float px, AtkFontManager.Font* game, bool bold, out RasterGlyph glyph)
    {
        glyph = default;
        if (!this.TryGetElement([rune], game, out var element) || element.Source is not { } source)
            return false;
        if (bold)
            source = source.GetBold();

        var id = source.GetGlyphId(element.GetDrawnCodepoint(rune));
        if (id == 0)
            return false;

        var elementPx = element.GetPx(px);
        ReadOnlySpan<uint> ids = [id];
        ReadOnlySpan<float> advances = [source.GetAdvance(elementPx, id)];
        var run = new GlyphRun(ids, advances);
        if (source.Rasterize(elementPx, run) is not { } raw)
            return false;

        glyph = element.Wrap(raw, px, this.GetAlignment(px, game), source, run);
        return true;
    }

    /// <summary>As FontChanger's FontElement::GetBaseFont; null for the replaced game font.</summary>
    private IFaceSource? CreateSource(FontElement def)
    {
        // FontChanger's game font elements name a family read from the game's files; those made here name none and mean
        // the replaced font.
        if (def is { Source: ElementSource.Game, Lookup.FamilyName.Length: 0 })
            return null;

        def = def with { DirectWrite = def.DirectWrite with { MeasureMode = this._measureMode } };
        var fontName = this._def.Name;
        var source = this._sources.GetOrCreate(
            def,
            () => def.Source switch
            {
                ElementSource.Game => (IFaceSource?)GameFontDataFaceSource.Create(def, this._sources, fontName) ?? new EmptyFaceSource(def.Size, def.EmptyAscent, def.EmptyLineHeight),
                ElementSource.DirectWrite or ElementSource.FreeType => (IFaceSource?)OutlineFaceSource.Create(this._services, def, fontName) ?? new EmptyFaceSource(0, 0, 0),
                ElementSource.GlyphImages => ImageFaceSource.Create(def, this._services.Images),
                _ => new EmptyFaceSource(def.Size, def.EmptyAscent, def.EmptyLineHeight),
            })!;

        // As in FontChanger, glyphs are merged only around fonts that draw outlines or images.
        if (def.GlyphMerging is not { } merging || def.Source is not (ElementSource.DirectWrite or ElementSource.FreeType or ElementSource.GlyphImages))
            return source;
        return this._sources.Own(MergedGlyphFaceSource.Create(source, def, merging, this._services, fontName));
    }

    // The size of the game font of the font's name; 0 if there is none.
    private float GetGameSize() => GameFontTable.TryGetSize(this._def.Name, out var size) ? size : 0;

    /// <summary>Returns the drawn probe.</summary>
    private IFontProbe OpenFittingProbes()
    {
        _ = this._sources.GetGameProbe(this._def.Name);
        return this._drawnProbe ??= FontsFromSystemFont.ProbeFont(this._def, this.TryOpenProbe);
    }

    private static (int Ascent, int LineHeight) GetElementMetrics(LoadedFontElement element, float px, AtkFontManager.Font* game)
    {
        if (!element.DrawsGame)
            return element.GetLineMetrics(px);
        if (game is null || game->Size <= 0)
            return (0, 0);
        var scale = element.GetPx(px) / game->Size;
        return ((int)Misc.StdRound(game->Ascent * scale), (int)Misc.StdRound(game->LineHeight * scale));
    }

    private static bool Has(LoadedFontElement element, ReadOnlySpan<Rune> grapheme, AtkFontManager.Font* game)
    {
        foreach (var rune in grapheme)
        {
            var has = element.DrawsGame
                          ? element.Def.Contains(rune) && game is not null && game->FindGlyph(rune) is not null
                          : element.Has(rune);
            if (!has)
                return false;
        }

        return true;
    }

    private int CountOwnCodepoints()
    {
        var ranges = new List<RuneRange>();
        foreach (var e in this._elements)
        {
            if (e.Source is not { } source || source.CodepointRanges.Count == 0 || e.Def.Ranges.Count == 0)
                continue;
            ranges.AddRange(e.Def.Ranges.Intersect(source.CodepointRanges));
        }

        var count = 0;
        foreach (var r in ranges.Coalesce())
            count += r.Last.Value - r.First.Value + 1;
        return count;
    }

    private LoadedFontElement? FindElement(ReadOnlySpan<Rune> grapheme, AtkFontManager.Font* game)
    {
        if (this.FindAssigned(grapheme, game) is { } assigned)
            return assigned;
        return this._systemFallback ? this.GetFallbackElement(grapheme) : this._gameElement;
    }

    private LoadedFontElement? FindAssigned(ReadOnlySpan<Rune> grapheme, AtkFontManager.Font* game)
    {
        LoadedFontElement? assigned = null;
        foreach (var e in this._elements)
        {
            var mode = e.Def.MergeMode;
            if ((mode == CodepointMergeMode.AddNew && assigned is not null) || (mode == CodepointMergeMode.Replace && assigned is null))
                continue;
            if (Has(e, grapheme, game))
                assigned = e;
        }

        return assigned;
    }

    private LoadedFontElement? GetFallbackElement(ReadOnlySpan<Rune> grapheme)
    {
        Span<char> text = stackalloc char[grapheme.Length * 2];
        var length = 0;
        foreach (var rune in grapheme)
            length += rune.EncodeToUtf16(text[length..]);

        var baseFamily = this._primary?.Def.Lookup.FamilyName ?? SystemFallbackFonts.DefaultBaseFamily;
        if (this._fallbackFonts.Find(text[..length], baseFamily) is not (var lookup, var scale))
            return null;

        var fitted = this.GetFittedFallback(lookup);
        for (var i = fitted.Length - 1; i >= 0; i--)
        {
            if (fitted[i].Has(grapheme[0]))
                return fitted[i];
        }

        // Private-use characters, and fonts that aren't a game font's, keep DirectWrite's scale.
        var key = (lookup.FamilyName.ToLowerInvariant(), lookup.Weight, lookup.Stretch, lookup.Style, scale);
        if (!this._fallbackElements.TryGetValue(key, out var element))
        {
            var primary = this._primary?.Def;
            var size = (primary?.Size ?? this._referenceSize) * scale;
            var dw = primary?.DirectWrite ?? DirectWriteParams.Default;

            // Rendered as the fallback font's own bitmaps and gasp table want at its size, not as the primary element's.
            if (this.TryOpenProbe(lookup, out var probe))
                dw = dw with { RenderMode = FontsFromSystemFont.GetRenderMode(probe, size) };
            var def = new FontElement
            {
                Size = size,
                Source = ElementSource.DirectWrite,
                Lookup = lookup,
                Ranges = RuneRange.From(0, 0x10FFFF),
                DirectWrite = dw,
            };
            element = new(def, this.CreateSource(def), this._referenceSize);
            this._fallbackElements.Add(key, element);
        }

        return element.Source is not null && element.Has(grapheme[0]) ? element : null;
    }

    // Fitted to the size the font's chain items were made at, the game font's.
    private LoadedFontElement[] GetFittedFallback(LookupStruct lookup)
    {
        var key = (lookup.FamilyName.ToLowerInvariant(), lookup.Weight, lookup.Stretch, lookup.Style);
        if (this._fittedFallback.TryGetValue(key, out var fitted))
            return fitted;

        fitted = [];
        try
        {
            var size = this.GetGameSize();
            if (size > 0)
            {
                var drawnProbe = this.OpenFittingProbes();
                fitted = FontsFromSystemFont.MakeFallbackElements(this._def, size, lookup, this.TryOpenProbe, drawnProbe, this._sources.GetGameProbe(this._def.Name))
                                            .Select(e => new LoadedFontElement(e, this.CreateSource(e), this._referenceSize))
                                            .ToArray();
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Fitting {family} for {font} failed; it is drawn at DirectWrite's scale", lookup.FamilyName, this._def.Name);
        }

        this._fittedFallback.Add(key, fitted);
        return fitted;
    }

    private bool TryOpenProbe(LookupStruct lookup, [NotNullWhen(true)] out IFontProbe? probe) =>
        this._sources.TryOpenProbe(this._services, lookup, out probe);
}
