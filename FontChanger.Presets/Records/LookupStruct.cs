using System.Collections.Generic;
using System.Collections.Immutable;

namespace FontChanger.Presets.Records;

public sealed record LookupStruct(
    string FamilyName,
    int Weight,
    int Stretch,
    int Style,
    IReadOnlyDictionary<uint, uint> Features)
{
    private static readonly IReadOnlyDictionary<uint, uint> NoFeatures = ImmutableDictionary<uint, uint>.Empty;
    private static readonly IReadOnlyDictionary<uint, float> NoVariations = ImmutableDictionary<uint, float>.Empty;

    public string LanguageCode { get; init; } = string.Empty;

    public IReadOnlyDictionary<uint, float> Variations { get; init; } = NoVariations;

    public bool? AllowSynthesis { get; init; }

    public static LookupStruct Of(string family) => new(family, 400, 5, 0, NoFeatures);
}
