using System;
using System.Collections.Generic;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.FontIdentifier;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

using FontChanger.DalamudPlugin.Configuration;
using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Fonts.Shaders;
using FontChanger.DalamudPlugin.Utilities;

namespace FontChanger.DalamudPlugin.PluginInterface;

internal sealed unsafe partial class ConfigWindow : Window
{
    private const string PresetFilter = "FontChanger presets{.json},All files{.*}";

    private readonly Plugin _plugin;
    private readonly FileDialogManager _fileDialog = new();
    private FontChooser? _fontChooser;
    private EdgeSettings? _pendingEdge;
    private SubpixelRenderingParameters? _pendingClearType;
    private AtlasSettings? _pendingAtlas;

    private string? _selectedFontTabFamily;
    private string? _selectedNamePlateTabFamily;
    private string? _selectedFamily;
    private string? _copyFromFamily;
    private int _selectedFamilyElement = -1;
    private int? _draggedFamilyElement;

    private (string Family, int Size)? _pendingFontSize;

    private string _newRuleName = string.Empty;
    private string _newRuleWorld = string.Empty;

    // Refreshed when an attribute menu or the font chooser opens, so newly installed fonts show without listing them every frame.
    private List<SystemFontFamilyId>? _systemFamilies;

    public ConfigWindow(Plugin plugin) : base($"Font Changer##{typeof(ConfigWindow).FullName}")
    {
        this._plugin = plugin;
        this.SizeConstraints = new() { MinimumSize = new(480, 400), MaximumSize = new(float.MaxValue, float.MaxValue) };
        this.IsOpen = plugin.Configuration.ConfigWindowOpen;
    }

    public override void OnOpen() => this.SaveOpen(true);

    public override void OnClose() => this.SaveOpen(false);

    public override void Draw()
    {
        var configuration = this._plugin.Configuration;
        var enabled = configuration.Enabled;
        if (ImGui.Checkbox("Use Custom Fonts", ref enabled))
        {
            configuration.Enabled = enabled;
            this._plugin.SaveConfiguration();
        }

        this.DrawFailed(PluginFeature.Replacer);

        var loader = this._plugin.Coordinator.Loader;
        ImGui.SameLine();
        if (ImGui.Button("Reload")) loader.Reload();
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(loader.Status);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(loader.Status);

        this._fileDialog.Draw();
        this.DrawFontChooser();

        Ig.TabBar("##tabs", this, static t => {
            Ig.TabItem("Font", t, DrawFontTab);
            Ig.TabItem("Nameplates", t, DrawNamePlateTab);
            Ig.TabItem("Rendering", t, DrawRenderingTab);
            Ig.TabItem("Advanced", t, DrawAdvancedTab);
        });
    }

