using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using WowUI.Style;

namespace WowUI.Rendering.Gpu.Typography;

/// <summary>
/// Pure C#, zero-dependency OpenType <c>CFF </c> (v1) and <c>CFF2</c> (v2) Type 2 Charstring cubic Bezier outline decoder.
/// Supports non-CID and CID-keyed <c>FDArray</c>/<c>FDSelect</c> (Formats 0, 3, and 4) fonts such as <c>.otf</c> faces and
/// Android/Linux <c>NotoSansCJK-Regular.ttc</c> (<c>OTTO</c> + <c>CFF2</c>), including <c>GlobalSubrs</c>, per-FD <c>LocalSubrs</c>,
/// and default-instance <c>vsindex</c>/<c>blend</c> variation operators.
/// </summary>
internal sealed class CffFontDirectory
{
    private const int MaxCallStackDepth = 16;
    private const int MaxOperandStackSize = 512;
    private readonly int _charStringsOffset;
    private readonly int _globalSubrsOffset;
    private readonly int _fdSelectOffset;
    private readonly int[] _fdLocalSubrsOffsets;
    private readonly int[] _fdDefaultVsIndices;
    private readonly int[] _variationRegionCounts;

    private CffFontDirectory(
        bool isCff2,
        int charStringsOffset,
        int globalSubrsOffset,
        int fdSelectOffset,
        int[] fdLocalSubrsOffsets,
        int[] fdDefaultVsIndices,
        int[] variationRegionCounts)
    {
        IsCff2 = isCff2;
        _charStringsOffset = charStringsOffset;
        _globalSubrsOffset = globalSubrsOffset;
        _fdSelectOffset = fdSelectOffset;
        _fdLocalSubrsOffsets = fdLocalSubrsOffsets;
        _fdDefaultVsIndices = fdDefaultVsIndices;
        _variationRegionCounts = variationRegionCounts;
    }

    public bool IsCff2 { get; }

    public static bool TryParse(ReadOnlySpan<byte> cff, bool isCff2, [NotNullWhen(true)] out CffFontDirectory? directory)
    {
        directory = null;
        return isCff2 ? TryParseCff2(cff, out directory) : TryParseCff1(cff, out directory);
    }

