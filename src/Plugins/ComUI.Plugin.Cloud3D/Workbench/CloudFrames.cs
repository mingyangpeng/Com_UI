using System;
using System.Collections.Generic;
using ComUI.Domain.IO;
using ComUI.Domain.Points;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 载荷 → 零拷贝帧工厂（D3c：帧构建自退役的镜像引擎迁出，保留为独立工厂）。
/// Wrap 共享调用方底层数组（Pts/Col/Normals），"源缓冲此后不再变更"由载荷不可变约定锁定（§3.0 构造契约；
/// 载荷不可变审计结论见 REFACTOR-LOG"关键审计结论"节——账本退役后约定随帧构造契约延续）。
/// schema 缓存（4 组合）：避免每次重建（PointSchema 构造做契约校验，缓存即免重复校验）。
/// </summary>
internal static class CloudFrames
{
    private static readonly PointSchema SchemaXyz = PointSchema.Xyz;
    private static readonly PointSchema SchemaXyzRgb = new(
        new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
        new PointSlot(PointFrame.RgbSlot, PointSlotKind.ColorRgb, 3, typeof(byte)));
    private static readonly PointSchema SchemaXyzNrm = new(
        new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
        new PointSlot(PointFrame.NormalSlot, PointSlotKind.Normal, 3, typeof(float)));
    private static readonly PointSchema SchemaXyzRgbNrm = new(
        new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
        new PointSlot(PointFrame.RgbSlot, PointSlotKind.ColorRgb, 3, typeof(byte)),
        new PointSlot(PointFrame.NormalSlot, PointSlotKind.Normal, 3, typeof(float)));

    /// <summary>
    /// 载荷 → 零拷贝帧（<see cref="FrameBuilder.Wrap"/>）：数组由载荷约定不可变锁定
    /// （"源缓冲此后不再变更"构造契约）。槽位按载荷存在性自适应：Rgb（长度≥3×count）/ Normal（同）。
    /// </summary>
    public static PointFrame BuildFrame(int count, float[] pts, byte[]? col, float[]? normals = null)
    {
        ArgumentNullException.ThrowIfNull(pts);
        bool hasRgb = col is not null && col.Length >= count * 3;
        bool hasNrm = normals is not null && normals.Length >= count * 3;
        var schema = (hasRgb, hasNrm) switch
        {
            (false, false) => SchemaXyz,
            (true, false) => SchemaXyzRgb,
            (false, true) => SchemaXyzNrm,
            (true, true) => SchemaXyzRgbNrm,
        };

        Dictionary<string, Array>? slots = null;
        if (hasRgb || hasNrm)
        {
            slots = new Dictionary<string, Array>(2, StringComparer.Ordinal);
            if (hasRgb) slots[PointFrame.RgbSlot] = col!;
            if (hasNrm) slots[PointFrame.NormalSlot] = normals!;
        }
        return FrameBuilder.Wrap(count, schema, pts, slots, Origin3.Zero);
    }
}
