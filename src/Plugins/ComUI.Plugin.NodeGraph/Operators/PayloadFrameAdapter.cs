using System;
using System.Collections.Generic;
using ComUI.Domain.IO;
using ComUI.Domain.Points;
using ComUI.Sdk;

namespace ComUI.Plugin.NodeGraph;

/// <summary>
/// CloudPayload ↔ PointFrame 双向适配器（PM 并行备料项：加法性零行为变化）。
/// 桥接总线载荷契约（Sdk·<see cref="CloudPayload"/>，PCL 模式 SoA 展开）与 Domain 点云模型
/// （<see cref="PointFrame"/>，槽位化不可变帧）——「算子输出经适配器产出 PointFrame，
/// NodeGraph 与工具台共用同一模型」（TOPLEVEL-REDESIGN 阶段 3 / ARCHITECTURE-v2 §4）。
///
/// <b>本批无生产调用方（备料）——D3 后期接线：算子输出帧化</b>（算子结果发布总线前经 <see cref="ToFrame"/>
/// 产出帧；反向 <see cref="ToPayload"/> 供 D2 后期 Cloud3D 消费帧的备用路径）。
///
/// 零拷贝（构造契约 §3.0）：两向映射都直传底层数组引用——ToFrame 经 <see cref="FrameBuilder.Wrap"/>
/// 「源缓冲此后不再变更」契约锁定调用方不得改写 payload 数组；ToPayload 侧 PointFrame 不可变（§3.6），
/// 共享安全。Identity 字段（CloudPayload.Id/Source）不参与映射——PointFrame 无身份字段，
/// 实体 Id 由调用方在发布/挂账本时附加（Roundtrip 后 Id/Source 为 null 是契约行为）。
///
/// 边界策略（一致性裁定，两向统一——失败必以类型化异常表达，不返回 null 避免判空分叉）：
/// 参数 null → <see cref="ArgumentNullException"/>；契约长度不符（Points/ColorsRgb 长度 ≠ Count×3）→
/// <see cref="ArgumentException"/>（CloudPayload 契约即精确长度，不裁剪不宽容，保零拷贝语义）；
/// Count=0 → 合法空帧/空载荷（Domain 约定：空帧合法，算法须显式处理 Count=0）。
/// </summary>
public static class PayloadFrameAdapter
{
    // schema 缓存（2 组合，同 CloudMirror 做法）：PointSchema 构造做契约校验，缓存即免重复校验
    private static readonly PointSchema SchemaXyz = PointSchema.Xyz;
    private static readonly PointSchema SchemaXyzRgb = new(
        new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
        new PointSlot(PointFrame.RgbSlot, PointSlotKind.ColorRgb, 3, typeof(byte)));

    /// <summary>
    /// 载荷 → 帧（零拷贝 <see cref="FrameBuilder.Wrap"/>）：Points→xyz 槽、ColorsRgb→rgb 槽。
    /// schema 按 payload 特征构建：有 ColorsRgb → Xyz+ColorRgb；无（null）→ Xyz-only。
    /// Origin 取 <see cref="Origin3.Zero"/>（CloudPayload 为纯局部坐标载荷，无地理锚点语义）。
    /// 边界：payload null → ArgumentNullException；Points 长度 ≠ 3×Count → ArgumentException；
    /// ColorsRgb 非 null 且长度 ≠ 3×Count → ArgumentException；Count=0 → 合法空帧（Xyz-only，空盒）。
    /// </summary>
    public static PointFrame ToFrame(CloudPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        int count = payload.Count;
        if (payload.Points.Length != count * 3)
            throw new ArgumentException(
                $"载荷 Points 长度 {payload.Points.Length} 与 3×Count={count * 3} 不符（契约违约）", nameof(payload));
        var rgb = payload.ColorsRgb;
        if (rgb is not null && rgb.Length != count * 3)
            throw new ArgumentException(
                $"载荷 ColorsRgb 长度 {rgb.Length} 与 3×Count={count * 3} 不符（契约违约）", nameof(payload));

        Dictionary<string, Array>? slots = null;
        var schema = SchemaXyz;
        if (rgb is not null)
        {
            schema = SchemaXyzRgb;
            slots = new Dictionary<string, Array>(1, StringComparer.Ordinal) { [PointFrame.RgbSlot] = rgb };
        }
        return FrameBuilder.Wrap(count, schema, payload.Points, slots, Origin3.Zero);
    }

    /// <summary>
    /// 帧 → 载荷（反向备用路径，D2 后期 Cloud3D 消费帧时用）：Xyz→Points、ColorRgb→ColorsRgb，
    /// 零拷贝直传（帧不可变 ⇒ 共享安全）。Count=0 → 空载荷（Points 为帧空数组、无色帧 ColorsRgb=null，
    /// 与载荷「可选」契约一致）；frame null → ArgumentNullException。
    /// </summary>
    public static CloudPayload ToPayload(PointFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new CloudPayload
        {
            Points = frame.Xyz,
            ColorsRgb = frame.ColorRgb,   // schema 未声明 rgb 槽时为 null（载荷契约：ColorsRgb 可选）
            Count = frame.Count,
        };
    }
}