    public bool TryAppendGlyphVectorPath(
        ReadOnlySpan<byte> cff,
        ushort glyphIndex,
        in Matrix3x2 transform,
        VectorPathBuilder builder,
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY)
    {
        if (!TryGetIndexEntry(cff, _charStringsOffset, IsCff2, glyphIndex, out var charString) || charString.IsEmpty)
        {
            return false;
        }

        var fdIdx = ResolveFontDictIndex(cff, glyphIndex);
        var localSubrsOff = (uint)fdIdx < (uint)_fdLocalSubrsOffsets.Length ? _fdLocalSubrsOffsets[fdIdx] : 0;
        var currentVsIndex = (uint)fdIdx < (uint)_fdDefaultVsIndices.Length ? _fdDefaultVsIndices[fdIdx] : 0;

        var globalCount = _globalSubrsOffset > 0 ? GetIndexCount(cff, _globalSubrsOffset, IsCff2) : 0;
        var localCount = localSubrsOff > 0 ? GetIndexCount(cff, localSubrsOff, IsCff2) : 0;
        var globalBias = ComputeSubrBias(globalCount);
        var localBias = ComputeSubrBias(localCount);

        var rentedStack = ArrayPool<float>.Shared.Rent(MaxOperandStackSize);
        Span<(int Start, int Length, int Pc)> callStack = stackalloc (int Start, int Length, int Pc)[MaxCallStackDepth];

        try
        {
            var stack = rentedStack.AsSpan(0, MaxOperandStackSize);
            var sp = 0;
            var callDepth = 0;

            var curStart = (int)Unsafe.ByteOffset(ref Unsafe.AsRef(in cff[0]), ref Unsafe.AsRef(in charString[0]));
            var curLen = charString.Length;
            var pc = 0;

            var curX = 0f;
            var curY = 0f;
            var hasSubpath = false;
            var clearedLeadingWidth = IsCff2;
            var stemCount = 0;

            while (true)
            {
                if (pc >= curLen)
                {
                    if (callDepth > 0)
                    {
                        var (Start, Length, Pc) = callStack[--callDepth];
                        curStart = Start;
                        curLen = Length;
                        pc = Pc;
                        continue;
                    }

                    break;
                }

                var span = cff.Slice(curStart, curLen);
                int b0 = span[pc++];

                if (b0 == 28)
                {
                    if (pc + 2 > curLen) return false;
                    var v = BinaryPrimitives.ReadInt16BigEndian(span.Slice(pc, 2));
                    pc += 2;
                    if (sp < stack.Length) stack[sp++] = v;
                    continue;
                }

                if (b0 is >= 32 and <= 246)
                {
                    if (sp < stack.Length) stack[sp++] = b0 - 139;
                    continue;
                }

                if (b0 is >= 247 and <= 250)
                {
                    if (pc >= curLen) return false;
                    var v = ((b0 - 247) * 256) + span[pc++] + 108;
                    if (sp < stack.Length) stack[sp++] = v;
                    continue;
                }

                if (b0 is >= 251 and <= 254)
                {
                    if (pc >= curLen) return false;
                    var v = -((b0 - 251) * 256) - span[pc++] - 108;
                    if (sp < stack.Length) stack[sp++] = v;
                    continue;
                }

                if (b0 == 255)
                {
                    if (pc + 4 > curLen) return false;
                    var fixedVal = BinaryPrimitives.ReadInt32BigEndian(span.Slice(pc, 4));
                    pc += 4;
                    if (sp < stack.Length) stack[sp++] = fixedVal / 65536f;
                    continue;
                }

                switch (b0)
                {
                    case 1:  // hstem
                    case 3:  // vstem
                    case 18: // hstemhm
                    case 23: // vstemhm
                    {
                            clearedLeadingWidth = !clearedLeadingWidth && (sp & 1) != 0 ? true : true;
                            stemCount += sp >> 1;
                        sp = 0;
                        break;
                    }

                    case 19: // hintmask
                    case 20: // cntrmask
                    {
                        if (sp > 0)
                        {
                            clearedLeadingWidth = true;
                            stemCount += sp >> 1;
                            sp = 0;
                        }
                        var maskBytes = (stemCount + 7) >> 3;
                        if (pc + maskBytes > curLen) return false;
                        pc += maskBytes;
                        break;
                    }

                    case 21: // rmoveto
                    {
                        if (sp < 2) { sp = 0; break; }
                        var baseIdx = !clearedLeadingWidth && sp > 2 ? 1 : sp - 2;
                        clearedLeadingWidth = true;
                        if (hasSubpath)
                        {
                            builder.Close();
                            hasSubpath = false;
                        }
                        curX += stack[baseIdx];
                        curY += stack[baseIdx + 1];
                        EmitMoveTo(curX, curY, in transform, builder, ref minX, ref minY, ref maxX, ref maxY);
                        hasSubpath = true;
                        sp = 0;
                        break;
                    }

                    case 22: // hmoveto
                    {
                        if (sp < 1) { sp = 0; break; }
                        var idx = !clearedLeadingWidth && sp > 1 ? 1 : sp - 1;
                        clearedLeadingWidth = true;
                        if (hasSubpath)
                        {
                            builder.Close();
                            hasSubpath = false;
                        }
                        curX += stack[idx];
                        EmitMoveTo(curX, curY, in transform, builder, ref minX, ref minY, ref maxX, ref maxY);
                        hasSubpath = true;
                        sp = 0;
                        break;
                    }

                    case 4: // vmoveto
                    {
                        if (sp < 1) { sp = 0; break; }
                        var idx = !clearedLeadingWidth && sp > 1 ? 1 : sp - 1;
                        clearedLeadingWidth = true;
                        if (hasSubpath)
                        {
                            builder.Close();
                            hasSubpath = false;
                        }
                        curY += stack[idx];
                        EmitMoveTo(curX, curY, in transform, builder, ref minX, ref minY, ref maxX, ref maxY);
                        hasSubpath = true;
                        sp = 0;
                        break;
                    }

                    case 5: // rlineto
                    {
                        for (var i = 0; i + 1 < sp; i += 2)
                        {
                            curX += stack[i];
                            curY += stack[i + 1];
                            EmitLineTo(curX, curY, in transform, builder, ref hasSubpath, ref minX, ref minY, ref maxX, ref maxY);
                        }
                        sp = 0;
                        break;
                    }

                    case 6: // hlineto
                    case 7: // vlineto
                    {
                        var horiz = b0 == 6;
                        for (var i = 0; i < sp; i++)
                        {
                            if (horiz) curX += stack[i];
                            else curY += stack[i];
                            EmitLineTo(curX, curY, in transform, builder, ref hasSubpath, ref minX, ref minY, ref maxX, ref maxY);
                            horiz = !horiz;
                        }
                        sp = 0;
                        break;
                    }

                    case 8: // rrcurveto
                    {
                        for (var i = 0; i + 5 < sp; i += 6)
                        {
                            EmitRelativeCubic(
                                stack[i], stack[i + 1],
                                stack[i + 2], stack[i + 3],
                                stack[i + 4], stack[i + 5],
                                ref curX, ref curY,
                                in transform, builder, ref hasSubpath,
                                ref minX, ref minY, ref maxX, ref maxY);
                        }
                        sp = 0;
                        break;
                    }

                    case 24: // rcurveline
                    {
                        var i = 0;
                        while (i + 5 < sp - 2)
                        {
                            EmitRelativeCubic(
                                stack[i], stack[i + 1],
                                stack[i + 2], stack[i + 3],
                                stack[i + 4], stack[i + 5],
                                ref curX, ref curY,
                                in transform, builder, ref hasSubpath,
                                ref minX, ref minY, ref maxX, ref maxY);
                            i += 6;
                        }
                        if (i + 1 < sp)
                        {
                            curX += stack[i];
                            curY += stack[i + 1];
                            EmitLineTo(curX, curY, in transform, builder, ref hasSubpath, ref minX, ref minY, ref maxX, ref maxY);
                        }
                        sp = 0;
                        break;
                    }

                    case 25: // rlinecurve
                    {
                        var i = 0;
                        while (i + 1 < sp - 6)
                        {
                            curX += stack[i];
                            curY += stack[i + 1];
                            EmitLineTo(curX, curY, in transform, builder, ref hasSubpath, ref minX, ref minY, ref maxX, ref maxY);
                            i += 2;
                        }
                        if (i + 5 < sp)
                        {
                            EmitRelativeCubic(
                                stack[i], stack[i + 1],
                                stack[i + 2], stack[i + 3],
                                stack[i + 4], stack[i + 5],
                                ref curX, ref curY,
                                in transform, builder, ref hasSubpath,
                                ref minX, ref minY, ref maxX, ref maxY);
                        }
                        sp = 0;
                        break;
                    }

                    case 26: // vvcurveto
                    {
                        var i = 0;
                        var leadDx = 0f;
                        if ((sp & 3) == 1)
                        {
                            leadDx = stack[i++];
                        }
                        while (i + 3 < sp)
                        {
                            EmitRelativeCubic(
                                leadDx, stack[i],
                                stack[i + 1], stack[i + 2],
                                0f, stack[i + 3],
                                ref curX, ref curY,
                                in transform, builder, ref hasSubpath,
                                ref minX, ref minY, ref maxX, ref maxY);
                            leadDx = 0f;
                            i += 4;
                        }
                        sp = 0;
                        break;
                    }

                    case 27: // hhcurveto
                    {
                        var i = 0;
                        var leadDy = 0f;
                        if ((sp & 3) == 1)
                        {
                            leadDy = stack[i++];
                        }
                        while (i + 3 < sp)
                        {
                            EmitRelativeCubic(
                                stack[i], leadDy,
                                stack[i + 1], stack[i + 2],
                                stack[i + 3], 0f,
                                ref curX, ref curY,
                                in transform, builder, ref hasSubpath,
                                ref minX, ref minY, ref maxX, ref maxY);
                            leadDy = 0f;
                            i += 4;
                        }
                        sp = 0;
                        break;
                    }

                    case 30: // vhcurveto
                    case 31: // hvcurveto
                    {
                        var vertFirst = b0 == 30;
                        var i = 0;
                        while (i + 3 < sp)
                        {
                            var hasExtra = (sp - i) == 5;
                            if (vertFirst)
                            {
                                var dy3 = hasExtra ? stack[i + 4] : 0f;
                                EmitRelativeCubic(
                                    0f, stack[i],
                                    stack[i + 1], stack[i + 2],
                                    stack[i + 3], dy3,
                                    ref curX, ref curY,
                                    in transform, builder, ref hasSubpath,
                                    ref minX, ref minY, ref maxX, ref maxY);
                            }
                            else
                            {
                                var dx3 = hasExtra ? stack[i + 4] : 0f;
                                EmitRelativeCubic(
                                    stack[i], 0f,
                                    stack[i + 1], stack[i + 2],
                                    dx3, stack[i + 3],
                                    ref curX, ref curY,
                                    in transform, builder, ref hasSubpath,
                                    ref minX, ref minY, ref maxX, ref maxY);
                            }
                            i += hasExtra ? 5 : 4;
                            vertFirst = !vertFirst;
                        }
                        sp = 0;
                        break;
                    }

                    case 10: // callsubr (LocalSubrs)
                    {
                        if (sp < 1 || localSubrsOff <= 0 || callDepth >= MaxCallStackDepth) return false;
                        var subrIdx = (int)MathF.Round(stack[--sp]) + localBias;
                        if (!TryGetIndexEntryRange(cff, localSubrsOff, IsCff2, subrIdx, out var sStart, out var sLen))
                        {
                            return false;
                        }
                        callStack[callDepth++] = (curStart, curLen, pc);
                        curStart = sStart;
                        curLen = sLen;
                        pc = 0;
                        break;
                    }

                    case 29: // callgsubr (GlobalSubrs)
                    {
                        if (sp < 1 || _globalSubrsOffset <= 0 || callDepth >= MaxCallStackDepth) return false;
                        var subrIdx = (int)MathF.Round(stack[--sp]) + globalBias;
                        if (!TryGetIndexEntryRange(cff, _globalSubrsOffset, IsCff2, subrIdx, out var gStart, out var gLen))
                        {
                            return false;
                        }
                        callStack[callDepth++] = (curStart, curLen, pc);
                        curStart = gStart;
                        curLen = gLen;
                        pc = 0;
                        break;
                    }

                    case 11: // return
                    {
                        if (callDepth <= 0) return false;
                        var frame = callStack[--callDepth];
                        curStart = frame.Start;
                        curLen = frame.Length;
                        pc = frame.Pc;
                        break;
                    }

                    case 14: // endchar
                    {
                        if (hasSubpath)
                        {
                            builder.Close();
                            hasSubpath = false;
                        }
                        return true;
                    }

                    case 15: // CFF2 vsindex
                    {
                        if (sp >= 1)
                        {
                            currentVsIndex = Math.Max(0, (int)MathF.Round(stack[sp - 1]));
                        }
                        sp = 0;
                        break;
                    }

                    case 16: // CFF2 blend (at default axis coords 0..0, retain base n values and drop n * k deltas)
                    {
                        if (sp < 1) return false;
                        var n = (int)MathF.Round(stack[--sp]);
                        if (n < 0) return false;
                        var k = (uint)currentVsIndex < (uint)_variationRegionCounts.Length
                            ? _variationRegionCounts[currentVsIndex]
                            : 0;
                        var deltaCount = n * k;
                        if (deltaCount > sp)
                        {
                            sp = 0;
                        }
                        else
                        {
                            sp -= deltaCount;
                        }
                        break;
                    }

                    case 12: // Two-byte escape operators (flex, math)
                    {
                        if (pc >= curLen) return false;
                        int b1 = span[pc++];
                        switch (b1)
                        {
                            case 35: // flex (dx1 dy1 dx2 dy2 dx3 dy3 dx4 dy4 dx5 dy5 dx6 dy6 fd)
                            {
                                if (sp >= 13)
                                {
                                    var baseOff = sp - 13;
                                    EmitRelativeCubic(
                                        stack[baseOff], stack[baseOff + 1],
                                        stack[baseOff + 2], stack[baseOff + 3],
                                        stack[baseOff + 4], stack[baseOff + 5],
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                    EmitRelativeCubic(
                                        stack[baseOff + 6], stack[baseOff + 7],
                                        stack[baseOff + 8], stack[baseOff + 9],
                                        stack[baseOff + 10], stack[baseOff + 11],
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                }
                                sp = 0;
                                break;
                            }

                            case 34: // hflex (dx1 dx2 dy2 dx3 dx4 dx5 dx6)
                            {
                                if (sp >= 7)
                                {
                                    var baseOff = sp - 7;
                                    var dy2 = stack[baseOff + 2];
                                    EmitRelativeCubic(
                                        stack[baseOff], 0f,
                                        stack[baseOff + 1], dy2,
                                        stack[baseOff + 3], 0f,
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                    EmitRelativeCubic(
                                        stack[baseOff + 4], 0f,
                                        stack[baseOff + 5], -dy2,
                                        stack[baseOff + 6], 0f,
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                }
                                sp = 0;
                                break;
                            }

                            case 36: // hflex1 (dx1 dy1 dx2 dy2 dx3 dx4 dx5 dy5 dx6)
                            {
                                if (sp >= 9)
                                {
                                    var baseOff = sp - 9;
                                    var dySum = stack[baseOff + 1] + stack[baseOff + 3] + stack[baseOff + 7];
                                    EmitRelativeCubic(
                                        stack[baseOff], stack[baseOff + 1],
                                        stack[baseOff + 2], stack[baseOff + 3],
                                        stack[baseOff + 4], 0f,
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                    EmitRelativeCubic(
                                        stack[baseOff + 5], 0f,
                                        stack[baseOff + 6], stack[baseOff + 7],
                                        stack[baseOff + 8], -dySum,
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                }
                                sp = 0;
                                break;
                            }

                            case 37: // flex1 (dx1 dy1 dx2 dy2 dx3 dy3 dx4 dy4 dx5 dy5 d6)
                            {
                                if (sp >= 11)
                                {
                                    var baseOff = sp - 11;
                                    var dxSum = stack[baseOff] + stack[baseOff + 2] + stack[baseOff + 4] + stack[baseOff + 6] + stack[baseOff + 8];
                                    var dySum = stack[baseOff + 1] + stack[baseOff + 3] + stack[baseOff + 5] + stack[baseOff + 7] + stack[baseOff + 9];
                                    float dx6, dy6;
                                    if (MathF.Abs(dxSum) > MathF.Abs(dySum))
                                    {
                                        dx6 = stack[baseOff + 10];
                                        dy6 = -dySum;
                                    }
                                    else
                                    {
                                        dx6 = -dxSum;
                                        dy6 = stack[baseOff + 10];
                                    }
                                    EmitRelativeCubic(
                                        stack[baseOff], stack[baseOff + 1],
                                        stack[baseOff + 2], stack[baseOff + 3],
                                        stack[baseOff + 4], stack[baseOff + 5],
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                    EmitRelativeCubic(
                                        stack[baseOff + 6], stack[baseOff + 7],
                                        stack[baseOff + 8], stack[baseOff + 9],
                                        dx6, dy6,
                                        ref curX, ref curY,
                                        in transform, builder, ref hasSubpath,
                                        ref minX, ref minY, ref maxX, ref maxY);
                                }
                                sp = 0;
                                break;
                            }

                            default:
                                sp = 0;
                                break;
                        }
                        break;
                    }

                    default:
                        sp = 0;
                        break;
                }
            }

            if (hasSubpath)
            {
                builder.Close();
            }
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rentedStack);
        }
    }

    private static void EmitMoveTo(
        float x,
        float y,
        in Matrix3x2 transform,
        VectorPathBuilder builder,
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY)
    {
        var p = Vector2.Transform(new Vector2(x, y), transform);
        ExpandPoint(p, ref minX, ref minY, ref maxX, ref maxY);
        builder.MoveTo(p.X, p.Y);
    }

    private static void EmitLineTo(
        float x,
        float y,
        in Matrix3x2 transform,
        VectorPathBuilder builder,
        ref bool hasSubpath,
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY)
    {
        var p = Vector2.Transform(new Vector2(x, y), transform);
        ExpandPoint(p, ref minX, ref minY, ref maxX, ref maxY);
        if (!hasSubpath)
        {
            builder.MoveTo(p.X, p.Y);
            hasSubpath = true;
        }
        else
        {
            builder.LineTo(p.X, p.Y);
        }
    }

    private static void EmitRelativeCubic(
        float dxa,
        float dya,
        float dxb,
        float dyb,
        float dxc,
        float dyc,
        ref float curX,
        ref float curY,
        in Matrix3x2 transform,
        VectorPathBuilder builder,
        ref bool hasSubpath,
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY)
    {
        if (!hasSubpath)
        {
            EmitMoveTo(curX, curY, in transform, builder, ref minX, ref minY, ref maxX, ref maxY);
            hasSubpath = true;
        }

        var c1x = curX + dxa;
        var c1y = curY + dya;
        var c2x = c1x + dxb;
        var c2y = c1y + dyb;
        curX = c2x + dxc;
        curY = c2y + dyc;

        var p1 = Vector2.Transform(new Vector2(c1x, c1y), transform);
        var p2 = Vector2.Transform(new Vector2(c2x, c2y), transform);
        var p3 = Vector2.Transform(new Vector2(curX, curY), transform);
        ExpandPoint(p1, ref minX, ref minY, ref maxX, ref maxY);
        ExpandPoint(p2, ref minX, ref minY, ref maxX, ref maxY);
        ExpandPoint(p3, ref minX, ref minY, ref maxX, ref maxY);
        builder.CubicTo(p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExpandPoint(Vector2 p, ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        if (p.X < minX) minX = p.X;
        if (p.X > maxX) maxX = p.X;
        if (p.Y < minY) minY = p.Y;
        if (p.Y > maxY) maxY = p.Y;
    }

    private static bool TryParseCff1(ReadOnlySpan<byte> cff, [NotNullWhen(true)] out CffFontDirectory? directory)
    {
        directory = null;
        if (cff.Length < 4 || cff[0] != 1)
        {
            return false;
        }

        int hdrSize = cff[2];
        if (hdrSize < 4 || hdrSize >= cff.Length)
        {
            return false;
        }

        if (!TrySkipIndex(cff, hdrSize, isCff2: false, out var topDictIndexPos))
        {
            return false;
        }

        if (!TryGetIndexEntry(cff, topDictIndexPos, isCff2: false, 0, out var topDict)
            || !TrySkipIndex(cff, topDictIndexPos, isCff2: false, out var stringIndexPos)
            || !TrySkipIndex(cff, stringIndexPos, isCff2: false, out var globalSubrsPos))
        {
            return false;
        }

        ReadTopOrFontDict(
            topDict,
            [],
            out var charStringsOff,
            out var fdArrayOff,
            out var fdSelectOff,
            out var privateSize,
            out var privateOff,
            out _);

        if (charStringsOff <= 0 || charStringsOff >= cff.Length)
        {
            return false;
        }

        BuildFontDictSubrs(
            cff,
            isCff2: false,
            fdArrayOff,
            privateSize,
            privateOff,
            [],
            out var fdLocalSubrs,
            out var fdVsIndices);

        directory = new CffFontDirectory(
            isCff2: false,
            charStringsOffset: charStringsOff,
            globalSubrsOffset: globalSubrsPos < cff.Length ? globalSubrsPos : 0,
            fdSelectOffset: fdSelectOff,
            fdLocalSubrsOffsets: fdLocalSubrs,
            fdDefaultVsIndices: fdVsIndices,
            variationRegionCounts: []);
        return true;
    }

    private static bool TryParseCff2(ReadOnlySpan<byte> cff, [NotNullWhen(true)] out CffFontDirectory? directory)
    {
        directory = null;
        if (cff.Length < 5 || cff[0] != 2)
        {
            return false;
        }

        int hdrSize = cff[2];
        var topDictLen = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(3, 2));
        if (hdrSize < 5 || hdrSize + topDictLen > cff.Length)
        {
            return false;
        }

        var topDict = cff.Slice(hdrSize, topDictLen);
        var globalSubrsPos = hdrSize + topDictLen;

        ReadTopOrFontDict(
            topDict,
            [],
            out var charStringsOff,
            out var fdArrayOff,
            out var fdSelectOff,
            out var privateSize,
            out var privateOff,
            out var vstoreOff);

        if (charStringsOff <= 0 || charStringsOff >= cff.Length)
        {
            return false;
        }

        var regionCounts = ParseVariationRegionCounts(cff, vstoreOff);
        BuildFontDictSubrs(
            cff,
            isCff2: true,
            fdArrayOff,
            privateSize,
            privateOff,
            regionCounts,
            out var fdLocalSubrs,
            out var fdVsIndices);

        directory = new CffFontDirectory(
            isCff2: true,
            charStringsOffset: charStringsOff,
            globalSubrsOffset: globalSubrsPos < cff.Length ? globalSubrsPos : 0,
            fdSelectOffset: fdSelectOff,
            fdLocalSubrsOffsets: fdLocalSubrs,
            fdDefaultVsIndices: fdVsIndices,
            variationRegionCounts: regionCounts);
        return true;
    }

    private static int[] ParseVariationRegionCounts(ReadOnlySpan<byte> cff, int vstoreOffset)
    {
        if (vstoreOffset <= 0 || vstoreOffset + 10 > cff.Length)
        {
            return [];
        }

        // CFF2 VariationStore: uint16 length, followed by OpenType ItemVariationStore
        var storeLen = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(vstoreOffset, 2));
        var ivsStart = vstoreOffset + 2;
        if (storeLen < 8 || ivsStart + storeLen > cff.Length)
        {
            return [];
        }

        var ivs = cff.Slice(ivsStart, storeLen);
        var format = BinaryPrimitives.ReadUInt16BigEndian(ivs);
        if (format != 1)
        {
            return [];
        }

        var dataCount = BinaryPrimitives.ReadUInt16BigEndian(ivs.Slice(6, 2));
        if (dataCount == 0 || 8 + (dataCount * 4) > ivs.Length)
        {
            return [];
        }

        var counts = new int[dataCount];
        for (var i = 0; i < dataCount; i++)
        {
            var subOff = BinaryPrimitives.ReadUInt32BigEndian(ivs.Slice(8 + (i * 4), 4));
            if (subOff <= (uint)(ivs.Length - 6))
            {
                counts[i] = BinaryPrimitives.ReadUInt16BigEndian(ivs.Slice((int)subOff + 4, 2));
            }
        }
        return counts;
    }

    private static void BuildFontDictSubrs(
        ReadOnlySpan<byte> cff,
        bool isCff2,
        int fdArrayOff,
        int topPrivateSize,
        int topPrivateOff,
        int[] variationRegionCounts,
        out int[] fdLocalSubrs,
        out int[] fdDefaultVsIndices)
    {
        if (fdArrayOff > 0 && fdArrayOff < cff.Length)
        {
            var fdCount = GetIndexCount(cff, fdArrayOff, isCff2);
            if (fdCount is > 0 and <= 4096)
            {
                fdLocalSubrs = new int[fdCount];
                fdDefaultVsIndices = new int[fdCount];
                for (var i = 0; i < fdCount; i++)
                {
                    if (!TryGetIndexEntry(cff, fdArrayOff, isCff2, i, out var fdDict))
                    {
                        continue;
                    }

                    ReadTopOrFontDict(fdDict, variationRegionCounts, out _, out _, out _, out var pSize, out var pOff, out _);
                    ReadPrivateDict(cff, pOff, pSize, variationRegionCounts, out fdLocalSubrs[i], out fdDefaultVsIndices[i]);
                }
                return;
            }
        }

        ReadPrivateDict(cff, topPrivateOff, topPrivateSize, variationRegionCounts, out var singleSubrs, out var singleVs);
        fdLocalSubrs = [singleSubrs];
        fdDefaultVsIndices = [singleVs];
    }

    private static void ReadPrivateDict(
        ReadOnlySpan<byte> cff,
        int privateOff,
        int privateSize,
        int[] variationRegionCounts,
        out int localSubrsOff,
        out int defaultVsIndex)
    {
        localSubrsOff = 0;
        defaultVsIndex = 0;
        if (privateOff <= 0 || privateSize <= 0 || privateOff > cff.Length - privateSize)
        {
            return;
        }

        var dict = cff.Slice(privateOff, privateSize);
        Span<double> ops = stackalloc double[64];
        var opCount = 0;
        var curVs = 0;
        var pos = 0;

        while (pos < dict.Length)
        {
            int b0 = dict[pos];
            if (b0 >= 28)
            {
                if (!TryReadDictNumber(dict, ref pos, out var num)) break;
                if (opCount < ops.Length) ops[opCount++] = num;
                continue;
            }

            pos++;
            if (b0 == 12)
            {
                if (pos >= dict.Length) break;
                pos++;
                opCount = 0;
                continue;
            }

            if (b0 == 22) // CFF2 Private DICT vsindex
            {
                if (opCount >= 1)
                {
                    curVs = Math.Max(0, (int)Math.Round(ops[opCount - 1]));
                    defaultVsIndex = curVs;
                }
                opCount = 0;
                continue;
            }

            if (b0 == 23) // CFF2 Private DICT blend
            {
                if (opCount >= 1)
                {
                    var n = Math.Max(0, (int)Math.Round(ops[--opCount]));
                    var k = (uint)curVs < (uint)variationRegionCounts.Length ? variationRegionCounts[curVs] : 0;
                    var drop = n * k;
                    opCount = drop <= opCount ? opCount - drop : 0;
                }
                continue;
            }

            if (b0 == 19 && opCount >= 1) // Subrs (relative to Private DICT start)
            {
                var rel = (int)Math.Round(ops[opCount - 1]);
                if (rel > 0 && privateOff + rel < cff.Length)
                {
                    localSubrsOff = privateOff + rel;
                }
            }

            opCount = 0;
        }
    }

    private static void ReadTopOrFontDict(
        ReadOnlySpan<byte> dict,
        int[] variationRegionCounts,
        out int charStringsOff,
        out int fdArrayOff,
        out int fdSelectOff,
        out int privateSize,
        out int privateOff,
        out int vstoreOff)
    {
        charStringsOff = 0;
        fdArrayOff = 0;
        fdSelectOff = 0;
        privateSize = 0;
        privateOff = 0;
        vstoreOff = 0;

        Span<double> ops = stackalloc double[64];
        var opCount = 0;
        var pos = 0;

        while (pos < dict.Length)
        {
            int b0 = dict[pos];
            if (b0 >= 28)
            {
                if (!TryReadDictNumber(dict, ref pos, out var num)) break;
                if (opCount < ops.Length) ops[opCount++] = num;
                continue;
            }

            pos++;
            if (b0 == 12)
            {
                if (pos >= dict.Length) break;
                int b1 = dict[pos++];
                if (b1 == 36 && opCount >= 1)
                {
                    fdArrayOff = (int)Math.Round(ops[opCount - 1]);
                }
                else if (b1 == 37 && opCount >= 1)
                {
                    fdSelectOff = (int)Math.Round(ops[opCount - 1]);
                }
                opCount = 0;
                continue;
            }

            if (b0 == 23 && variationRegionCounts.Length > 0 && opCount >= 1)
            {
                var n = Math.Max(0, (int)Math.Round(ops[--opCount]));
                var drop = n * variationRegionCounts[0];
                opCount = drop <= opCount ? opCount - drop : 0;
                continue;
            }

            switch (b0)
            {
                case 17:
                    if (opCount >= 1) charStringsOff = (int)Math.Round(ops[opCount - 1]);
                    break;
                case 18:
                    if (opCount >= 2)
                    {
                        privateSize = (int)Math.Round(ops[opCount - 2]);
                        privateOff = (int)Math.Round(ops[opCount - 1]);
                    }
                    break;
                case 24:
                    if (opCount >= 1) vstoreOff = (int)Math.Round(ops[opCount - 1]);
                    break;
            }

            opCount = 0;
        }
    }

    private static bool TryReadDictNumber(ReadOnlySpan<byte> dict, ref int pos, out double value)
    {
        value = 0.0;
        if (pos >= dict.Length) return false;

        int b0 = dict[pos++];
        if (b0 is >= 32 and <= 246)
        {
            value = b0 - 139;
            return true;
        }
        if (b0 is >= 247 and <= 250)
        {
            if (pos >= dict.Length) return false;
            value = ((b0 - 247) * 256) + dict[pos++] + 108;
            return true;
        }
        if (b0 is >= 251 and <= 254)
        {
            if (pos >= dict.Length) return false;
            value = -((b0 - 251) * 256) - dict[pos++] - 108;
            return true;
        }
        if (b0 == 28)
        {
            if (pos + 2 > dict.Length) return false;
            value = BinaryPrimitives.ReadInt16BigEndian(dict.Slice(pos, 2));
            pos += 2;
            return true;
        }
        if (b0 == 29)
        {
            if (pos + 4 > dict.Length) return false;
            value = BinaryPrimitives.ReadInt32BigEndian(dict.Slice(pos, 4));
            pos += 4;
            return true;
        }
        if (b0 == 30)
        {
            // BCD floating-point nibble encoding
            Span<char> chars = stackalloc char[64];
            var ci = 0;
            var done = false;
            while (pos < dict.Length && !done)
            {
                var packed = dict[pos++];
                for (var nibIdx = 0; nibIdx < 2; nibIdx++)
                {
                    var nib = nibIdx == 0 ? (packed >> 4) : (packed & 0x0F);
                    if (nib == 0x0F)
                    {
                        done = true;
                        break;
                    }
                    if (ci + 2 >= chars.Length) continue;
                    switch (nib)
                    {
                        case <= 9: chars[ci++] = (char)('0' + nib); break;
                        case 0x0A: chars[ci++] = '.'; break;
                        case 0x0B: chars[ci++] = 'E'; break;
                        case 0x0C: chars[ci++] = 'E'; chars[ci++] = '-'; break;
                        case 0x0E: chars[ci++] = '-'; break;
                    }
                }
            }
            _ = double.TryParse(chars[..ci], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            return true;
        }

        return false;
    }

    private int ResolveFontDictIndex(ReadOnlySpan<byte> cff, ushort glyphIndex)
    {
        if (_fdSelectOffset <= 0 || _fdSelectOffset >= cff.Length)
        {
            return 0;
        }

        var fds = cff[_fdSelectOffset..];
        int format = fds[0];
        if (format == 0)
        {
            return 1 + glyphIndex < fds.Length ? fds[1 + glyphIndex] : 0;
        }

        if (format == 3 && fds.Length >= 5)
        {
            var nRanges = BinaryPrimitives.ReadUInt16BigEndian(fds.Slice(1, 2));
            if (3 + (nRanges * 3) + 2 > fds.Length) return 0;

            var lo = 0;
            var hi = nRanges - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var recOff = 3 + (mid * 3);
                var first = BinaryPrimitives.ReadUInt16BigEndian(fds.Slice(recOff, 2));
                var nextFirst = BinaryPrimitives.ReadUInt16BigEndian(fds.Slice(recOff + 3, 2));
                if (glyphIndex < first) hi = mid - 1;
                else if (glyphIndex >= nextFirst) lo = mid + 1;
                else return fds[recOff + 2];
            }
            return 0;
        }

        if (format == 4 && fds.Length >= 9)
        {
            var nRanges = BinaryPrimitives.ReadUInt32BigEndian(fds.Slice(1, 4));
            if (nRanges == 0u || 5UL + ((ulong)nRanges * 6UL) + 4UL > (ulong)fds.Length) return 0;

            var lo = 0;
            var hi = (int)nRanges - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var recOff = 5 + (mid * 6);
                var first = BinaryPrimitives.ReadUInt32BigEndian(fds.Slice(recOff, 4));
                var nextFirst = BinaryPrimitives.ReadUInt32BigEndian(fds.Slice(recOff + 6, 4));
                if (glyphIndex < first) hi = mid - 1;
                else if (glyphIndex >= nextFirst) lo = mid + 1;
                else return BinaryPrimitives.ReadUInt16BigEndian(fds.Slice(recOff + 4, 2));
            }
        }

        return 0;
    }

    private static int ComputeSubrBias(int count)
        => count < 1240 ? 107 : (count < 33900 ? 1131 : 32768);

    private static int GetIndexCount(ReadOnlySpan<byte> cff, int indexOffset, bool isCff2)
    {
        if (indexOffset < 0) return 0;
        if (isCff2)
        {
            if (indexOffset + 4 > cff.Length) return 0;
            var c = BinaryPrimitives.ReadUInt32BigEndian(cff.Slice(indexOffset, 4));
            return c <= int.MaxValue ? (int)c : 0;
        }
        else
        {
            if (indexOffset + 2 > cff.Length) return 0;
            return BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(indexOffset, 2));
        }
    }

    private static bool TrySkipIndex(ReadOnlySpan<byte> cff, int indexOffset, bool isCff2, out int nextOffset)
    {
        nextOffset = 0;
        if (!TryReadIndexHeader(cff, indexOffset, isCff2, out var count, out var offSize, out var offsetsStart, out var dataBase))
        {
            return false;
        }

        if (count == 0)
        {
            nextOffset = offsetsStart;
            return true;
        }

        var lastOff = ReadOffsetValue(cff, offsetsStart + (count * offSize), offSize);
        if (lastOff < 1 || dataBase + lastOff > cff.Length)
        {
            return false;
        }

        nextOffset = dataBase + lastOff;
        return true;
    }

    private static bool TryGetIndexEntry(
        ReadOnlySpan<byte> cff,
        int indexOffset,
        bool isCff2,
        int entryIndex,
        out ReadOnlySpan<byte> entry)
    {
        if (TryGetIndexEntryRange(cff, indexOffset, isCff2, entryIndex, out var start, out var length))
        {
            entry = cff.Slice(start, length);
            return true;
        }

        entry = [];
        return false;
    }

    private static bool TryGetIndexEntryRange(
        ReadOnlySpan<byte> cff,
        int indexOffset,
        bool isCff2,
        int entryIndex,
        out int entryStart,
        out int entryLength)
    {
        entryStart = 0;
        entryLength = 0;
        if (entryIndex < 0
            || !TryReadIndexHeader(cff, indexOffset, isCff2, out var count, out var offSize, out var offsetsStart, out var dataBase)
            || entryIndex >= count)
        {
            return false;
        }

        var off0 = ReadOffsetValue(cff, offsetsStart + (entryIndex * offSize), offSize);
        var off1 = ReadOffsetValue(cff, offsetsStart + ((entryIndex + 1) * offSize), offSize);
        if (off0 < 1 || off1 < off0 || dataBase + off1 > cff.Length)
        {
            return false;
        }

        entryStart = dataBase + off0;
        entryLength = off1 - off0;
        return true;
    }

    private static bool TryReadIndexHeader(
        ReadOnlySpan<byte> cff,
        int indexOffset,
        bool isCff2,
        out int count,
        out int offSize,
        out int offsetsStart,
        out int dataBaseMinusOne)
    {
        count = 0;
        offSize = 0;
        offsetsStart = 0;
        dataBaseMinusOne = 0;

        if (indexOffset < 0) return false;
        int headerPos;
        if (isCff2)
        {
            if (indexOffset + 4 > cff.Length) return false;
            var rawCount = BinaryPrimitives.ReadUInt32BigEndian(cff.Slice(indexOffset, 4));
            if (rawCount > 262144u) return false;
            count = (int)rawCount;
            headerPos = indexOffset + 4;
        }
        else
        {
            if (indexOffset + 2 > cff.Length) return false;
            count = BinaryPrimitives.ReadUInt16BigEndian(cff.Slice(indexOffset, 2));
            headerPos = indexOffset + 2;
        }

        if (count == 0)
        {
            offsetsStart = headerPos;
            dataBaseMinusOne = headerPos - 1;
            return true;
        }

        if (headerPos >= cff.Length) return false;
        offSize = cff[headerPos];
        if (offSize is < 1 or > 4) return false;

        offsetsStart = headerPos + 1;
        var offsetsBytes = (long)(count + 1) * offSize;
        if (offsetsStart + offsetsBytes > cff.Length) return false;

        dataBaseMinusOne = offsetsStart + (int)offsetsBytes - 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadOffsetValue(ReadOnlySpan<byte> cff, int pos, int offSize) => offSize switch
    {
        1 => cff[pos],
        2 => (cff[pos] << 8) | cff[pos + 1],
        3 => (cff[pos] << 16) | (cff[pos + 1] << 8) | cff[pos + 2],
        4 => BinaryPrimitives.ReadInt32BigEndian(cff.Slice(pos, 4)),
        _ => 0
    };
}