    private static void DrawRenderingTab(ConfigWindow t)
    {
        var configuration = t._plugin.Configuration;
        var save = false;

        var edge = t._pendingEdge ?? configuration.Edge;
        var (edgeEnabled, scale, min, max, softness) = (edge.Enabled, edge.Scale, edge.Min, edge.Max, edge.Softness);
        if (ImGui.Checkbox("Use text border customization", ref edgeEnabled))
        {
            configuration.Edge = (edge with { Enabled = edgeEnabled }).Clamped();
            t._pendingEdge = null;
            save = true;
        }

        var edgeChanged = false;
        var edgeCommit = false;
        using (ImRaii.Disabled(!edgeEnabled))
        {
            edgeChanged |= ImGui.SliderFloat("Scale", ref scale, 0, 0.25f, "%.3f");
            edgeCommit |= ImGui.IsItemDeactivatedAfterEdit();
            edgeChanged |= ImGui.SliderFloat("Minimum", ref min, 0.25f, 8f, "%.2f");
            edgeCommit |= ImGui.IsItemDeactivatedAfterEdit();
            edgeChanged |= ImGui.SliderFloat("Maximum", ref max, 0.25f, 8f, "%.2f");
            edgeCommit |= ImGui.IsItemDeactivatedAfterEdit();
            edgeChanged |= ImGui.SliderFloat("Softness", ref softness, 0, EdgeShader.MaxSoftness, "%.2f");
            edgeCommit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (edgeChanged)
            t._pendingEdge = new EdgeSettings(scale, min, max, softness, edgeEnabled).Clamped();
        if (edgeCommit && t._pendingEdge is { } pendingEdge)
        {
            configuration.Edge = pendingEdge;
            t._pendingEdge = null;
            save = true;
        }

        ImGui.Separator();

        var mode = configuration.Subpixel;
        var modeChanged = false;
        var subpixel = mode != SubpixelMode.Off;
        if (ImGui.Checkbox("Use subpixel rendering", ref subpixel))
        {
            mode = subpixel ? SubpixelMode.System : SubpixelMode.Off;
            modeChanged = true;
        }

        t.DrawFailed(PluginFeature.Subpixel);

        using (ImRaii.Disabled(!subpixel))
        {
            var layout = Math.Max((int)mode - (int)SubpixelMode.System, 0);
            if (Ig.Radios("Subpixel layout", ref layout, "Follow Windows ClearType settings", "RGB", "BGR", "RGB (vertical)", "BGR (vertical)"))
            {
                mode = SubpixelMode.System + layout;
                modeChanged = true;
            }
        }

        var vertical = mode is SubpixelMode.VerticalRgb or SubpixelMode.VerticalBgr;
        using (ImRaii.Disabled(!vertical))
        {
            var renderer = (int)configuration.VerticalSubpixel;
            if (Ig.Radios("Vertical layout rendering", ref renderer, "FreeType", "DirectWrite, turned"))
            {
                configuration.VerticalSubpixel = (VerticalSubpixelRenderer)renderer;
                save = true;
            }
        }

        var own = mode is SubpixelMode.Rgb or SubpixelMode.Bgr || vertical;
        if (modeChanged)
        {
            if (own && configuration.ClearType == new SubpixelRenderingParameters())
            {
                fixed (TerraFX.Interop.DirectX.IDWriteFactory7* factory = &t._plugin.Coordinator.Replacer.Services.Factory)
                    configuration.ClearType = SubpixelShaders.SettingsRecord.FromWindow(factory, Plugin.PluginInterface.UiBuilder.WindowHandlePtr).Parameters.Clamped();
            }

            configuration.Subpixel = mode;
            save = true;
        }

        var clearType = t._pendingClearType
                        ?? (mode == SubpixelMode.System
                                ? t._plugin.Coordinator.SubpixelSettings.Parameters
                                : configuration.ClearType);
        var (level, contrast, gamma, grayscaleContrast) = (clearType.Level, clearType.Contrast, clearType.Gamma, clearType.GrayscaleContrast);
        var clearTypeChanged = false;
        var clearTypeCommit = false;
        using (ImRaii.Disabled(!own))
        {
            clearTypeChanged |= ImGui.SliderFloat("Color separation", ref level, 0, 1, "%.2f");
            clearTypeCommit |= ImGui.IsItemDeactivatedAfterEdit();
            clearTypeChanged |= ImGui.SliderFloat("Enhanced contrast", ref contrast, 0, 4, "%.2f");
            clearTypeCommit |= ImGui.IsItemDeactivatedAfterEdit();
            clearTypeChanged |= ImGui.SliderFloat("Gamma", ref gamma, 1, 2.2f, "%.2f");
            clearTypeCommit |= ImGui.IsItemDeactivatedAfterEdit();
            clearTypeChanged |= ImGui.SliderFloat("Enhanced contrast (scaled text)", ref grayscaleContrast, 0, 4, "%.2f");
            clearTypeCommit |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (clearTypeChanged)
            t._pendingClearType = new SubpixelRenderingParameters(level, contrast, gamma, grayscaleContrast).Clamped();
        if (clearTypeCommit && t._pendingClearType is { } pendingClearType)
        {
            configuration.ClearType = pendingClearType;
            t._pendingClearType = null;
            save = true;
        }

        if (save) t._plugin.SaveConfiguration();
    }

    private static void DrawAdvancedTab(ConfigWindow t)
    {
        var configuration = t._plugin.Configuration;
        if (!t._plugin.Coordinator.Failed(PluginFeature.NamePlates))
        {
            var mode = (int)configuration.NamePlates;
            if (Ig.Radios("Nameplate text rendering", ref mode, "None", "Once", "Live"))
            {
                configuration.NamePlates = (NamePlateMode)mode;
                t._plugin.SaveConfiguration();
            }

            ImGui.Separator();
        }

        ImGui.TextUnformatted("Glyph atlas pages");

        var changed = false;
        var applied = configuration.Atlas.Clamped();
        var atlas = t._pendingAtlas ?? applied;

        Span<int> axisSize = [atlas.AxisPageWidth, atlas.AxisPageHeight];
        changed |= ImGui.InputInt("AXIS page size", axisSize, 256);

        var axisPages = atlas.AxisMaxPages;
        changed |= ImGui.InputInt("AXIS max pages", ref axisPages);

        Span<int> otherSize = [atlas.OtherPageWidth, atlas.OtherPageHeight];
        changed |= ImGui.InputInt("Other page size", otherSize, 256);

        var otherPages = atlas.OtherMaxPages;
        changed |= ImGui.InputInt("Other max pages", ref otherPages);

        var format = (int)atlas.Format;
        changed |= Ig.Radios("Texture format", ref format, "BGRA8888", "BGRA4444");
        if (format == (int)AtlasTextureFormat.Bgra4444 && !t._plugin.Coordinator.Replacer.Supports4444)
            ImGui.TextDisabled("The game's graphics device doesn't support BGRA4444; BGRA8888 is used.");

        if (changed)
        {
            t._pendingAtlas = new AtlasSettings
            {
                AxisPageWidth = axisSize[0],
                AxisPageHeight = axisSize[1],
                AxisMaxPages = axisPages,
                OtherPageWidth = otherSize[0],
                OtherPageHeight = otherSize[1],
                OtherMaxPages = otherPages,
                Format = (AtlasTextureFormat)format,
            }.Clamped();
        }

        using (ImRaii.Disabled(t._pendingAtlas is null || t._pendingAtlas == applied))
        {
            if (ImGui.Button("Apply"))
            {
                configuration.Atlas = t._pendingAtlas!.Value;
                t._pendingAtlas = null;
                t._plugin.SaveConfiguration();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Reset")) t._pendingAtlas = new AtlasSettings().Clamped();
    }

    // Beside the part's checkbox.
    private void DrawFailed(PluginFeature pluginFeature)
    {
        if (!this._plugin.Coordinator.Failed(pluginFeature))
            return;
        ImGui.SameLine();
        ImGui.TextDisabled("(off after an error until reloaded)");
    }

    private void SaveOpen(bool open)
    {
        if (this._plugin.Configuration.ConfigWindowOpen == open)
            return;
        this._plugin.Configuration.ConfigWindowOpen = open;
        this._plugin.SaveConfiguration();
    }
}
