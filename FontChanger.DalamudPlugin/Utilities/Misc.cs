using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Interface.GameFonts;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace FontChanger.DalamudPlugin.Utilities;

public static unsafe class Misc
{
    [Conditional("DEBUG")]
    public static void DebugAssertMainThread() => ThreadSafety.AssertMainThread();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T DebugAssertMainThread<T>(T value)
    {
        DebugAssertMainThread();
        return value;
    }

    public static float StdRound(float value) => MathF.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>As AtkFontManager.BuildFont loads it: above 35 px, U+E020-E027 and U+E0BB lose their first column.</summary>
    public static FdtReader.FontTableEntry? FindGameGlyph(this FdtReader fdt, int codepoint)
    {
        if (fdt.FindGlyph(codepoint) is not { } g)
            return null;
        if (fdt.FontHeader.Size > 35 && codepoint is (>= 0xE020 and <= 0xE027) or 0xE0BB && g.BoundingWidth > 0)
        {
            g.TextureOffsetX++;
            g.BoundingWidth--;
        }

        return g;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ThrowOnError(this HRESULT hr)
    {
        if (hr.FAILED)
            Marshal.ThrowExceptionForHR(hr.Value);
    }

    public static HRESULT CreateFontFace(this ref IDWriteFont3 font, IDWriteFontFace5** face)
    {
        using var face3 = default(MyComPtr<IDWriteFontFace3>);
        var hr = font.CreateFontFace(face3.GetAddressOf());
        return hr.FAILED ? hr : face3.CopyTo(face);
    }

    extension<T>(ref T child) where T : unmanaged, ID3D11DeviceChild.Interface
    {
        public MyComPtr<ID3D11Device> GetDevice()
        {
            var device = default(MyComPtr<ID3D11Device>);
            child.GetDevice(device.GetAddressOf());
            return device;
        }

        public MyComPtr<ID3D11DeviceContext> GetImmediateContext()
        {
            using var device = child.GetDevice();
            var context = default(MyComPtr<ID3D11DeviceContext>);
            device.Value->GetImmediateContext(context.GetAddressOf());
            return context;
        }
    }
}
