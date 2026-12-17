using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Utility;

using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

using FontChanger.DalamudPlugin.Configuration;
using FontChanger.DalamudPlugin.Fonts.Records;
using FontChanger.DalamudPlugin.Fonts;
using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Fonts.Hooks;
using FontChanger.DalamudPlugin.PluginInterface;
using FontChanger.DalamudPlugin.Utilities;

using static FFXIVClientStructs.FFXIV.Client.UI.AddonNamePlate;

using ClientCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using ClientGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace FontChanger.DalamudPlugin.Game;

/// <summary>
/// The game bakes each plate's text once per change at the text node's unscaled size and resamples it at every distance, so this
/// bakes it at its on-screen size at 100 percent instead.
/// </summary>
internal sealed unsafe class NamePlateText : IDisposable
{
    private const string AddonName = "NamePlate";

    // OnRequestedUpdate (SetCommonNamePlate's body, inlined in 7.56h) never scales a plate below this factor.
    private const float MinDistanceFactor = 0.05f;

    // Bake scales beyond these are not worth it (or are a measuring error).
    private const float MinBakeScale = 0.5f;
    private const float MaxBakeScale = 4f;

    // A plate shown this much larger than its bake is baked again; within this of its bake scale it is drawn at exactly 1.
    private const float ScaleTolerance = 0.02f;

    // Usable margin inside the game's bake quad after DrawBaked trims 2 px per edge.
    private const int BuiltInMarginX = 6;
    private const int BuiltInMarginY = 2;
    private const int MaxPad = 64;

    private readonly FontReplacer _replacer;
    private readonly DisposeSafety.ScopedFinalizer _finalizer = new();
    private readonly Hook<AllocateBakeDelegate> _allocateBakeHook;
    private readonly Hook<PrepareDelegate> _prepareHook;
    private readonly Hook<DrawBakedDelegate> _drawBakedHook;
    private readonly Hook<BakePlateDrawDelegate> _bakePlateDrawHook;

    // Keyed by the object's BakeData, which is its first member.
    private readonly Dictionary<Pointer<BakeData>, BakeEntry> _bakes = [];

    // By object index, the name text node, its faces, and what those faces were chosen for.
    private readonly PlateSlot[] _slots = new PlateSlot[NumNamePlateObjects];

    private NamePlateMode _mode = NamePlateMode.BakedAtFullSize;

