using System;
using System.Runtime.CompilerServices;

using Dalamud.Hooking;

using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Component.GUI;

using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.PluginInterface;
using FontChanger.DalamudPlugin.Utilities;

using TerraFX.Interop.DirectX;

namespace FontChanger.DalamudPlugin.Fonts.Shaders;

/// <summary>Per-channel coverage needs the SRC1_COLOR / INV_SRC_COLOR blend, so the text, highlight and shadow passes get shaders that output it.</summary>
internal sealed unsafe partial class SubpixelShaders : IDisposable
{
    private const string SubpixelCode = "FontChanger.DalamudPlugin.Fonts.Shaders.FontSubpixelPS.cso";
    private const string SubpixelHighlightCode = "FontChanger.DalamudPlugin.Fonts.Shaders.FontSubpixelHighlightPS.cso";

    private readonly PassShader[] _passes =
    [
        new(AtkServer.ShaderPass.Font, "FontPS.shcd", SubpixelCode),
        new(AtkServer.ShaderPass.FontHighlight, "FontHighlightPS.shcd", SubpixelHighlightCode),
        new(AtkServer.ShaderPass.FontEmboss, "FontEmbossPS.shcd", SubpixelCode),
    ];

    private Hook<BindShadersDelegate>? _bindShadersHook;
    private Hook<SetDrawStateDelegate>? _setDrawStateHook;

    private readonly FrameState _state;

    // The settings, with the shader swaps made for them.
    private SettingsRecord _settings = new();

    // From the last BindShaders.
    private bool _passActive;

    private DrawStateMemo? _last;
    private bool _warnedBlend;

    public SubpixelShaders(FrameState state) => this._state = state;

    private delegate void BindShadersDelegate(AtkServer* server, AtkServer.ShaderPass pass, byte alternate);

    private delegate void SetDrawStateDelegate(AtkServer* server, AtkServer.DrawState* state, byte divisor);

    public SettingsRecord Settings => Misc.DebugAssertMainThread(this._settings);

    public bool Active => Misc.DebugAssertMainThread(this.Enabled);

    private bool Enabled => this._settings.Order != SubpixelOrder.None;

    /// <summary>Turned off if <paramref name="value"/> can't be applied.</summary>
    public void TryApply(SettingsRecord value)
    {
        try
        {
            this.Apply(value);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Subpixel text is off");
            this.Apply(new());
        }
    }

    /// <summary>
    /// Once a frame, as the game takes the shaders out when it loads its shaders again, and has none before it first loads them.
    /// </summary>
    /// <remarks>If the shaders can't be made, it is off until the plugin is loaded again, as after a failure in the hooks.</remarks>
    public void Ensure()
    {
        Misc.DebugAssertMainThread();
        var server = this.Enabled ? PixelShaderSwap.GetServer() : null;
        if (server is null)
            return;
        try
        {
            var p = this._settings.Parameters;
            foreach (var pass in this._passes)
            {
                pass.Swap.Ensure(
                    GetShaderObjectOrNull(server, pass.Pass, out var resource),
                    resource,
                    pass.File,
                    pass.Code,
                    (ShaderCode.ClearTypeLevelSentinel, p.Level),
                    (ShaderCode.ContrastSentinel, p.Contrast),
                    (ShaderCode.GammaSentinel, p.Gamma),
                    (ShaderCode.GrayscaleContrastSentinel, p.GrayscaleContrast));
            }
        }
        catch (Exception ex)
        {
            this.Fail(ex);
        }
    }

    /// <summary>The hooks are made the first time it is on.</summary>
    private void Apply(SettingsRecord value)
    {
        Misc.DebugAssertMainThread();
        if (this._settings.Equals(value))
            return;

        if (value.Order != SubpixelOrder.None && this._bindShadersHook is null)
            this.Resolve();

        var shaderChanged = value with { Order = this._settings.Order } != this._settings;
        this._settings = value;

        // Ensure makes the shaders again with the new settings.
        if (!this.Enabled || shaderChanged)
            this.RestoreAndReleaseAll();
    }

