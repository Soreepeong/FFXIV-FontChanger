using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.FontIdentifier;
using Dalamud.Interface.ImGuiFontChooserDialog;
using Dalamud.Interface.Utility.Raii;

using FFXIVClientStructs.FFXIV.Client.UI.Misc;

using FontChanger.DalamudPlugin.Configuration;
using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Game;
using FontChanger.DalamudPlugin.Utilities;
using FontChanger.Presets.Records;

namespace FontChanger.DalamudPlugin.PluginInterface;

internal sealed partial class ConfigWindow
{
    private static readonly FontAttribute[] FontAttributes =
    [
        new("Weight", f => f.Weight, DescribeWeight, (f, v) => f with { Weight = v }),
        new("Stretch", f => f.Stretch, DescribeStretch, (f, v) => f with { Stretch = v }),
        new("Style", f => f.Style, DescribeStyle, (f, v) => f with { Style = v }),
    ];

    private static void DrawFontTab(ConfigWindow t)
    {
        var configuration = t._plugin.Configuration;
        var systemFallback = configuration.SystemFallback;
        if (ImGui.Checkbox("Use System Fallback Fonts", ref systemFallback))
        {
            configuration.SystemFallback = systemFallback;
            t._plugin.SaveConfiguration();
        }

        var families = GameFontTable.Families;
        if (t._selectedFontTabFamily is null ||
            !(families.Contains(t._selectedFontTabFamily) ||
              (TextFaceNames.TryGetFace(t._selectedFontTabFamily, out var selectedFace) && !TextFaceNames.IsNamePlates(selectedFace) && !t._plugin.Coordinator.Failed(PluginFeature.ChatLog))))
            t._selectedFontTabFamily = families.Count != 0 ? families[0] : null;

        t._selectedFamily = t._selectedFontTabFamily;
        t.DrawFamiliesAndChain(static t => t.DrawFamilyList());
        t._selectedFontTabFamily = t._selectedFamily;
    }

    private void DrawFamiliesAndChain(Action<ConfigWindow> drawList)
    {
        var height = Math.Max(ImGui.GetContentRegionAvail().Y, ImGui.GetFrameHeightWithSpacing() * 6);
        Ig.Child("##families", new(ImGui.GetFontSize() * 14, height), true, this, drawList);
        ImGui.SameLine();
        Ig.Child("##chain", new(0, height), true, this, static t => t.DrawChain());
    }

    private void SelectFamily(string? family)
    {
        this._selectedFamily = family;
        this._selectedFamilyElement = -1;
    }

    private void DrawFamilyList()
    {
        foreach (var f in GameFontTable.Families)
            this.DrawFamilyItem(f, f);

        var first = true;
        foreach (var (face, name) in TextFaceNames.Faces)
        {
            if (TextFaceNames.IsNamePlates(face) || this._plugin.Coordinator.Failed(PluginFeature.ChatLog))
                continue;
            if (first)
                ImGui.Separator();
            first = false;
            this.DrawFamilyItem(name, GetFaceLabel(face, name));
        }
    }

    private static unsafe string GetFaceLabel(TextFace face, string name)
    {
        var tab = TextFaceNames.ChatTabOf(face);
        if (tab < 0)
            return name;
        var module = RaptureLogModule.Instance();
        var tabName = module is null ? null : module->GetTabName(tab);
        var text = tabName is null ? string.Empty : tabName->ToString();
        return text.Length == 0 ? name : $"{name}: {text}";
    }

    private void DrawFamilyItem(string f, string label, float width = 0)
    {
        var configuration = this._plugin.Configuration;
        var sources = configuration.GetSources(f);
        var count = configuration.IsFamilyEnabled(f) ? sources.Count(s => s.Enabled) : 0;
        if (count != 0)
            label = $"{label}  ({count})";
        var shown = width > 0 ? Ellipsize(label, width - (ImGui.GetStyle().ItemSpacing.X / 2)) : label;
        var selected = string.Equals(this._selectedFamily, f, StringComparison.OrdinalIgnoreCase);
        if (ImGui.Selectable($"{shown}###family{f}", selected, ImGuiSelectableFlags.None, new(width, 0)) && !selected)
            this.SelectFamily(f);
        if (!ReferenceEquals(shown, label) && ImGui.IsItemHovered())
            ImGui.SetTooltip(label);
    }

