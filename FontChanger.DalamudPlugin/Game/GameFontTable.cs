using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;

using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.Interop;

namespace FontChanger.DalamudPlugin.Game;

// Lobby fonts load from one of two tables, picked by a module setting that isn't kept, so the table is found by matching font sizes.
internal static unsafe class GameFontTable
{
    private static string[]? _gameNames;
    private static string[]? _lobbyNamesA;
    private static string[]? _lobbyNamesB;

    public static IReadOnlyList<string> Families { get; private set; } = [];

    public static void Initialize()
    {
        _lobbyNamesA = Read(AtkFontManager.LobbyFontTableStandardResolution());
        _lobbyNamesB = Read(AtkFontManager.LobbyFontTableHighResolution());
        _gameNames = Read(AtkFontManager.GameFontTable());
        Families = _gameNames.Select(Preset.FamilyOf).Where(f => f.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<(string Name, float Size)> FontNamesOf(string family) =>
        (_gameNames ?? [])
        .Where(n => string.Equals(Preset.FamilyOf(n), family, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(n => (n, SizeFromFdtFileName(n)))
        .Where(f => f.Item2 > 0)
        .ToList();

    public static bool TryGetSize(string fontName, out float size)
    {
        if (_gameNames is not null
            && Array.Exists(_gameNames, n => string.Equals(n, fontName, StringComparison.OrdinalIgnoreCase))
            && SizeFromFdtFileName(fontName) is > 0 and var found)
        {
            size = found;
            return true;
        }

        size = 0;
        return false;
    }

    public static bool TryGetFontName(AtkFontManager.Font* font, [NotNullWhen(true)] out string? fontName)
    {
        fontName = null;
        if (!TryGetManager(out var manager, out var count))
            return false;
        var index = (int)(font - manager->Fonts);
        if (index < 0 || index >= count)
            return false;
        string[]? lobbyNames = null;
        fontName = NameAt(manager, index, count, ref lobbyNames);
        return true;
    }

    public static bool TryFindFont(string fontName, out Pointer<AtkFontManager.Font> font)
    {
        font = null;
        if (!TryGetManager(out var manager, out var count))
            return false;
        string[]? lobbyNames = null;
        for (var i = 0; i < count; i++)
        {
            if (string.Equals(NameAt(manager, i, count, ref lobbyNames), fontName, StringComparison.OrdinalIgnoreCase))
            {
                font = manager->Fonts + i;
                return true;
            }
        }

        return false;
    }

    private static bool TryGetManager(out AtkFontManager* manager, out int count)
    {
        var stage = AtkStage.Instance();
        manager = stage is not null ? stage->AtkFontManager : null;
        if (_gameNames is null || manager is null || manager->Fonts is null)
        {
            count = 0;
            return false;
        }

        count = Math.Min((int)manager->FontCount, AtkFontManager.FontTableEntry.Count);
        return true;
    }

    private static string NameAt(AtkFontManager* manager, int index, int count, ref string[]? lobbyNames) =>
        IsLobby(manager->Fonts + index) ? (lobbyNames ??= LobbyNames(manager, count))[index] : _gameNames![index];

    private static string[] LobbyNames(AtkFontManager* manager, int count)
    {
        var a = 0;
        var b = 0;
        for (var i = 0; i < count; i++)
        {
            var f = manager->Fonts + i;
            if (!IsLobby(f))
                continue;
            a += SizeFromFdtFileName(_lobbyNamesA![i]) == f->Size ? 1 : 0;
            b += SizeFromFdtFileName(_lobbyNamesB![i]) == f->Size ? 1 : 0;
        }

        return b > a ? _lobbyNamesB! : _lobbyNamesA!;
    }

    private static bool IsLobby(AtkFontManager.Font* font)
    {
        var handle = (ResourceHandle*)font->TextureResourceHandles[0].Value;
        if (handle is null || handle->FileName.Length is 0 or > 4096)
            return false;
        var fileName = handle->FileName.AsSpan(0, (int)handle->FileName.Length);
        var lobby = "font_lobby"u8;
        for (var i = 0; i + lobby.Length <= fileName.Length; i++)
        {
            if (Ascii.EqualsIgnoreCase(fileName.Slice(i, lobby.Length), lobby))
                return true;
        }

        return false;
    }

    private static float SizeFromFdtFileName(string name) => GameFonts.TryFind(name, out var font) ? font.Size : 0;

    private static string[] Read(AtkFontManager.FontTableEntry* table)
    {
        var names = new string[AtkFontManager.FontTableEntry.Count];
        for (var i = 0; i < AtkFontManager.FontTableEntry.Count; i++)
        {
            var name = table[i].FdtName.ToString();
            if (name.EndsWith(".fdt", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (name.EndsWith("_lobby", StringComparison.OrdinalIgnoreCase))
                name = name[..^6];
            names[i] = name;
        }

        return names;
    }
}