    /// <summary>At Present, as the texture of the game's last draw state may be gone by the next frame.</summary>
    public void ForgetDrawState() => this._last = null;

    public void Dispose()
    {
        this._bindShadersHook?.Dispose();
        this._setDrawStateHook?.Dispose();
        this.RestoreAndReleaseAll();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameBlend(PackedBlendStateDesc a, PackedBlendStateDesc b) =>
        Unsafe.As<PackedBlendStateDesc, uint>(ref a) == Unsafe.As<PackedBlendStateDesc, uint>(ref b);

    private static string Describe(PackedBlendStateDesc desc) =>
        $"BlendState({(desc.BlendEnable ? "enabled" : "disabled")}" +
        $", op={Describe((D3D11_BLEND_OP)desc.BlendOp)}" +
        $"(src={Describe((D3D11_BLEND)desc.SrcBlend)}" +
        $", dest={Describe((D3D11_BLEND)desc.DestBlend)}" +
        $"), alpha={desc.BlendOpAlpha}" +
        $"(src={Describe((D3D11_BLEND)desc.SrcBlendAlpha)}" +
        $", dest={Describe((D3D11_BLEND)desc.DestBlendAlpha)}" +
        $"))";

    // TerraFX prefixes each member with its enum's name and an underscore (D3D11_BLEND_ZERO).
    private static string Describe<T>(T value)
        where T : struct, Enum =>
        Enum.IsDefined(value) ? value.ToString()[(typeof(T).Name.Length + 1)..] : $"unknown(0x{Convert.ToUInt32(value):08X})";

    /// <summary>The game's shader object of a pass and what it was loaded from. Both are null if the server is.</summary>
    private static PixelShader* GetShaderObjectOrNull(AtkServer* server, AtkServer.ShaderPass pass, out ResourceHandle* resource)
    {
        resource = null;
        if (server is null)
            return null;

        switch (pass)
        {
            case AtkServer.ShaderPass.Font:
                resource = (ResourceHandle*)server->FontPSResource;
                return server->FontPS;
            case AtkServer.ShaderPass.FontHighlight:
                resource = (ResourceHandle*)server->FontHighlightPSResource;
                return server->FontHightlightPS;
            case AtkServer.ShaderPass.FontEmboss:
                resource = (ResourceHandle*)server->FontEmbossPSResource;
                return server->FontEmbossPS;
            default:
                throw new ArgumentOutOfRangeException(nameof(pass));
        }
    }

    private void Resolve()
    {
        var setDrawState = AtkServer.Addresses.SetDrawState.Value;
        var bindShaders = AtkServer.Addresses.BindShaders.Value;
        var setDrawStateHook = Plugin.GameInterop.HookFromAddress<SetDrawStateDelegate>(setDrawState, this.SetDrawStateDetour);
        try
        {
            var bindShadersHook = Plugin.GameInterop.HookFromAddress<BindShadersDelegate>(bindShaders, this.BindShadersDetour);
            try
            {
                setDrawStateHook.Enable();
                bindShadersHook.Enable();
            }
            catch
            {
                bindShadersHook.Dispose();
                throw;
            }

            this._setDrawStateHook = setDrawStateHook;
            this._bindShadersHook = bindShadersHook;
        }
        catch
        {
            setDrawStateHook.Dispose();
            throw;
        }
    }

    private PassShader? FindPass(AtkServer.ShaderPass pass)
    {
        foreach (var p in this._passes)
        {
            if (p.Pass == pass)
                return p;
        }

        return null;
    }

    private void BindShadersDetour(AtkServer* server, AtkServer.ShaderPass pass, byte alternate)
    {
        this._bindShadersHook!.Original(server, pass, alternate);
        Misc.DebugAssertMainThread();
        if (!this.Enabled)
            return;
        try
        {
            // The blend is only changed for a pass whose shader is the plugin's, which Ensure gets in.
            this._passActive = alternate == 0 && this.FindPass(pass) is { } p && p.Swap.IsIn(GetShaderObjectOrNull(server, p.Pass, out _));

            // SetDrawState isn't called when only the pass changes.
            if (this._last is { } last && last.Server == server)
            {
                var blend = this.Decide(server, last.State, last.SubpixelTexture);
                if (!SameBlend(blend, last.Staged))
                {
                    var state = last.State;
                    state.BlendState = blend;
                    this._setDrawStateHook!.Original(server, &state, last.Divisor);
                    this._last = new(last.Server, last.State, last.Divisor, last.SubpixelTexture, blend);
                }
            }
        }
        catch (Exception ex)
        {
            this.Fail(ex);
        }
    }

    /// <summary>Off at once, and the failure keeps it off until the plugin is loaded again.</summary>
    private void Fail(Exception ex)
    {
        this._settings = new();
        this.RestoreAndReleaseAll();
        this._state.Fail(PluginFeature.Subpixel, ex, "Subpixel text failed");
    }

    private void SetDrawStateDetour(AtkServer* server, AtkServer.DrawState* state, byte divisor)
    {
        Misc.DebugAssertMainThread();
        if (!this.Enabled)
        {
            this._setDrawStateHook!.Original(server, state, divisor);
            return;
        }

        var subpixelTexture = state->Texture is not null && (state->Texture->ActualWidth & 1) != 0;
        var blend = this.Decide(server, *state, subpixelTexture);
        this._last = new(server, *state, divisor, subpixelTexture, blend);
        if (SameBlend(blend, state->BlendState))
        {
            this._setDrawStateHook!.Original(server, state, divisor);
            return;
        }

        var original = state->BlendState;
        state->BlendState = blend;
        this._setDrawStateHook!.Original(server, state, divisor);
        state->BlendState = original;
    }

    private PackedBlendStateDesc Decide(AtkServer* server, in AtkServer.DrawState state, bool subpixelTexture)
    {
        var value = state.BlendState;
        if (!this.Enabled || !this._passActive || !subpixelTexture)
            return value;

        if (state.BlendState.SrcBlend != (byte)D3D11_BLEND.D3D11_BLEND_SRC_ALPHA)
        {
            if (!this._warnedBlend)
            {
                this._warnedBlend = true;
                Plugin.Log.Warning("Subpixel text: a glyph is drawn with blend state {Blend}, which can't take subpixel coverage", Describe(value));
            }

            return value;
        }

        value.SrcBlend = (byte)D3D11_BLEND.D3D11_BLEND_SRC1_COLOR;

        // A render texture's alpha is composited later, so its color can't take coverage per channel.
        var toTexture = server->IsRenderingToTexture;
        if (!toTexture && value.DestBlend == (byte)D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA)
            value.DestBlend = (byte)D3D11_BLEND.D3D11_BLEND_INV_SRC_COLOR;
        return value;
    }

    private void RestoreAndReleaseAll()
    {
        var server = PixelShaderSwap.GetServer();
        foreach (var p in this._passes)
            p.Swap.Release(GetShaderObjectOrNull(server, p.Pass, out _));
        this._passActive = false;
    }

    private sealed record PassShader(AtkServer.ShaderPass Pass, string File, string Code)
    {
        public PixelShaderSwap Swap { get; } = new();
    }

    /// <summary>The game's last SetDrawState, valid until the frame ends.</summary>
    private readonly struct DrawStateMemo(
        AtkServer* server,
        AtkServer.DrawState state,
        byte divisor,
        bool subpixelTexture,
        PackedBlendStateDesc staged)
    {
        public readonly AtkServer* Server = server;
        public readonly AtkServer.DrawState State = state;
        public readonly byte Divisor = divisor;
        public readonly bool SubpixelTexture = subpixelTexture;
        public readonly PackedBlendStateDesc Staged = staged;
    }
}
