using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Dalamud.Plugin.Services;
using Dalamud.Utility;

using FontChanger.DalamudPlugin.Configuration;
using FontChanger.DalamudPlugin.Fonts;
using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Fonts.Glyphs;
using FontChanger.DalamudPlugin.Fonts.Shaders;
using FontChanger.DalamudPlugin.Game;
using FontChanger.DalamudPlugin.Utilities;

namespace FontChanger.DalamudPlugin.PluginInterface;

/// <summary>Calls the parts in order at the two points of a frame the plugin owns, and passes on what each reports.</summary>
/// <remarks>
/// <ul>
/// <li><see cref="OnUpdate"/> runs at the framework update before the game's. It does settings, fonts and resets, then what keeps laid out text.</li>
/// <li>Hooks run in the game's update and draw between the two, and record in a <see cref="FrameState"/> what others must react to.</li>
/// <li><see cref="OnPresent"/> runs before the plugin's windows draw. It does the atlases and the caches.</li>
/// </ul>
/// </remarks>
internal sealed class FrameCoordinator : IAsyncDisposable
{
    private const long SystemSubpixelRefreshMs = 2000;

    // The configuration's names of the chat tabs' faces, by tab.
    private static readonly string[] ChatTabFaceNames =
        Enumerable.Range(0, TextFaceNames.ChatTabCount).Select(tab => TextFaceNames.NameOf(TextFaceNames.ChatTab(tab))).ToArray();

    private readonly Configuration.Configuration _configuration;
    private readonly FrameState _state = new();
    private readonly DisposeSafety.ScopedFinalizer _unhook = new();
    private readonly SubpixelShaders _subpixel;
    private readonly EdgeShader _edge = new();
    private readonly NamePlateText? _namePlates;
    private readonly ChatLogFonts? _chatLog;

    private (SubpixelMode Mode, SubpixelRenderingParameters ClearType)? _subpixelConfig;
    private SubpixelShaders.SettingsRecord _wantedSubpixel = new();
    private SubpixelShaders.SettingsRecord _lastAttemptedSubpixel = new();
    private long _lastSubpixelQuery;

