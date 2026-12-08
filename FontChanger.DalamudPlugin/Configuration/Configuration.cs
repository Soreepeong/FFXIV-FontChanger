using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using Dalamud.Configuration;

using FontChanger.DalamudPlugin.Game;

using Newtonsoft.Json;

namespace FontChanger.DalamudPlugin.Configuration;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool Enabled { get; set; } = true;

    [JsonProperty(TypeNameHandling = TypeNameHandling.None)]
    public ImmutableDictionary<string, ImmutableList<FontSource>> FamilySources
    {
        get;
        set => field = value.WithComparers(StringComparer.OrdinalIgnoreCase);
    } = ImmutableDictionary.Create<string, ImmutableList<FontSource>>(StringComparer.OrdinalIgnoreCase);

    public ImmutableHashSet<string> DisabledFamilies
    {
        get;
        set => field = value.WithComparer(StringComparer.OrdinalIgnoreCase);
    } = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    public bool SystemFallback { get; set; } = true;

    public EdgeSettings Edge { get; set; } = new();

    public SubpixelMode Subpixel { get; set; } = SubpixelMode.Off;

    public SubpixelRenderingParameters ClearType { get; set; } = new();

    public VerticalSubpixelRenderer VerticalSubpixel { get; set; } = VerticalSubpixelRenderer.FreeType;

    public AtlasSettings Atlas { get; set; } = new();

    public NamePlateMode NamePlates { get; set; } = NamePlateMode.BakedAtFullSize;

    public ImmutableList<string> NamePlateRules { get; set; } = ImmutableList<string>.Empty;

    public ImmutableDictionary<string, int> FaceFontSizes
    {
        get;
        set => field = value.WithComparers(StringComparer.OrdinalIgnoreCase);
    } = ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase);

    public bool ConfigWindowOpen { get; set; } = true;

    public ImmutableList<FontSource> GetSources(string family) =>
        this.FamilySources.GetValueOrDefault(family, ImmutableList<FontSource>.Empty);

    public void AddPresets(string family, IEnumerable<string> paths) =>
        this.EditChain(family, chain => chain.AddRange(paths.Select(p => new FontSource { Type = FontSourceType.Preset, Path = Path.GetFullPath(p.Trim().Trim('"')) })));

    public void AddFont(string family, FamilyFont font) =>
        this.EditChain(family, chain => chain.Add(new() { Type = FontSourceType.SystemFont, Font = font }));

    public void ReplaceSource(string family, int index, FontSource source) =>
        this.EditChain(family, chain => index >= 0 && index < chain.Count ? chain.SetItem(index, source) : chain);

    public void RemoveSource(string family, int index) =>
        this.EditChain(family, chain => index >= 0 && index < chain.Count ? chain.RemoveAt(index) : chain);

    public int MoveSource(string family, int index, int offset)
    {
        var target = index;
        this.EditChain(family, chain => {
            target = Math.Clamp(index + offset, 0, Math.Max(chain.Count - 1, 0));
            if (index < 0 || index >= chain.Count || target == index)
            {
                target = index;
                return chain;
            }

            return chain.RemoveAt(index).Insert(target, chain[index]);
        });
        return target;
    }

    public void ClearSources(string family) => this.FamilySources = this.FamilySources.Remove(family);

    public void CopySourcesToOthers(string family)
    {
        var chain = this.GetSources(family);
        var sources = this.FamilySources.ToBuilder();
        foreach (var other in GameFontTable.Families)
        {
            if (string.Equals(other, family, StringComparison.OrdinalIgnoreCase))
                continue;
            if (chain.IsEmpty)
                sources.Remove(other);
            else
                sources[other] = chain;
        }

        this.FamilySources = sources.ToImmutable();
    }

    public bool IsFamilyEnabled(string family) => !this.DisabledFamilies.Contains(family);

    public void SetFamilyEnabled(string family, bool enabled) =>
        this.DisabledFamilies = enabled ? this.DisabledFamilies.Remove(family) : this.DisabledFamilies.Add(family);

    private void EditChain(string family, Func<ImmutableList<FontSource>, ImmutableList<FontSource>> edit)
    {
        var chain = edit(this.GetSources(family));
        this.FamilySources = chain.IsEmpty ? this.FamilySources.Remove(family) : this.FamilySources.SetItem(family, chain);
    }
}
