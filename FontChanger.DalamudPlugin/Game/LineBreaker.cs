using System;
using System.Buffers;
using System.Collections.Generic;

using Dalamud.Hooking;

using FFXIVClientStructs.FFXIV.Component.GUI;

using FontChanger.DalamudPlugin.Fonts;
using FontChanger.DalamudPlugin.PluginInterface;
using FontChanger.DalamudPlugin.Utilities;
using FontChanger.DalamudPlugin.Utilities.Unicode;

using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

using TerraFX.Interop.DirectX;

namespace FontChanger.DalamudPlugin.Game;

internal sealed unsafe class LineBreaker : IDisposable
{
    // The game turns the NonBreakingSpace and Hyphen macros into these bytes in the words it splits.
    private const byte NonBreakingSpaceChar = 0x1D;
    private const byte HyphenChar = 0x1E;
    private const int MaxCachedWordRuns = 1024;

    private readonly FontReplacer _replacer;
    private readonly Hook<SplitWordDelegate> _splitWordHook;
    private readonly Func<string, int[]> _findWordStarts;
    private readonly Dictionary<string, int[]> _wordCache = [];

    private readonly List<Unit> _units = [];
    private MyComPtr<IDWriteTextFormat> _wordFormat;
    private bool _wordFormatInitialized;
    private byte[] _bytes = new byte[128];
    private int _byteLength;
    private bool[] _clusterEnd = new bool[128];
    private bool[] _wrapAfter = new bool[128];

    // Decided at a word's first split, as its later splits can't switch to the game's.
    private bool _splittingOwnWord;

    public LineBreaker(FontReplacer replacer)
    {
        this._replacer = replacer;
        this._findWordStarts = this.FindWordStarts;
        this._splitWordHook = Plugin.GameInterop.HookFromAddress<SplitWordDelegate>(AtkFontCodeModule.Addresses.SplitWord.Value, this.SplitWordDetour);
        this._splitWordHook.Enable();
    }

    private delegate uint SplitWordDelegate(AtkFontCodeModule* wrapper, int width, int unused, byte* word, byte* measuredWord, byte lineStart);

    public void Dispose()
    {
        this._splitWordHook.Dispose();
        this._wordFormat.Dispose();
        this._wordCache.Clear();
    }

    // Only words with characters that join clusters or need dictionary breaks (class SA) are split here; the game splits the rest.
    private static bool NeedsClusters(byte* p)
    {
        while (*p != 0)
        {
            if (*p == ReadOnlySeString.Stx)
            {
                var length = GameUtf8.MacroLength(p);
                if (length == 0)
                    return false;
                p += length;
                continue;
            }

            var n = GameUtf8.CharacterLength(p);
            if (n == 0)
                return false;
            if (GameUtf8.TryDecode(p, n, out var rune) &&
                (UnicodeData.GraphemeClusterBreak[rune.Value] is not (
                     UnicodeGraphemeClusterBreak.Other
                     or UnicodeGraphemeClusterBreak.CR
                     or UnicodeGraphemeClusterBreak.LF
                     or UnicodeGraphemeClusterBreak.Control)
                 || UnicodeData.LineBreak[rune.Value] == UnicodeLineBreakClass.SA))
                return true;

            p += n;
        }

        return false;
    }

    private uint SplitWordDetour(AtkFontCodeModule* wrapper, int width, int unused, byte* word, byte* measuredWord, byte lineStart)
    {
        var first = wrapper->ConsumedUnits == 0;
        try
        {
            if (first)
                this._splittingOwnWord = this._replacer.IsEnabled && NeedsClusters(word);
            if (this._splittingOwnWord)
                return this.Split(wrapper, width, word, measuredWord, lineStart != 0);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Splitting a word failed");

            // The game's split can take over only at a word's first split, as later ones index the table it built then.
            if (!first)
            {
                var fit = wrapper->FitUnits(measuredWord, width, wrapper->MaxUnits - wrapper->UsedUnits, null);
                return fit <= 0 ? lineStart != 0 ? 1u : 0u : (uint)fit;
            }

            this._splittingOwnWord = false;
        }

        return this._splitWordHook.Original(wrapper, width, unused, word, measuredWord, lineStart);
    }

    private uint Split(AtkFontCodeModule* wrapper, int width, byte* word, byte* measuredWord, bool lineStart)
    {
        var fit = wrapper->FitUnits(measuredWord, width, wrapper->MaxUnits - wrapper->UsedUnits, null);
        if (fit < 0)
            return 0;

        this.Decode(word);
        var count = this._units.Count;
        if (fit >= count)
            return (uint)count;

        var needed = this._byteLength + 1;
        if (this._clusterEnd.Length < needed)
        {
            this._clusterEnd = new bool[needed * 2];
            this._wrapAfter = new bool[needed * 2];
        }

        this.GetBreaks(this._bytes.AsSpan(0, this._byteLength), this._clusterEnd.AsSpan(0, needed), this._wrapAfter.AsSpan(0, needed));

        var best = LastEndAtOrBefore(this._wrapAfter, fit);

        // At the start of a line something has to go on it: the whole clusters that fit, or the first cluster.
        if (best == 0 && lineStart)
        {
            best = LastEndAtOrBefore(this._clusterEnd, fit);
            for (var k = fit + 1; best == 0 && k <= count; k++)
            {
                if (EndsAt(this._clusterEnd, k))
                    best = k;
            }

            if (best == 0)
                best = count;
        }

        // Macros (colors and the like) right after the break stay with the line they follow, as in the game's split.
        while (best > 0 && best < count && this._units[best].IsMacro)
            best++;

        return (uint)best;

        int LastEndAtOrBefore(bool[] breaks, int last)
        {
            for (var k = last; k > 0; k--)
            {
                if (EndsAt(breaks, k))
                    return k;
            }

            return 0;
        }

        // A macro has no text of its own, so a break after it is at the end of the text before it.
        bool EndsAt(bool[] breaks, int k) => this._units[k - 1].ByteEnd is var end and > 0 && breaks[end];
    }

