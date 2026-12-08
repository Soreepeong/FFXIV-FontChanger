using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace FontChanger.DalamudPlugin.Fonts.Text;

/// <summary>A COM IDWriteTextAnalysisSource (left to right, en-us) that lives on the stack and must not move while in use.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct TextAnalysisSource
{
    private static readonly void* Vtable = AllocateVtable();
    private static readonly char* Locale = AllocateLocale();

    private readonly void* _vtable;
    private readonly char* _text;
    private readonly uint _length;

    /// <summary><paramref name="text"/> must stay pinned while the source is used.</summary>
    public TextAnalysisSource(char* text, uint length)
    {
        this._vtable = Vtable;
        this._text = text;
        this._length = length;
    }

    public IDWriteTextAnalysisSource* Get() => (IDWriteTextAnalysisSource*)Unsafe.AsPointer(ref this);

    private static void* AllocateVtable()
    {
        var vtable = (void**)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(TextAnalysisSource), sizeof(nint) * 8);
        vtable[0] = (delegate* unmanaged<void*, Guid*, void**, int>)&QueryInterfaceImpl;
        vtable[1] = (delegate* unmanaged<void*, uint>)&AddRefImpl;
        vtable[2] = (delegate* unmanaged<void*, uint>)&ReleaseImpl;
        vtable[3] = (delegate* unmanaged<void*, uint, char**, uint*, int>)&GetTextAtPositionImpl;
        vtable[4] = (delegate* unmanaged<void*, uint, char**, uint*, int>)&GetTextBeforePositionImpl;
        vtable[5] = (delegate* unmanaged<void*, DWRITE_READING_DIRECTION>)&GetParagraphReadingDirectionImpl;
        vtable[6] = (delegate* unmanaged<void*, uint, uint*, char**, int>)&GetLocaleNameImpl;
        vtable[7] = (delegate* unmanaged<void*, uint, uint*, IDWriteNumberSubstitution**, int>)&GetNumberSubstitutionImpl;
        return vtable;
    }

    private static char* AllocateLocale()
    {
        var locale = (char*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(TextAnalysisSource), sizeof(char) * 6);
        "en-us\0".CopyTo(new Span<char>(locale, 6));
        return locale;
    }

    [UnmanagedCallersOnly]
    private static int QueryInterfaceImpl(void* self, Guid* riid, void** ppv)
    {
        if (*riid == IID.IID_IUnknown || *riid == IID.IID_IDWriteTextAnalysisSource)
        {
            *ppv = self;
            return S.S_OK;
        }

        *ppv = null;
        return E.E_NOINTERFACE;
    }

    // Stack-allocated COM objects (this and the analyzer's sink) aren't reference counted.
    [UnmanagedCallersOnly]
    internal static uint AddRefImpl(void* self) => 1;

    [UnmanagedCallersOnly]
    internal static uint ReleaseImpl(void* self) => 1;

    [UnmanagedCallersOnly]
    private static int GetTextAtPositionImpl(void* self, uint position, char** text, uint* length)
    {
        var s = (TextAnalysisSource*)self;
        var inside = position < s->_length;
        *text = inside ? s->_text + position : null;
        *length = inside ? s->_length - position : 0;
        return S.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int GetTextBeforePositionImpl(void* self, uint position, char** text, uint* length)
    {
        var s = (TextAnalysisSource*)self;
        var inside = position != 0 && position <= s->_length;
        *text = inside ? s->_text : null;
        *length = inside ? position : 0;
        return S.S_OK;
    }

    [UnmanagedCallersOnly]
    private static DWRITE_READING_DIRECTION GetParagraphReadingDirectionImpl(void* self) =>
        DWRITE_READING_DIRECTION.DWRITE_READING_DIRECTION_LEFT_TO_RIGHT;

    [UnmanagedCallersOnly]
    private static int GetLocaleNameImpl(void* self, uint position, uint* length, char** locale)
    {
        var s = (TextAnalysisSource*)self;
        *length = position < s->_length ? s->_length - position : 0;
        *locale = Locale;
        return S.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int GetNumberSubstitutionImpl(void* self, uint position, uint* length, IDWriteNumberSubstitution** substitution)
    {
        var s = (TextAnalysisSource*)self;
        *length = position < s->_length ? s->_length - position : 0;
        *substitution = null;
        return S.S_OK;
    }
}
