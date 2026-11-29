using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using ComUI.Domain.Points;

namespace ComUI.Domain.IO;

/// <summary>
/// XYZ 文本读取结果：帧 + 跳过的坏行数（D2 导入切换语义对齐现版 CloudPointIO.LoadXyz，
/// PM 预审 2026-11-22 裁定：补白 200、坏行跳行计数、四分隔符——用户可见行为零变化）。
/// </summary>
/// <param name="Frame">拷贝路径产出的标准帧（Origin=零锚点）。</param>
/// <param name="SkippedLines">跳过的坏行数（坐标不足/解析失败——不中断，与现版语义一致）。</param>
public sealed record XyzReadResult(PointFrame Frame, int SkippedLines);

/// <summary>
/// XYZ 文本读取器：每行「x y z [r g b]」，分隔符=空白/逗号/分号（对齐现版四分隔符）；
/// InvariantCulture；空行与 '#' 注释行跳过；**坏行跳过并计数，不中断**（坐标解析失败，现版语义）；
/// **颜色字节非法（如 300）= 保点补 200 继续本行**（几何保全优先，PM 裁定 ②，与现版保点语义一致）；
/// 混行列缺颜色行补白（200,200,200）；全程无颜色则帧不带 rgb 槽。**整文件级异常**：文件不含
/// 有效点（空/全坏行）才抛 <see cref="InvalidPointFileException"/>。
/// </summary>
public static class XyzReader
{
    /// <summary>读取 XYZ 文本文件为点云帧 + 坏行计数。</summary>
    /// <exception cref="InvalidPointFileException">文件不含有效点（空文件/全部坏行）。</exception>
    public static XyzReadResult Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var xyz = new List<float>(1 << 12);
        var lineColors = new List<(bool Has, byte R, byte G, byte B)>(1 << 10);
        int skipped = 0;

        using var reader = new StreamReader(path);
        while (reader.ReadLine() is { } line)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;   // 空行/注释跳过

            var parts = t.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                skipped++;   // 坏行跳过计数（现版语义：脏文件不中断，PM 预审 3）
                continue;
            }
            if (!TryParseCoords(parts, out var x, out var y, out var z))
            {
                skipped++;   // 坐标解析失败=坏行（跳行计数）
                continue;
            }
            xyz.Add(x); xyz.Add(y); xyz.Add(z);

            // 颜色分支（PM 裁定 ②）：坐标好的行保点——颜色字节非法（如 300）补 200 继续本行，
            // 不跳行不计 skipped（与现版 LoadXyz 保点语义逐字一致）
            if (parts.Length >= 6)
            {
                if (byte.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) &&
                    byte.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) &&
                    byte.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
                    lineColors.Add((true, r, g, b));
                else
                    lineColors.Add((true, 200, 200, 200));   // 坏色补 200（几何保全优先）
            }
            else
            {
                lineColors.Add(default);   // 本行无颜色（最后统一补白）
            }
        }

        int count = xyz.Count / 3;
        if (count == 0)
            throw new InvalidPointFileException($"文件不含有效点：{Path.GetFileName(path)}");

        bool sawColor = false;
        foreach (var p in lineColors)
        {
            if (p.Has) { sawColor = true; break; }
        }

        var schema = sawColor
            ? new PointSchema(
                new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
                new PointSlot(PointFrame.RgbSlot, PointSlotKind.ColorRgb, 3, typeof(byte)))
            : PointSchema.Xyz;

        var builder = FrameBuilder.Create(count, schema);
        builder.SetXyz(CollectionsMarshal.AsSpan(xyz));
        if (sawColor)
        {
            // 颜色缺失行补白（200,200,200）——现版 CloudPointIO 语义（PM 裁定：255 属用户可见变更须走裁决）
            var rgb = new byte[count * 3];
            for (int i = 0; i < count; i++)
            {
                var p = lineColors[i];
                rgb[i * 3] = p.Has ? p.R : (byte)200;
                rgb[i * 3 + 1] = p.Has ? p.G : (byte)200;
                rgb[i * 3 + 2] = p.Has ? p.B : (byte)200;
            }
            builder.SetSlot<byte>(PointFrame.RgbSlot, rgb);
        }
        return new XyzReadResult(builder.Build(), skipped);
    }

    private static readonly char[] Separators = { ' ', '\t', ',', ';' };

    /// <summary>解析单行：前 3 个 token 为坐标（有限浮点），6 个时后 3 个为颜色（0~255）。任一失败=false。</summary>
    private static bool TryParseCoords(string[] parts, out float x, out float y, out float z)
    {
        x = y = z = 0;
        return TryParseCoord(parts[0], out x) && TryParseCoord(parts[1], out y) && TryParseCoord(parts[2], out z);
    }

    private static bool TryParseCoord(string token, out float v)
    {
        return float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && float.IsFinite(v);
    }
}
