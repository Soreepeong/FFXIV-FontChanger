using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Dalamud.Interface.GameFonts;

using FontChanger.DalamudPlugin.Fonts.Records;
using FontChanger.DalamudPlugin.PluginInterface;
using FontChanger.DalamudPlugin.Utilities;
using FontChanger.Presets.Records;

namespace FontChanger.DalamudPlugin.Fonts.Faces.Sources.Nominal;

internal sealed class GameFontDataFaceSource : BitmapFaceSource
{
    private readonly FdtReader _fdt;
    private readonly FaceSourceCache _sources;
    private readonly string _textures;
    private readonly float _size;
    private IReadOnlyList<RuneRange>? _codepointRanges;

    private GameFontDataFaceSource(FdtReader fdt, FaceSourceCache sources, string textures, float size)
    {
        this._fdt = fdt;
        this._sources = sources;
        this._textures = textures;
        this._size = size;
    }

    public override IReadOnlyList<RuneRange> CodepointRanges =>
        this._codepointRanges ??= this._fdt.Glyphs
                                      .Where(static g => Rune.IsValid(g.CharInt))
                                      .Select(static g => new RuneRange(new(g.CharInt), new(g.CharInt)))
                                      .Coalesce();

    public static GameFontDataFaceSource? Create(FontElement def, FaceSourceCache sources, string fontName)
    {
        // On a tie, the smaller: fonts are listed smallest first.
        var gameFont = GameFonts.FontsOf(def.Lookup.FamilyName).MinBy(f => MathF.Abs(f.Size - def.Size));
        if (gameFont is null)
        {
            Plugin.Log.Warning("{font}: {family} isn't a game font family", fontName, def.Lookup.FamilyName);
            return null;
        }

        try
        {
            var file = Plugin.DataManager.GetFile($"common/font/{gameFont.Name}.fdt") ?? throw new InvalidOperationException("The file isn't in the game's data.");
            return new(new(file.Data), sources, gameFont.Textures, def.Size);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "{font}: the game font {name} can't be read", fontName, gameFont.Name);
            return null;
        }
    }

    public override uint GetGlyphId(Rune rune) => this._fdt.FindGameGlyph(rune.Value) is not null ? (uint)rune.Value : 0;

    public override float GetAdvance(float px, uint glyphId) => this._fdt.FindGameGlyph((int)glyphId) is { } g ? g.AdvanceWidth * this.GetScale(px) : 0;

    public override (int Ascent, int LineHeight) GetLineMetrics(float px)
    {
        var scale = this.GetScale(px);
        var header = this._fdt.FontHeader;
        return ((int)Misc.StdRound(header.Ascent * scale), (int)Misc.StdRound(header.LineHeight * scale));
    }

    protected override RasterGlyph? RasterizeGlyph(float px, uint glyphId)
    {
        if (this._fdt.FindGameGlyph((int)glyphId) is not { } g ||
            this._sources.GetGameTexture(this._textures.Replace("{}", (g.TextureFileIndex + 1).ToString())) is not (var pixels, var width, var height))
            return null;

        var alpha = new byte[g.BoundingWidth * g.BoundingHeight];
        for (var y = 0; y < g.BoundingHeight && g.TextureOffsetY + y < height; y++)
        {
            for (var x = 0; x < g.BoundingWidth && g.TextureOffsetX + x < width; x++)
                alpha[(y * g.BoundingWidth) + x] = pixels[((((g.TextureOffsetY + y) * width) + g.TextureOffsetX + x) * 4) + g.TextureChannelByteIndex];
        }

        var glyph = new RasterGlyph(g.AdvanceWidth, 0, g.CurrentOffsetY - this._fdt.FontHeader.Ascent, g.BoundingWidth, g.BoundingHeight, alpha);
        var scale = this.GetScale(px);
        return scale == 1 ? glyph : glyph.Scaled(scale, 0, 0) with { Advance = (int)Misc.StdRound(g.AdvanceWidth * scale) };
    }

    // 1 within the half-pixel rounding of copy sizes, so that those draw the font's own glyphs.
    private float GetScale(float px)
    {
        var scale = this._size > 0 ? px / this._size : 1;
        var size = this._fdt.FontHeader.Size;
        return MathF.Abs((scale * size) - size) <= 0.25f ? 1 : scale;
    }
}