    private static string Ellipsize(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;
        const string Ellipsis = "...";
        var length = text.Length;
        while (length > 0 && ImGui.CalcTextSize(string.Concat(text.AsSpan(0, length), Ellipsis)).X > width)
            length--;
        return string.Concat(text.AsSpan(0, length).TrimEnd(), Ellipsis);
    }

    private void DrawFaceOptions(TextFace face, string family)
    {
        var configuration = this._plugin.Configuration;
        if (TextFaceNames.ChatTabOf(face) >= 0)
        {
            var size = this._pendingFontSize is { } pending && pending.Family == family
                           ? pending.Size
                           : configuration.FaceFontSizes.GetValueOrDefault(family);
            if (ImGui.SliderInt("Font size", ref size, ChatLogFonts.MinFontSize - 1, ChatLogFonts.MaxFontSize, size < ChatLogFonts.MinFontSize ? "Game's" : "%d px"))
                this._pendingFontSize = (family, size < ChatLogFonts.MinFontSize ? 0 : size);
            if (ImGui.IsItemDeactivatedAfterEdit() && this._pendingFontSize is { } released && released.Family == family)
            {
                this._pendingFontSize = null;
                configuration.FaceFontSizes = released.Size == 0
                                                  ? configuration.FaceFontSizes.Remove(family)
                                                  : configuration.FaceFontSizes.SetItem(family, released.Size);
                this._plugin.SaveConfiguration();
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("In place of the game's log window font size setting, which offers sizes from 12 to 20.");
        }

        if (TextFaceNames.IsNamePlateRule(face) && !TextFaceNames.IsNamePlateRuleTitle(face) && ImGui.Button("Remove this character"))
        {
            this.RemoveNamePlateRule(family);
            return;
        }

        var instead = TextFaceNames.FallbackOf(face) == TextFace.Default ? "its family's" : TextFaceNames.NameOf(TextFaceNames.FallbackOf(face));
        ImGui.TextWrapped($"Takes a preset's fonts of any family, or a system font fitted to each game font; game fonts without one use {instead}.");
    }

    private void DrawChain()
    {
        var configuration = this._plugin.Configuration;
        if (this._selectedFamily is not { } family)
            return;

        var sources = configuration.GetSources(family);
        if (this._selectedFamilyElement >= sources.Count)
            this._selectedFamilyElement = sources.Count - 1;

        var familyEnabled = configuration.IsFamilyEnabled(family);
        if (ImGui.Checkbox("Enabled", ref familyEnabled))
        {
            configuration.SetFamilyEnabled(family, familyEnabled);
            this._plugin.SaveConfiguration();
        }

        ImGui.SameLine();
        if (ImGui.Button("Edit...###editSources")) ImGui.OpenPopup("##editSources");
        Ig.Popup("##editSources", (this, family, sources), static ctx => {
            var (t, family, sources) = ctx;
            var configuration = t._plugin.Configuration;
            var has = t._selectedFamilyElement >= 0 && t._selectedFamilyElement < sources.Count;

            if (ImGui.MenuItem("Add presets...", string.Empty))
            {
                t._fileDialog.OpenFileDialog($"Add presets for {family}", PresetFilter, (ok, paths) => {
                    if (ok && paths.Count != 0)
                    {
                        configuration.AddPresets(family, paths);
                        t._plugin.SaveConfiguration();
                        t._selectedFamilyElement = configuration.GetSources(family).Count - 1;
                    }
                }, 0);
            }

            if (ImGui.MenuItem("Add system font...", string.Empty))
            {
                t.OpenFontChooser($"Add a system font for {family}", null, font => {
                    configuration.AddFont(family, font);
                    t._plugin.SaveConfiguration();
                    t._selectedFamilyElement = configuration.GetSources(family).Count - 1;
                });
            }

            ImGui.Separator();

            if (ImGui.MenuItem("Change...", string.Empty, false, has))
                t.PickAnother(family, t._selectedFamilyElement, sources[t._selectedFamilyElement]);

            if (ImGui.MenuItem("Move up", string.Empty, false, has && t._selectedFamilyElement > 0))
            {
                t._selectedFamilyElement = configuration.MoveSource(family, t._selectedFamilyElement, -1);
                t._plugin.SaveConfiguration();
            }

            if (ImGui.MenuItem("Move down", string.Empty, false, has && t._selectedFamilyElement < sources.Count - 1))
            {
                t._selectedFamilyElement = configuration.MoveSource(family, t._selectedFamilyElement, 1);
                t._plugin.SaveConfiguration();
            }

            if (ImGui.MenuItem("Remove", string.Empty, false, has))
            {
                configuration.RemoveSource(family, t._selectedFamilyElement);
                t._plugin.SaveConfiguration();
            }

            ImGui.Separator();

            if (ImGui.MenuItem("Copy to other families...", string.Empty))
                t._copyFromFamily = family;

            if (ImGui.MenuItem("Remove all (use the game's fonts)", string.Empty, false, sources.Count != 0))
            {
                configuration.ClearSources(family);
                t._plugin.SaveConfiguration();
                t._selectedFamilyElement = -1;
            }
        });

        this.DrawCopyConfirmation();

        if (TextFaceNames.TryGetFace(family, out var face))
            this.DrawFaceOptions(face, family);

        var paneHeight = AdjustmentsPaneHeight;
        if (ImGui.BeginTable("##sources", 7,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY,
                new(0, MathF.Max(ImGui.GetFrameHeightWithSpacing() * 3, ImGui.GetContentRegionAvail().Y - paneHeight - ImGui.GetStyle().ItemSpacing.Y))))
        {
            this.DrawSourceRows(family, sources);
            ImGui.EndTable();
        }

        sources = configuration.GetSources(family);
        var selected = this._selectedFamilyElement;
        this.DrawAdjustmentsPane(family, selected, selected >= 0 && selected < sources.Count ? sources[selected] : null, paneHeight);
    }

    private void DrawSourceRows(string family, IReadOnlyList<FontSource> sources)
    {
        var configuration = this._plugin.Configuration;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Enabled", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Adjustments", ImGuiTableColumnFlags.WidthStretch, 0.6f);
        foreach (var attribute in FontAttributes)
            ImGui.TableSetupColumn(attribute.Name, ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();

        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            var enabled = source.Enabled;
            if (ImGui.Checkbox($"##enabled{i}", ref enabled))
            {
                configuration.ReplaceSource(family, i, source with { Enabled = enabled });
                this._plugin.SaveConfiguration();
            }

            ImGui.TableNextColumn();
            if (ImGui.Selectable($"{(source.Type == FontSourceType.Preset ? "Preset" : "System font")}###source{i}", this._selectedFamilyElement == i,
                    ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap)) this._selectedFamilyElement = i;
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                this._selectedFamilyElement = i;
                this.PickAnother(family, i, source);
            }

            if (ImGui.IsItemHovered() && source.Type == FontSourceType.Preset)
                ImGui.SetTooltip(source.Path);

            if (ImGui.BeginDragDropSource())
            {
                this._draggedFamilyElement = i;
                ImGui.SetDragDropPayload("FontSource", [1]);
                ImGui.TextUnformatted(GetSourceName(source));
                ImGui.EndDragDropSource();
            }

            if (ImGui.BeginDragDropTarget())
            {
                if (!ImGui.AcceptDragDropPayload("FontSource").IsNull && this._draggedFamilyElement is { } from && from != i)
                {
                    this._selectedFamilyElement = configuration.MoveSource(family, from, i - from);
                    this._plugin.SaveConfiguration();
                }

                ImGui.EndDragDropTarget();
            }

            Ig.PopupContextItem($"##sourceMenu{i}", (this, i, family, source), static ctx => {
                var (t, i, family, source) = ctx;
                t._selectedFamilyElement = i;
                if (ImGui.MenuItem("Remove", string.Empty))
                {
                    t._plugin.Configuration.RemoveSource(family, i);
                    t._plugin.SaveConfiguration();
                }

                // A system font's options are in the pane below the grid.
                if (source.Type == FontSourceType.Preset)
                {
                    ImGui.Separator();
                    if (ImGui.MenuItem("Show in Explorer", string.Empty, false, File.Exists(source.Path)))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{source.Path}\"") { UseShellExecute = true });
                }
            });

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(GetSourceName(source));

            ImGui.TableNextColumn();
            if (source.Type == FontSourceType.SystemFont && DescribeAdjustments(source.Adjustments) is { Length: > 0 } adjustments)
            {
                ImGui.TextUnformatted(adjustments);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(adjustments);
            }

            foreach (var attribute in FontAttributes)
            {
                ImGui.TableNextColumn();
                this.DrawAttributeCell(family, i, source, attribute);
            }
        }
    }

    private void DrawAttributeCell(string family, int index, FontSource source, FontAttribute attribute)
    {
        if (source.Font is not { } font)
            return;

        var popupId = $"##{attribute.Name}Menu{index}";
        if (ImGui.Selectable($"{Describe(attribute.Get(font))}###{attribute.Name}{index}"))
        {
            this._systemFamilies = null;
            ImGui.OpenPopup(popupId);
        }

        using var popup = ImRaii.Popup(popupId);
        if (!popup)
            return;

        var current = attribute.Get(font);
        var values = new SortedSet<int> { current };
        if (this.FindSystemFamily(font.FamilyName) is { } systemFamily)
        {
            foreach (var id in systemFamily.Fonts.OfType<SystemFontId>())
                values.Add(attribute.Get(ToFamilyFont(id)));
        }

        foreach (var value in values)
        {
            if (ImGui.MenuItem(Describe(value), string.Empty, value == current) && value != current)
            {
                this._plugin.Configuration.ReplaceSource(family, index, source with { Font = attribute.Set(font, value) });
                this._plugin.SaveConfiguration();
            }
        }

        return;

        string Describe(int value) => $"{value} {attribute.Describe(value)}";
    }

    private void PickAnother(string family, int index, FontSource source)
    {
        var configuration = this._plugin.Configuration;
        if (source.Type == FontSourceType.SystemFont)
        {
            this.OpenFontChooser($"Change the system font for {family}", source.Font, font => {
                configuration.ReplaceSource(family, index, source with { Font = font });
                this._plugin.SaveConfiguration();
            });
            return;
        }

        this._fileDialog.OpenFileDialog(
            $"Change the preset for {family}",
            PresetFilter,
            (ok, paths) => {
                if (ok && paths.Count != 0)
                {
                    configuration.ReplaceSource(family, index, source with { Path = Path.GetFullPath(paths[0]) });
                    this._plugin.SaveConfiguration();
                }
            },
            1);
    }

    private void DrawCopyConfirmation()
    {
        const string Id = "Copy to other families##confirmCopy";
        if (this._copyFromFamily is not null && !ImGui.IsPopupOpen(Id))
            ImGui.OpenPopup(Id);

        var open = true;
        using var popup = ImRaii.PopupModal(Id, ref open, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup)
        {
            this._copyFromFamily = null;
            return;
        }

        ImGui.TextUnformatted($"Replace the sources of all other families with those of {this._copyFromFamily}?");
        if (ImGui.Button("Yes"))
        {
            if (this._copyFromFamily is { } from)
            {
                this._plugin.Configuration.CopySourcesToOthers(from);
                this._plugin.SaveConfiguration();
            }

            this._copyFromFamily = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("No"))
        {
            this._copyFromFamily = null;
            ImGui.CloseCurrentPopup();
        }
    }

    private void OpenFontChooser(string title, FamilyFont? current, Action<FamilyFont> apply)
    {
        if (this._fontChooser is not null)
            return;

        var dialog = SingleFontChooserDialog.CreateAuto((UiBuilder)Plugin.PluginInterface.UiBuilder);
        dialog.Title = title;
        dialog.FontFamilyExcludeFilter = x => x is not SystemFontFamilyId;
        this._systemFamilies = null;
        if (!this.TryFindSystemFont(current, out var currentId))
            this.TryFindSystemFont(new() { FamilyName = "Segoe UI" }, out currentId);
        if (currentId is not null)
            dialog.SelectedFont = new() { FontId = currentId, SizePx = 24 };
        this._fontChooser = new(dialog, apply);
    }

    private void DrawFontChooser()
    {
        if (this._fontChooser is not { } open || !open.Dialog.ResultTask.IsCompleted)
            return;

        this._fontChooser = null;
        var result = open.Dialog.ResultTask;
        if (result is { IsCompletedSuccessfully: true, Result.FontId: SystemFontId id })
            open.Apply(ToFamilyFont(id));
    }

    private bool TryFindSystemFont(FamilyFont? font, [NotNullWhen(true)] out IFontId? id)
    {
        if (font is null || this.FindSystemFamily(font.FamilyName) is not { Fonts.Count: > 0 } family)
        {
            id = null;
            return false;
        }

        id = family.Fonts[family.FindBestMatch(font.Weight, font.Stretch, font.Style)];
        return true;
    }

    private SystemFontFamilyId? FindSystemFamily(string name) =>
        (this._systemFamilies ??= IFontFamilyId.ListSystemFonts(false).OfType<SystemFontFamilyId>().ToList())
        .Find(x => string.Equals(x.EnglishName, name, StringComparison.OrdinalIgnoreCase));

    private static FamilyFont ToFamilyFont(SystemFontId id) => new()
    {
        FamilyName = id.Family is SystemFontFamilyId familyId ? familyId.EnglishName : id.EnglishName,
        Weight = id.Weight,
        Stretch = id.Stretch,
        Style = id.Style,
    };

    private static string GetSourceName(FontSource source) =>
        source.Type == FontSourceType.Preset ? source.Path : source.Font?.FamilyName ?? string.Empty;

    private static string DescribeWeight(int weight) => weight switch
    {
        100 => "Thin",
        200 => "Extra Light",
        300 => "Light",
        350 => "Semi Light",
        400 => "Regular",
        500 => "Medium",
        600 => "Semi Bold",
        700 => "Bold",
        800 => "Extra Bold",
        900 => "Black",
        950 => "Extra Black",
        _ => $"Unknown ({weight})",
    };

    private static string DescribeStretch(int stretch) => stretch switch
    {
        0 => "Undefined",
        1 => "Ultra Condensed",
        2 => "Extra Condensed",
        3 => "Condensed",
        4 => "Semi Condensed",
        5 => "Normal",
        6 => "Semi Expanded",
        7 => "Expanded",
        8 => "Extra Expanded",
        9 => "Ultra Expanded",
        _ => $"Unknown ({stretch})",
    };

    private static string DescribeStyle(int style) => style switch
    {
        0 => "Normal",
        1 => "Oblique",
        2 => "Italic",
        _ => $"Unknown ({style})",
    };

    private sealed record FontChooser(SingleFontChooserDialog Dialog, Action<FamilyFont> Apply);

    private sealed record FontAttribute(string Name, Func<FamilyFont, int> Get, Func<int, string> Describe, Func<FamilyFont, int, FamilyFont> Set);
}