    public NamePlateText(FontReplacer replacer)
    {
        this._replacer = replacer;
        using var rollback = new DisposeSafety.ScopedFinalizer().With(this._finalizer);
        var allocateBake = BakePlateRenderer.Addresses.AllocateBake.Value;
        var drawBaked = BakePlateRenderer.Addresses.DrawBaked.Value;

        // Draw and PrepareNode are virtual, so the hooks go where the renderer's table points.
        var vtable = BakePlateRenderer.StaticVirtualTablePointer;
        if (vtable is null)
            throw new InvalidOperationException("The nameplate renderer's table isn't in this version of the game.");
        var prepare = (nint)vtable->PrepareNode;
        var bakePlateDraw = (nint)vtable->Draw;

        // Undone in reverse, so plates are marked for rebaking (and drawn live until then) before the hooks that know their bake scale go.
        this._drawBakedHook = this._finalizer.Add(Plugin.GameInterop.HookFromAddress<DrawBakedDelegate>(drawBaked, this.DrawBakedDetour));
        this._prepareHook = this._finalizer.Add(Plugin.GameInterop.HookFromAddress<PrepareDelegate>(prepare, this.PrepareDetour));
        this._finalizer.Add(() => {
            try
            {
                this.Rebake();
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Marking nameplates for baking failed");
            }
        });
        this._allocateBakeHook = this._finalizer.Add(Plugin.GameInterop.HookFromAddress<AllocateBakeDelegate>(allocateBake, this.AllocateBakeDetour));
        this._bakePlateDrawHook = this._finalizer.Add(Plugin.GameInterop.HookFromAddress<BakePlateDrawDelegate>(bakePlateDraw, this.BakePlateDrawDetour));
        this._allocateBakeHook.Enable();
        this._prepareHook.Enable();
        this._drawBakedHook.Enable();
        this._bakePlateDrawHook.Enable();
        for (var i = 0; i < this._slots.Length; i++)
            this._slots[i].Faces = new(TextFace.NamePlate, TextFace.NamePlateTitle);
        this._finalizer.Add(this.ForgetNameTexts);
        this._replacer.Context.RefreshNodeFaces = this.RefreshNodeFaces;
        this._finalizer.Add(() => this._replacer.Context.RefreshNodeFaces = null);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, AddonName, this.OnPreRequestedUpdate);
        this._finalizer.Add(() => Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreRequestedUpdate, AddonName, this.OnPreRequestedUpdate));
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, AddonName, this.OnPostRequestedUpdate);
        this._finalizer.Add(() => Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, AddonName, this.OnPostRequestedUpdate));
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, this.OnPreFinalize);
        this._finalizer.Add(() => Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonName, this.OnPreFinalize));

        // An addon already loaded may draw its plates before its next update.
        var addon = FindAddon();
        if (addon is not null)
        {
            this.ReadNameTexts(addon);
            this.ReadCharacters(addon);
            this.UpdateTitleLines(addon);
        }

        this.Rebake();
        rollback.Cancel();
    }

    private delegate byte AllocateBakeDelegate(BakePlateRenderer* renderer, NamePlateObject* obj);

    private delegate void PrepareDelegate(BakePlateRenderer* renderer, float* rect, AtkFontManager.FontSet* set, AtkTextNode* node);

    private delegate void DrawBakedDelegate(BakePlateRenderer* renderer, AtkResNode* node, BakeData* bake);

    private delegate void BakePlateDrawDelegate(BakePlateRenderer* renderer, AtkTextNode* node);

    public NamePlateMode Mode
    {
        get => Misc.DebugAssertMainThread(this._mode);
        set
        {
            Misc.DebugAssertMainThread();
            if (this._mode == value)
                return;
            this._mode = value;
            this.Rebake();
        }
    }

    private NamePlateMode EffectiveMode => this._replacer.IsEnabled ? this._mode : NamePlateMode.Game;

    public void Dispose()
    {
        Misc.DebugAssertMainThread();
        this._finalizer.Dispose();
    }

    /// <summary>Between frames, as text drawn earlier no longer matches.</summary>
    /// <remarks>The game measures a plate's text only when the text changes. An addon loaded later measures all of it.</remarks>
    public void Remeasure()
    {
        // The fonts the faces were chosen by may have changed.
        this.ClearCharacters();
        this.Rebake();
        var addon = FindAddon();
        if (addon is null)
            return;

        try
        {
            // The update below measures without the listener that reads them.
            this.ReadNameTexts(addon);
            this.ReadCharacters(addon);

            // The update measures again the text that differs from its node's. Plates not shown are left alone, as the game may
            // show them again without updating them.
            var objects = addon->NamePlateObjectArray;
            var array = NamePlateNumberArray.Instance();
            if (objects is null || array is null)
                return;
            var shown = Math.Clamp(array->ActiveNamePlateCount, 0, NumNamePlateObjects);
            for (var i = 0; i < shown; i++)
            {
                var index = array->ObjectData[i].NamePlateObjectIndex;
                if (index >= 0 && index < NumNamePlateObjects && objects[index].NameText is not null)
                    objects[index].NameText->NodeText.Clear();
            }

            addon->UpdateAllNamePlates();
            this.UpdateTitleLines(addon);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Measuring the nameplates' text again failed");
        }
    }

    /// <summary>The plates are baked again when next drawn.</summary>
    /// <remarks>An addon loaded later bakes all of them.</remarks>
    public void Rebake()
    {
        var addon = FindAddon();
        var objects = addon is null ? null : addon->NamePlateObjectArray;
        if (objects is null)
            return;
        for (var i = 0; i < NumNamePlateObjects; i++)
            objects[i].NeedsToBeBaked = true;
    }

    /// <returns>Null while the addon isn't loaded and set up.</returns>
    private static AddonNamePlate* FindAddon()
    {
        var addon = Plugin.GameGui.GetAddonByName<AddonNamePlate>(AddonName);
        return addon is not null && addon->AtkUnitBase.IsReady ? addon : null;
    }

    private void ReadNameTexts(AddonNamePlate* addon)
    {
        var objects = addon->NamePlateObjectArray;
        if (objects is null)
        {
            this.ForgetNameTexts();
            return;
        }

        // All removals first, in case a node moved to another index.
        for (var i = 0; i < NumNamePlateObjects; i++)
        {
            if (this._slots[i].NameText != 0 && this._slots[i].NameText != (nint)objects[i].NameText)
                this._replacer.Context.RemoveNodeFaces(this._slots[i].NameText);
        }

        for (var i = 0; i < NumNamePlateObjects; i++)
        {
            var node = (nint)objects[i].NameText;
            if (node == this._slots[i].NameText)
                continue;
            this._slots[i].NameText = node;
            if (node != 0)
                this._replacer.Context.SetNodeFaces(node, this._slots[i].Faces);
        }
    }

    private void OnPreFinalize(AddonEvent type, AddonArgs args)
    {
        this.ForgetNameTexts();
        this.ClearCharacters();
        this._bakes.Clear();
    }

    private void ClearCharacters()
    {
        for (var i = 0; i < this._slots.Length; i++)
            this._slots[i].Character = default;
    }

    private void ForgetNameTexts()
    {
        for (var i = 0; i < this._slots.Length; i++)
        {
            if (this._slots[i].NameText != 0)
            {
                this._replacer.Context.RemoveNodeFaces(this._slots[i].NameText);
                this._slots[i].NameText = 0;
            }
        }
    }

    // OnRequestedUpdate measures plates' text, possibly before any is drawn.
    private void OnPreRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        try
        {
            var addon = (AddonNamePlate*)args.Addon.Address;
            this.ReadNameTexts(addon);
            this.ReadCharacters(addon);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Reading the nameplates' text nodes failed");
        }
    }

    private void OnPostRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        try
        {
            this.UpdateTitleLines((AddonNamePlate*)args.Addon.Address);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Updating the nameplates' title lines failed");
        }
    }

    // A plate whose face changes is updated (and so measured) again, as the game would only if its text changed.
    private void ReadCharacters(AddonNamePlate* addon)
    {
        var objects = addon->NamePlateObjectArray;
        var array = NamePlateNumberArray.Instance();
        var ui = UIModule.Instance();
        if (objects is null || array is null || ui is null)
            return;
        var ui3d = ui->GetUI3DModule();
        var atk = ui->GetRaptureAtkModule();
        var shown = Math.Clamp(array->ActiveNamePlateCount, 0, NumNamePlateObjects);
        for (var i = 0; i < shown; i++)
        {
            ref var data = ref array->ObjectData[i];
            var index = data.NamePlateObjectIndex;
            if (index < 0 || index >= NumNamePlateObjects)
                continue;

            // An invalid object's plate (in some cutscenes) has no object in UI3DModule.
            var objectInfo = (ulong)atk->NamePlateInfoEntries[index].ObjectId != NamePlateAdditions.NoObjectId && i < ui3d->NamePlateObjectInfoCount
                                 ? ui3d->NamePlateObjectInfoPointers[i].Value
                                 : null;
            var gameObject = objectInfo is null ? null : objectInfo->GameObject;
            ref var slot = ref this._slots[index];
            if (slot.Character.Matches(gameObject, data.NamePlateKind))
                continue;
            slot.Character = new(gameObject, data.NamePlateKind);

            var obj = gameObject is null ? null : Plugin.ObjectTable[gameObject->ObjectIndex];
            var old = slot.Faces;
            var faces = this.ChooseFaces(obj, data.NamePlateKind) with { Title = old.Title };
            slot.Faces = faces;
            if (slot.NameText != 0)
                this._replacer.Context.SetNodeFaces(slot.NameText, faces);
            if (old.Face == faces.Face && old.OtherLines == faces.OtherLines)
                continue;
            if (objects[index].NameText is not null)
                objects[index].NameText->NodeText.Clear();
            data.UpdateFlags |= NamePlateAdditions.UpdateFlagUpdate;
        }
    }

    private void RefreshNodeFaces(nint node)
    {
        if (node == 0)
            return;
        var index = -1;
        for (var i = 0; i < this._slots.Length; i++)
        {
            if (this._slots[i].NameText == node)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return;
        var array = NamePlateNumberArray.Instance();
        var stage = AtkStage.Instance();
        var strings = stage is null ? null : stage->GetStringArrayData(StringArrayType.NamePlate);
        if (array is null || strings is null)
            return;
        var shown = Math.Clamp(array->ActiveNamePlateCount, 0, NumNamePlateObjects);
        for (var i = 0; i < shown; i++)
        {
            if (array->ObjectData[i].NamePlateObjectIndex != index)
                continue;
            this.SetTitleLines(index, DetermineTitleLines(array->ObjectData[i].DrawFlags, strings->StringArray[i + NamePlateAdditions.TitleStringOffset], (AtkTextNode*)node));
            return;
        }
    }

    private void UpdateTitleLines(AddonNamePlate* addon)
    {
        var objects = addon->NamePlateObjectArray;
        var array = NamePlateNumberArray.Instance();
        var stage = AtkStage.Instance();
        var strings = stage is null ? null : stage->GetStringArrayData(StringArrayType.NamePlate);
        if (objects is null || array is null || strings is null)
            return;
        var shown = Math.Clamp(array->ActiveNamePlateCount, 0, NumNamePlateObjects);
        for (var i = 0; i < shown; i++)
        {
            ref var data = ref array->ObjectData[i];
            var index = data.NamePlateObjectIndex;
            if (index >= 0 && index < NumNamePlateObjects)
                this.SetTitleLines(index, DetermineTitleLines(data.DrawFlags, strings->StringArray[i + NamePlateAdditions.TitleStringOffset], objects[index].NameText));
        }
    }

    private void SetTitleLines(int index, TitleLines title)
    {
        ref var slot = ref this._slots[index];
        if (slot.Faces.Title == title)
            return;
        var faces = slot.Faces with { Title = title };
        slot.Faces = faces;
        if (slot.NameText != 0)
            this._replacer.Context.SetNodeFaces(slot.NameText, faces);
    }

    private static TitleLines DetermineTitleLines(int drawFlags, byte* titlePtr, AtkTextNode* node)
    {
        if ((drawFlags & NamePlateAdditions.DrawFlagHideTitle) != 0 || titlePtr is null || *titlePtr == 0 || node is null)
            return TitleLines.None;
        var text = (byte*)node->NodeText.StringPtr;
        var length = GameUtf8.TextLength(text, node->NodeText.Length);
        if (length == 0)
            return TitleLines.None;
        if (GameUtf8.NextLineBreak(text, length, 0, out _) >= 0)
            return (drawFlags & NamePlateAdditions.DrawFlagPrefixTitle) != 0 ? TitleLines.BeforeLastLine : TitleLines.AfterFirstLine;
        var titleSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(titlePtr);
        return GameUtf8.TrimItalicMacros(text, length).SequenceEqual(GameUtf8.TrimItalicMacros(titlePtr, titleSpan.Length))
                   ? TitleLines.AllLines
                   : TitleLines.None;
    }

    // In order, where it has fonts, the character's rule's (its world's before any world's), its kind's, then the nameplates'.
    private NodeFaces ChooseFaces(IGameObject? obj, UIObjectKind kind)
    {
        var name = obj?.Name.TextValue ?? string.Empty;
        var world = obj is IPlayerCharacter { HomeWorld.ValueNullable: { } row } ? row.Name.ExtractText() : string.Empty;
        string? rule = null;
        TextFace ruleFace = TextFace.Default;
        if (name.Length != 0)
        {
            var withWorld = TextFaceNames.NamePlateRuleName(name, world);
            if (TextFaceNames.TryGetNamePlateRule(withWorld, out ruleFace))
            {
                rule = withWorld;
            }
            else if (world.Length != 0)
            {
                var anyWorld = TextFaceNames.NamePlateRuleName(name, string.Empty);
                if (TextFaceNames.TryGetNamePlateRule(anyWorld, out ruleFace))
                    rule = anyWorld;
            }
        }

        var face = rule is not null && this._replacer.HasOwnFonts(ruleFace) ? ruleFace
                   : this._replacer.HasOwnFonts(TextFaceNames.KindFace(kind)) ? TextFaceNames.KindFace(kind)
                   : TextFace.NamePlate;
        var title = rule is not null
                    && TextFaceNames.TryGetNamePlateRule(TextFaceNames.NamePlateRuleTitleName(rule), out var ruleTitle)
                    && this._replacer.HasOwnFonts(ruleTitle)
                        ? ruleTitle
                        : TextFace.NamePlateTitle;
        return new(face, title);
    }

    // OnRequestedUpdate scaled the plate by this update's distance factor, which it stored as the bake alpha, factor^(1/4) * 255.
    private static bool TryGetFullSizeScale(NamePlateObject* obj, out float fullSize)
    {
        fullSize = 0;
        var text = (AtkResNode*)obj->NameText;
        if (text is null)
            return false;
        var shown = 1f;
        for (var node = text; node is not null; node = node->ParentNode)
            shown *= node->ScaleX;
        if (!float.IsFinite(shown) || shown <= 0)
            return false;
        var a = obj->BakeData.Alpha / 255f;
        fullSize = shown / Math.Max(a * a * a * a, MinDistanceFactor);
        return float.IsFinite(fullSize);
    }

    // OnRequestedUpdate calls this for plates with NeedsToBeBaked, which it clears on success.
    private byte AllocateBakeDetour(BakePlateRenderer* renderer, NamePlateObject* obj)
    {
        Pointer<BakeData> bake = &obj->BakeData;
        var previous = this._bakes.TryGetValue(bake, out var old) ? old.Scale : 0f;
        this._bakes.Remove(bake);
        var mode = this.EffectiveMode;
        if (!this._replacer.IsEnabled || mode == NamePlateMode.Live)
            return this._allocateBakeHook.Original(renderer, obj);

        var scale = 1f;
        var forceEntry = false;
        if (mode == NamePlateMode.BakedAtFullSize && TryGetFullSizeScale(obj, out var fullSize))
        {
            // Never below the previous bake scale, since the plate was shown that large.
            scale = Math.Clamp(Math.Max(fullSize, previous), MinBakeScale, MaxBakeScale);
            forceEntry = true;
        }

        var (w, h) = (obj->TextW, obj->TextH);
        var wScaled = (int)MathF.Ceiling(w * scale);
        var hScaled = (int)MathF.Ceiling(h * scale);

        int padX = 0, padTop = 0, padBottom = 0, extraHalf = 0;
        if (obj->NameText is not null)
        {
            ushort measuredW = 0, measuredH = 0;
            var context = this._replacer.Context;
            var outer = context.EnterProbe(scale);
            LayoutContext.Overhang overhang;
            try
            {
                obj->NameText->GetTextDrawSize(&measuredW, &measuredH, null, 0, -1, false);
            }
            finally
            {
                overhang = context.LeaveProbe(outer);
            }

            var heightSlack = Math.Max(0, (int)MathF.Ceiling(measuredH * scale) - (hScaled * 2));
            padTop = Math.Clamp(overhang.Top - BuiltInMarginY, 0, MaxPad);
            padBottom = Math.Clamp(overhang.Bottom - BuiltInMarginY + heightSlack, 0, MaxPad);
            padX = Math.Clamp(overhang.Right - BuiltInMarginX, 0, MaxPad);
            extraHalf = (padTop + padBottom + 1) / 2;
            padBottom = (extraHalf * 2) - padTop;
        }

        if (!forceEntry && padX == 0 && extraHalf == 0)
            return this._allocateBakeHook.Original(renderer, obj);

        obj->TextW = (short)(wScaled + padX);
        obj->TextH = (short)(hScaled + extraHalf);
        var allocated = this._allocateBakeHook.Original(renderer, obj);
        if (allocated == 0 && (padX > 0 || extraHalf > 0))
        {
            padX = padTop = padBottom = 0;
            obj->TextW = (short)wScaled;
            obj->TextH = (short)hScaled;
            allocated = this._allocateBakeHook.Original(renderer, obj);
        }

        (obj->TextW, obj->TextH) = (w, h);
        if (allocated != 0 && (forceEntry || padX > 0 || padTop > 0 || padBottom > 0))
            this._bakes[bake] = new(scale, padX, padTop, padBottom);

        return allocated;
    }

    private void PrepareDetour(BakePlateRenderer* renderer, float* rect, AtkFontManager.FontSet* set, AtkTextNode* node)
    {
        this._prepareHook.Original(renderer, rect, set, node);
        var context = this._replacer.Context;
        context.ApplyNodeFace(set, node, context.TryGetNodeFaces(node, out var faces) ? faces : new NodeFaces(TextFace.NamePlate));

        // The original sets the node scale to 1, so a region allocated at another scale needs its own.
        var bake = renderer->CurrentBakeData;
        if (bake is not null && this._bakes.TryGetValue(bake, out var entry))
        {
            set->NodeScaleX = entry.Scale;
            set->NodeScaleY = entry.Scale;
            if (entry.PadX != 0)
            {
                rect[0] += entry.PadX;
                rect[2] -= entry.PadX * 2;
            }

            if (entry.PadTop != 0 || entry.PadBottom != 0)
            {
                rect[1] += entry.PadTop;
                rect[3] -= entry.PadTop + entry.PadBottom;
            }
        }
    }

    private void DrawBakedDetour(BakePlateRenderer* renderer, AtkResNode* node, BakeData* bake)
    {
        if (!this._bakes.TryGetValue(bake, out var entry))
        {
            this._drawBakedHook.Original(renderer, node, bake);
            return;
        }

        var scale = entry.Scale;

        var saved = node->Transform;
        var shown = MathF.Sqrt((saved.M11 * saved.M11) + (saved.M12 * saved.M12));

        // Plates shown over 100 percent up close or when targeted outgrow their bake, and are drawn live until baked again.
        var obj = bake->Object;
        if (shown > scale * (1 + ScaleTolerance) && !obj->NeedsToBeBaked && this.EffectiveMode == NamePlateMode.BakedAtFullSize)
            obj->NeedsToBeBaked = true;

        // The original point samples only under an exact identity transform (bilinear blurs moving plates even at 1:1), so the
        // node is given in bake pixels and a near-1 transform snaps to identity, as plates aren't rotated.
        var (width, height) = (node->Width, node->Height);
        var textYOffset = bake->TextYOffset;
        var exact = MathF.Abs((shown / scale) - 1) < ScaleTolerance;
        node->Transform = exact
                              ? new() { M11 = 1, M12 = 0, M21 = 0, M22 = 1 }
                              : new() { M11 = saved.M11 / scale, M12 = saved.M12 / scale, M21 = saved.M21 / scale, M22 = saved.M22 / scale };

        node->Width = (ushort)Math.Min(ushort.MaxValue, Misc.StdRound(width * scale));
        node->Height = (ushort)Math.Min(ushort.MaxValue, Misc.StdRound(height * scale));
        bake->TextYOffset = (short)(Misc.StdRound(textYOffset * scale) + entry.PadBottom);
        try
        {
            this._drawBakedHook.Original(renderer, node, bake);
        }
        finally
        {
            node->Transform = saved;
            (node->Width, node->Height) = (width, height);
            bake->TextYOffset = textYOffset;
        }
    }

    // Live mode borrows the renderer's own live mode, which the game's text render mode setting normally controls.
    private void BakePlateDrawDetour(BakePlateRenderer* renderer, AtkTextNode* node)
    {
        if (this.EffectiveMode != NamePlateMode.Live)
        {
            this._bakePlateDrawHook.Original(renderer, node);
            return;
        }

        var liveMode = &renderer->DisableFixedFontResolution;
        var saved = *liveMode;
        *liveMode = 1;
        try
        {
            this._bakePlateDrawHook.Original(renderer, node);
        }
        finally
        {
            *liveMode = saved;
        }
    }

    private readonly record struct BakeEntry(float Scale, int PadX, int PadTop, int PadBottom);

    private struct PlateSlot
    {
        public nint NameText;
        public NodeFaces Faces;
        public PlateCharacter Character;
    }

    /// <summary>What a plate's faces are chosen by: its character's name and world, and its kind.</summary>
    private readonly struct PlateCharacter
    {
        private readonly bool _set;
        private readonly nint _object;
        private readonly UIObjectKind _kind;
        private readonly ushort _world;
        private readonly byte[]? _name;

        public PlateCharacter(ClientGameObject* obj, UIObjectKind kind)
        {
            this._set = true;
            this._object = (nint)obj;
            this._kind = kind;
            this._world = obj is null ? (ushort)0 : WorldOf(obj);
            this._name = obj is null ? null : NameOf(obj).ToArray();
        }

        public bool Matches(ClientGameObject* obj, UIObjectKind kind) =>
            this._set && this._object == (nint)obj && this._kind == kind &&
            (obj is null || (WorldOf(obj) == this._world && NameOf(obj).SequenceEqual(this._name)));

        private static ushort WorldOf(ClientGameObject* obj) =>
            obj->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc ? ((ClientCharacter*)obj)->HomeWorld : (ushort)0;

        private static ReadOnlySpan<byte> NameOf(ClientGameObject* obj)
        {
            ReadOnlySpan<byte> name = obj->Name;
            var end = name.IndexOf((byte)0);
            return end < 0 ? name : name[..end];
        }
    }
}
