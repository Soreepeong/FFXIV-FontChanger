using System;
using System.Diagnostics.CodeAnalysis;

using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Fonts.Rasterization;
using FontChanger.DalamudPlugin.Fonts.Text;
using FontChanger.DalamudPlugin.Utilities;
using FontChanger.Presets.Records;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.DirectX.DirectX;

namespace FontChanger.DalamudPlugin.Fonts;

internal sealed unsafe class DirectWriteServices : IDisposable
{
    private MyComPtr<IDWriteFactory7> _factory;
    private MyComPtr<IDWriteFontCollection3> _systemFonts;
    private MyComPtr<IDWriteTextAnalyzer> _analyzer;

    public DirectWriteServices()
    {
        try
        {
            var iid = IID.IID_IDWriteFactory7;
            // Isolated, as a shared factory keeps remapping the font cache service's cache as new sizes are shaped, which stalls for tens of
            // milliseconds.
            fixed (IDWriteFactory7** factory = this._factory)
                DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_ISOLATED, &iid, (IUnknown**)factory).ThrowOnError();
            fixed (IDWriteTextAnalyzer** analyzer = this._analyzer)
                this._factory.Value->CreateTextAnalyzer(analyzer).ThrowOnError();

            // Weight, stretch and style families, as the newer overloads (which take a family model) don't make by default.
            using var systemFonts = default(MyComPtr<IDWriteFontCollection>);
            this._factory.Value->GetSystemFontCollection(systemFonts.GetAddressOf(), BOOL.FALSE).ThrowOnError();
            systemFonts.CopyTo(ref this._systemFonts).ThrowOnError();

            this.TextAnalyzer = new(this);
            this.FreeType = new();
            this.DirectWrite = new(this._factory.Value, this.FreeType);
            this.Images = new();
        }
        catch
        {
            this.Dispose();
            throw;
        }
    }

    public ref IDWriteFactory7 Factory => ref *this._factory.Value;

    public ref IDWriteTextAnalyzer Analyzer => ref *this._analyzer.Value;

    public ref IDWriteFontCollection3 SystemCollection => ref *this._systemFonts.Value;

    public DirectWriteTextAnalyzer TextAnalyzer { get; }

    public DirectWriteGlyphRasterizer DirectWrite { get; }

    public FreeTypeGlyphRasterizer FreeType { get; }

    public ImageRenderer Images { get; }

    public SubpixelOrder SubpixelOrder
    {
        get => this.FreeType.SubpixelOrder;
        set => this.FreeType.SubpixelOrder = value;
    }

    public bool HasFamily(string familyName)
    {
        uint index;
        BOOL exists;
        fixed (char* name = familyName)
            return this._systemFonts.Value->FindFamilyName(name, &index, &exists).SUCCEEDED && exists;
    }

    /// <summary>The closest match, simulated if the family lacks it.</summary>
    public bool TryFindFont(LookupStruct lookup, out MyComPtr<IDWriteFont3> match)
    {
        match = default;
        uint index;
        fixed (char* name = lookup.FamilyName)
        {
            BOOL exists;
            if (this._systemFonts.Value->FindFamilyName(name, &index, &exists).FAILED || !exists)
                return false;
        }

        using var fontFamily = default(MyComPtr<IDWriteFontFamily2>);
        if (this._systemFonts.Value->GetFontFamily(index, fontFamily.GetAddressOf()).FAILED)
            return false;
        var font = default(MyComPtr<IDWriteFont3>);
        if (GetFirstMatchingFont(
                fontFamily.Value,
                (DWRITE_FONT_WEIGHT)lookup.Weight,
                (DWRITE_FONT_STRETCH)lookup.Stretch,
                (DWRITE_FONT_STYLE)lookup.Style,
                font.GetAddressOf()).FAILED)
        {
            font.Dispose();
            return false;
        }

        match = font;
        return true;
    }

    public bool TryOpenProbe(LookupStruct lookup, [NotNullWhen(true)] out FontProbe? probe)
    {
        probe = null;
        if (!this.TryFindFont(lookup, out var match))
            return false;

        using var font = match;
        var face = default(MyComPtr<IDWriteFontFace5>);
        if (font.Value->CreateFontFace(face.GetAddressOf()).FAILED)
            return false;

        probe = new(face);
        return true;
    }

    public void Dispose()
    {
        ((IDisposable?)this.Images)?.Dispose();
        ((IDisposable?)this.FreeType)?.Dispose();
        this._analyzer.Dispose();
        this._systemFonts.Dispose();
        this._factory.Dispose();
    }

    private static HRESULT GetFirstMatchingFont(
        IDWriteFontFamily2* family,
        DWRITE_FONT_WEIGHT weight,
        DWRITE_FONT_STRETCH stretch,
        DWRITE_FONT_STYLE style,
        IDWriteFont3** matchingFont)
    {
        using var font = default(MyComPtr<IDWriteFont>);
        var hr = family->GetFirstMatchingFont(weight, stretch, style, font.GetAddressOf());
        if (hr.FAILED)
            return hr;
        var iid = IID.IID_IDWriteFont3;
        return font.Value->QueryInterface(&iid, (void**)matchingFont);
    }
}