    // Index i of either span is the boundary after the first i UTF-8 bytes, so both are one longer than the text.
    private void GetBreaks(ReadOnlySpan<byte> bytes, Span<bool> clusterEnd, Span<bool> wrapAfter)
    {
        clusterEnd.Clear();
        wrapAfter.Clear();
        if (bytes.IsEmpty)
            return;

        // A boundary comes before the byte it is at.
        foreach (var offset in new UnicodeGraphemeClusterEnumerator(bytes))
            clusterEnd[offset] = true;

        foreach (var offset in new UnicodeLineBreakEnumerator(bytes, this._findWordStarts))
        {
            if (clusterEnd[offset])
                wrapAfter[offset] = true;
        }
    }

    // Units are counted as the game does (a character or a macro); icon macros take room, so they become U+FFFC in the text.
    private void Decode(byte* p)
    {
        this._units.Clear();
        this._byteLength = 0;
        while (*p != 0)
        {
            if (*p == ReadOnlySeString.Stx)
            {
                var length = GameUtf8.MacroLength(p);
                if (length == 0)
                    break;
                var icon = (MacroCode)p[1] is MacroCode.Icon or MacroCode.Icon2;
                if (icon)
                    this.AppendBytes("\uFFFC"u8);
                this._units.Add(new(!icon, this._byteLength));
                p += length;
                continue;
            }

            var n = GameUtf8.CharacterLength(p);
            if (n == 0)
                break;
            if (*p == NonBreakingSpaceChar)
                this.AppendBytes("\u00A0"u8);
            else if (*p == HyphenChar)
                this.AppendBytes("-"u8);
            else if (GameUtf8.TryDecode(p, n, out _))
                this.AppendBytes(new(p, n));
            else
                this.AppendBytes("\uFFFD"u8);

            this._units.Add(new(false, this._byteLength));
            p += n;
        }
    }

    private void AppendBytes(ReadOnlySpan<byte> data)
    {
        var needed = this._byteLength + data.Length;
        if (this._bytes.Length < needed)
            Array.Resize(ref this._bytes, Math.Max(needed, this._bytes.Length * 2));
        data.CopyTo(this._bytes.AsSpan(this._byteLength));
        this._byteLength = needed;
    }

    private int[] FindWordStarts(string text)
    {
        if (this._wordCache.TryGetValue(text, out var starts))
            return starts;

        starts = this.FindWordStartsDirectWrite(text);
        if (this._wordCache.Count >= MaxCachedWordRuns)
            this._wordCache.Clear();
        this._wordCache.Add(text, starts);
        return starts;
    }

    private int[] FindWordStartsDirectWrite(string text)
    {
        if (text.Length < 2 || !this.EnsureWordFormat())
            return [];

        using var layout = default(MyComPtr<IDWriteTextLayout>);
        fixed (char* p = text)
        {
            if (this._replacer.Services.Factory.CreateTextLayout(
                    p,
                    (uint)text.Length,
                    this._wordFormat.Value,
                    float.MaxValue,
                    float.MaxValue,
                    layout.GetAddressOf()).FAILED)
                return [];
        }

        uint count;
        layout.Value->GetClusterMetrics(null, 0, &count);
        var metrics = ArrayPool<DWRITE_CLUSTER_METRICS>.Shared.Rent((int)count);
        try
        {
            fixed (DWRITE_CLUSTER_METRICS* m = metrics)
            {
                if (layout.Value->GetClusterMetrics(m, count, &count).FAILED)
                    return [];
            }

            var starts = new List<int>();
            var position = 0;
            foreach (ref readonly var cluster in metrics.AsSpan(0, (int)count))
            {
                position += cluster.length;
                if (cluster.canWrapLineAfter != 0 && position < text.Length)
                    starts.Add(position);
            }

            return [.. starts];
        }
        finally
        {
            ArrayPool<DWRITE_CLUSTER_METRICS>.Shared.Return(metrics);
        }
    }

    private bool EnsureWordFormat()
    {
        if (this._wordFormatInitialized)
            return this._wordFormat;
        this._wordFormatInitialized = true;

        try
        {
            fixed (char* family = "Segoe UI")
            fixed (char* locale = "en-us")
            {
                this._replacer.Services.Factory.CreateTextFormat(
                    family,
                    null,
                    DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_NORMAL,
                    DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL,
                    DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL,
                    12,
                    locale,
                    this._wordFormat.GetAddressOf()).ThrowOnError();
            }

            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "DirectWrite is unavailable; SA text is not broken between words");
            this._wordFormat.Dispose();
            return false;
        }
    }

    // IsMacro is set only for macros that take no room; ByteEnd indexes the UTF-8 buffer.
    private readonly record struct Unit(bool IsMacro, int ByteEnd);
}
