using System;
using System.Globalization;
using System.IO;
using System.Text;

using FontChanger.DalamudPlugin.Fonts.Shaders;

namespace FontChanger.ShaderGen;

/// <summary>FontEdgeSquares.hlsli is kept in the repository so that a build can compile FontEdgePS.hlsl with fxc alone.</summary>
internal static class Program
{
    private const string IncludeName = "FontEdgeSquares.hlsli";
    private const string IncludeLine = $"#include \"{IncludeName}\"";

    private static string IncludeText() =>
        "// SQUARE_REACH and DilateGatheredSquare for FontEdgePS.hlsl, written by FontChanger.ShaderGen --write-include; do\n"
        + "// not edit by hand.\n\n"
        + FontEdgeSquares.Generate() + "\n";

    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--write-include")
        {
            File.WriteAllText(Path.GetFullPath(args[1]), IncludeText());
            return 0;
        }

        if (args.Length is 3 or 4 && args[0] == "--subpixel" && (args.Length == 3 || args[3] == "--highlight"))
        {
            var sourcePath = Path.GetFullPath(args[1]);
            var source = File.ReadAllText(sourcePath).Replace("\r\n", "\n");
            if (args.Length == 4)
                source = "#define HIGHLIGHT\n#line 1\n" + source;
            return CompileAndVerify(
                source,
                sourcePath,
                Path.GetFullPath(args[2]),
                [
                    ("ClearTypeLevel", "0.234567891f", ShaderCode.ClearTypeLevelSentinel, 0.75f),
                    ("Contrast", "0.345678912f", ShaderCode.ContrastSentinel, 1.25f),
                    ("Gamma", "0.456789123f", ShaderCode.GammaSentinel, 2.2f),
                    ("GrayscaleContrast", "0.567891234f", ShaderCode.GrayscaleContrastSentinel, 2.5f),
                ]);
        }

        if (args.Length != 2)
        {
            Console.Error.WriteLine("usage: FontChanger.ShaderGen <FontEdgePS.hlsl> <output .cso>");
            Console.Error.WriteLine("       FontChanger.ShaderGen --write-include <FontEdgeSquares.hlsli>");
            Console.Error.WriteLine("       FontChanger.ShaderGen --subpixel <FontSubpixelPS.hlsl> <output .cso> [--highlight]");
            return 2;
        }

        var templatePath = Path.GetFullPath(args[0]);
        var template = File.ReadAllText(templatePath).Replace("\r\n", "\n");
        if (!template.Contains(IncludeLine, StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"{templatePath}: error: the line {IncludeLine} is missing.");
            return 1;
        }

        var includePath = Path.Combine(Path.GetDirectoryName(templatePath)!, IncludeName);
        if (!File.Exists(includePath) || File.ReadAllText(includePath).Replace("\r\n", "\n") != IncludeText())
        {
            Console.Error.WriteLine($"{includePath}: error: out of date; run FontChanger.ShaderGen --write-include \"{includePath}\".");
            return 1;
        }

        return CompileAndVerify(
            template,
            templatePath,
            Path.GetFullPath(args[1]),
            [("Softness", "0.123456789f", ShaderCode.SoftnessSentinel, 1.75f)]);
    }

    /// <summary>The plugin patches the bytecode rather than compiling, so patching must give what compiling does, byte for byte.</summary>
    private static int CompileAndVerify(
        string source,
        string sourcePath,
        string outputPath,
        (string Name, string SentinelLiteral, uint Sentinel, float TestValue)[] constants)
    {
        if (!D3DCompiler.Compile(Encoding.UTF8.GetBytes(source), sourcePath, "main", "ps_5_0", out var code, out var messages))
        {
            Console.Error.WriteLine(messages);
            return 1;
        }

        if (messages.Length > 0)
            Console.WriteLine(messages);

        var checksum = new byte[16];
        ShaderCode.ComputeChecksum(code, checksum);
        if (!checksum.AsSpan().SequenceEqual(code.AsSpan(4, 16)))
        {
            Console.Error.WriteLine($"{sourcePath}: error: the computed DXBC checksum differs from the compiler's.");
            return 1;
        }

        var withTest = source;
        var patches = new (uint Sentinel, float Value)[constants.Length];
        for (var i = 0; i < constants.Length; i++)
        {
            var (name, sentinelLiteral, sentinel, testValue) = constants[i];
            var declaration = $"static const float {name} = {sentinelLiteral};";
            if (!withTest.Contains(declaration, StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"{sourcePath}: error: the line {declaration} is missing.");
                return 1;
            }

            withTest = withTest.Replace(
                declaration,
                $"static const float {name} = {testValue.ToString("R", CultureInfo.InvariantCulture)}f;",
                StringComparison.Ordinal);
            patches[i] = (sentinel, testValue);
        }

        var patched = (byte[])code.Clone();
        if (!ShaderCode.PatchConstants(patched, patches))
        {
            Console.Error.WriteLine($"{sourcePath}: error: one or more patched constants aren't an immediate operand exactly once in the bytecode.");
            return 1;
        }

        if (!D3DCompiler.Compile(Encoding.UTF8.GetBytes(withTest), sourcePath, "main", "ps_5_0", out var expected, out messages))
        {
            Console.Error.WriteLine($"{sourcePath}: error: compiling with the test values failed: {messages}");
            return 1;
        }

        if (!patched.AsSpan().SequenceEqual(expected))
        {
            Console.Error.WriteLine($"{sourcePath}: error: patching the settings differs from compiling with them ({patched.Length} and {expected.Length} bytes).");
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllBytes(outputPath, code);
        File.WriteAllText(Path.ChangeExtension(outputPath, ".asm"), D3DCompiler.Disassemble(code));
        return 0;
    }
}