    /// <summary>On the framework thread.</summary>
    public FrameCoordinator(Configuration.Configuration configuration)
    {
        this._configuration = configuration;
        this._subpixel = new(this._state);
        this.Replacer = new(this._state);
        using var rollback = new DisposeSafety.ScopedFinalizer().With(this.Replacer).With(this._unhook);

        // Undone in reverse: text lays out with the game's fonts while hooks that know bake scales are still active.
        this.Loader = this._unhook.Add(new FontSetLoader(this.Replacer.Services, this.Replacer.FallbackFonts));
        this._unhook.Add(this.Replacer.Unhook);
        this._unhook.Add(this._subpixel);
        this._unhook.Add(this._edge);
        this._namePlates = Optional("Nameplate text", () => this._unhook.Add(new NamePlateText(this.Replacer)));
        this._chatLog = Optional("Chat log text", () => this._unhook.Add(new ChatLogFonts(this.Replacer)));
        Optional("Line breaking", () => this._unhook.Add(new LineBreaker(this.Replacer)));
        this._unhook.Add(() => {
            this.Replacer.SetEnabled(false);
            this.RedoText();
        });

        this.OnUpdate(null!);
        rollback.Cancel();
        return;

        static T? Optional<T>(string part, Func<T> create)
            where T : class
        {
            try
            {
                return create();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "{Part} is off", part);
                return null;
            }
        }
    }

    public FontReplacer Replacer { get; }

    public FontSetLoader Loader { get; }

    /// <summary>Gets the subpixel rendering settings currently applied.</summary>
    public SubpixelShaders.SettingsRecord SubpixelSettings => this._subpixel.Settings;

    /// <summary>A part that failed, at its setup or since, stays off until the plugin is loaded again.</summary>
    public bool Failed(PluginFeature pluginFeature) => pluginFeature switch
    {
        PluginFeature.NamePlates => this._namePlates is null,
        PluginFeature.ChatLog => this._chatLog is null,
        _ => this._state.Failed(pluginFeature),
    };

    /// <summary>Waits out the frames the game may still use glyphs and copies for before freeing them.</summary>
    public async ValueTask DisposeAsync()
    {
        await Plugin.Framework.RunOnFrameworkThread(this._unhook.Dispose);
        await Plugin.Framework.DelayTicks(GlyphStore.GraceFrames);
        await Plugin.Framework.RunOnFrameworkThread(this.Replacer.Dispose);
    }

    /// <summary>Applies the settings, each part skipping what didn't change.</summary>
    public void OnUpdate(IFramework framework)
    {
        var log = this._state.Drain();

        var c = this._configuration;
        var fonts = this.Loader.Update(c);

        // Every cause is known before anything is made again, so that it is made once.
        var scope = this.Replacer.SetEnabled(c.Enabled && !this._state.Failed(PluginFeature.Replacer));

        // The shaders get a value once, so that one that can't be applied isn't tried again until it changes.
        var edge = c.Edge.Drawn();
        if (edge != this._state.Edge)
            this._edge.Apply(edge);
        this._edge.Ensure();
        scope = scope.Combine(this.Replacer.SetEdge(edge));

        var subpixel = this._state.Failed(PluginFeature.Subpixel) ? new() : this.GetWantedSubpixel(c);
        if (subpixel != this._lastAttemptedSubpixel)
        {
            this._lastAttemptedSubpixel = subpixel;
            this._subpixel.TryApply(subpixel);
        }

        this._subpixel.Ensure();
        scope = scope.Combine(this.Replacer.SetSubpixel(this._subpixel.Active ? this._subpixel.Settings.Order : SubpixelOrder.None));
        scope = scope.Combine(this.Replacer.SetVerticalSubpixel(c.VerticalSubpixel));
        scope = scope.Combine(this.Replacer.SetAtlas(c.Atlas));
        if (log.GameFontsChanged)
            scope = scope.Combine(ResetScope.Text);
        this.Replacer.Reset(scope, fonts);

        if (scope >= ResetScope.Text || fonts is not null)
            this.RedoText();
        else if (log.PlaneReused)
            this._namePlates?.Rebake();

        if (this._namePlates is not null)
            this._namePlates.Mode = c.NamePlates;
        for (var tab = 0; tab < ChatTabFaceNames.Length; tab++)
            this._chatLog?.SetFontSize(tab, c.FaceFontSizes.GetValueOrDefault(ChatTabFaceNames[tab]));
    }

    public void OnPresent()
    {
        Misc.DebugAssertMainThread();
        this.Replacer.Present();

        // This frame's UI draw commands are processed by now (Present, which is called even while the UI is hidden).
        this._subpixel.ForgetDrawState();
        this._state.EndFrame();
    }

    private unsafe SubpixelShaders.SettingsRecord GetWantedSubpixel(Configuration.Configuration configuration)
    {
        var setting = (configuration.Subpixel, configuration.ClearType);
        var now = Environment.TickCount64;
        if (setting == this._subpixelConfig && (setting.Subpixel != SubpixelMode.System || now - this._lastSubpixelQuery < SystemSubpixelRefreshMs))
            return this._wantedSubpixel;

        this._subpixelConfig = setting;
        this._lastSubpixelQuery = now;
        try
        {
            fixed (TerraFX.Interop.DirectX.IDWriteFactory7* factory = &this.Replacer.Services.Factory)
                this._wantedSubpixel = SubpixelShaders.SettingsRecord.From(factory, setting.Subpixel, setting.ClearType, Plugin.PluginInterface.UiBuilder.WindowHandlePtr);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Reading the subpixel text setting failed");
        }

        return this._wantedSubpixel;
    }

    /// <summary>What keeps laid out text lays it out again.</summary>
    private void RedoText()
    {
        this._namePlates?.Remeasure();
        this._chatLog?.Relayout();
    }
}
