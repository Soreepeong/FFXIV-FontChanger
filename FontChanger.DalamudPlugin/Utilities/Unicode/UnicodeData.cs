using System;

using JetBrains.Annotations;

namespace FontChanger.DalamudPlugin.Utilities.Unicode;

/// <summary>Stores Unicode data.</summary>
public static partial class UnicodeData
{
    /// <summary>Gets the <c>Line_Break</c>.</summary>
    [GeneratedUnicodeData("LineBreak.txt", UnicodeLineBreakClass.XX)]
    public static partial UnicodePropertyTable<UnicodeLineBreakClass> LineBreak { get; }

    /// <summary>Gets the <c>East_Asian_Width</c>.</summary>
    [GeneratedUnicodeData("EastAsianWidth.txt", UnicodeEastAsianWidthClass.N)]
    public static partial UnicodePropertyTable<UnicodeEastAsianWidthClass> EastAsianWidth { get; }

    /// <summary>Gets the <c>General_Category</c>.</summary>
    [GeneratedUnicodeData("DerivedGeneralCategory.txt", UnicodeGeneralCategory.Cn)]
    public static partial UnicodePropertyTable<UnicodeGeneralCategory> GeneralCategory { get; }

    /// <summary>Gets the emoji properties.</summary>
    [GeneratedUnicodeData("emoji-data.txt", UnicodeEmojiProperty.None)]
    public static partial UnicodePropertyTable<UnicodeEmojiProperty> EmojiProperty { get; }

    /// <summary>Gets the <c>Grapheme_Cluster_Break</c>.</summary>
    [GeneratedUnicodeData("GraphemeBreakProperty.txt", UnicodeGraphemeClusterBreak.Other)]
    public static partial UnicodePropertyTable<UnicodeGraphemeClusterBreak> GraphemeClusterBreak { get; }

    /// <summary>Gets the <c>Indic_Conjunct_Break</c>.</summary>
    [GeneratedUnicodeData("IndicConjunctBreak.txt", UnicodeIndicConjunctBreak.None)]
    public static partial UnicodePropertyTable<UnicodeIndicConjunctBreak> IndicConjunctBreak { get; }

    [AttributeUsage(AttributeTargets.Property)]
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class GeneratedUnicodeDataAttribute(string fileName, object? defaultValue) : Attribute
    {
        public string FileName { get; } = fileName;

        public object? DefaultValue { get; } = defaultValue;
    }
}
