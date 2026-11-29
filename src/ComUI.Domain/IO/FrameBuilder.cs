using System;
using System.Collections.Generic;
using ComUI.Domain.Points;
using OpenTK.Mathematics;

namespace ComUI.Domain.IO;

/// <summary>
/// 帧构造器：拷贝路径（Create/SetXxx/Build）与零拷贝路径（Wrap）。只有它能造出 <see cref="PointFrame"/>
/// （帧构造内部化）。Build 校验（Xyz 已设 + 全部 schema 槽位已设且等长）→ 算 Bounds → 冻结成帧。
/// </summary>
public sealed class FrameBuilder
{
    private readonly int _count;
    private readonly PointSchema _schema;
    private readonly Dictionary<string, Array> _buffers = new(StringComparer.Ordinal);
    private float[]? _xyz;

    private FrameBuilder(int count, PointSchema schema)
    {
        _count = count;
        _schema = schema;
    }

    /// <summary>创建构造器（拷贝路径）。count ≥ 0；空帧（count=0）合法。</summary>
    public static FrameBuilder Create(int count, PointSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), "点数不能为负");
        return new FrameBuilder(count, schema);
    }

    /// <summary>设置坐标槽（float[3·count]；拷贝进构造缓冲）。长度不符抛 ArgumentException；可重复设置（后设覆盖）。</summary>
    public void SetXyz(ReadOnlySpan<float> xyz)
    {
        if (xyz.Length != _count * 3)
            throw new ArgumentException($"xyz 长度 {xyz.Length} 与 3×{_count}={_count * 3} 不符", nameof(xyz));
        var buf = new float[xyz.Length];
        xyz.CopyTo(buf);
        _xyz = buf;
        _buffers[PointFrame.XyzSlot] = buf;
    }

    /// <summary>
    /// 设置槽位数据（拷贝进构造缓冲）。校验：槽位须在 schema 中声明；元素类型须与声明一致；
    /// 长度须等于 Components×count。违反抛 ArgumentException。
    /// </summary>
    public void SetSlot<T>(string name, ReadOnlySpan<T> values)
    {
        ArgumentNullException.ThrowIfNull(name);
        var slot = _schema.Find(name)
            ?? throw new ArgumentException($"槽位 {name} 未在 schema 中声明", nameof(name));
        if (typeof(T) != slot.ElementType)
            throw new ArgumentException($"槽位 {name} 元素类型须为 {slot.ElementType.Name}，实为 {typeof(T).Name}", nameof(name));
        int expected = slot.Components * _count;
        if (values.Length != expected)
            throw new ArgumentException($"槽位 {name} 长度 {values.Length} 与 Components×count={expected} 不符", nameof(name));

        var buf = new T[values.Length];
        values.CopyTo(buf);
        _buffers[name] = buf;
    }

    /// <summary>
    /// 构建帧：校验 Xyz 已设、schema 全部槽位已设且等长 → 计算 Bounds → 冻结。
    /// Xyz 未设或 schema 槽位缺失抛 InvalidOperationException。
    /// </summary>
    public PointFrame Build()
    {
        if (_xyz is null)
            throw new InvalidOperationException("Build 失败：Xyz 未设置（须先 SetXyz）");

        foreach (var slot in _schema.Slots)
        {
            if (!_buffers.TryGetValue(slot.Name, out var buf) || buf is null)
                throw new InvalidOperationException($"Build 失败：schema 声明的槽位 {slot.Name} 未设置");
            if (buf.Length != slot.Components * _count)
                throw new InvalidOperationException(
                    $"Build 失败：槽位 {slot.Name} 长度 {buf.Length} 与 Components×count={slot.Components * _count} 不符");
        }

        var bounds = ComputeBounds(_xyz, _count);
        var buffers = new Dictionary<string, Array>(_buffers, StringComparer.Ordinal);
        return new PointFrame(_count, _schema, Origin3.Zero, _xyz, buffers, bounds);
    }

    /// <summary>
    /// 零拷贝包装（构造契约，§3.0）：不复制缓冲，直接引用调用方数组——「源缓冲此后不再变更」由调用方
    /// 契约锁定（§3.6 不变式 1）。校验：xyz 长度=3×count；slots 中已声明的槽元素类型/长度匹配
    /// （违反抛 ArgumentException）；schema 未声明的槽拒绝。可选槽缺失合法（合帧取交集语义，§3.7）。
    /// </summary>
    public static PointFrame Wrap(int count, PointSchema schema, float[] xyz,
        IReadOnlyDictionary<string, Array>? slots, Points.Origin3 origin)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(xyz);
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), "点数不能为负");
        if (xyz.Length != count * 3)
            throw new ArgumentException($"xyz 长度 {xyz.Length} 与 3×{count}={count * 3} 不符", nameof(xyz));

        var buffers = new Dictionary<string, Array>(StringComparer.Ordinal)
        {
            [PointFrame.XyzSlot] = xyz,
        };

        if (slots is not null)
        {
            foreach (var kv in slots)
            {
                var slot = schema.Find(kv.Key)
                    ?? throw new ArgumentException($"slots 含 schema 未声明的槽位 {kv.Key}", nameof(slots));
                var arr = kv.Value ?? throw new ArgumentException($"槽位 {kv.Key} 数组为 null", nameof(slots));
                if (arr.GetType().GetElementType() != slot.ElementType)
                    throw new ArgumentException(
                        $"槽位 {kv.Key} 元素类型须为 {slot.ElementType.Name}，实为 {arr.GetType().GetElementType()?.Name}",
                        nameof(slots));
                if (arr.Length != slot.Components * count)
                    throw new ArgumentException(
                        $"槽位 {kv.Key} 长度 {arr.Length} 与 Components×count={slot.Components * count} 不符", nameof(slots));
                buffers[kv.Key] = arr;
            }
        }

        var bounds = ComputeBounds(xyz, count);
        return new PointFrame(count, schema, origin, xyz, buffers, bounds);
    }

    /// <summary>逐点 Union 计算包围盒（float 精度；空帧=空盒）。</summary>
    private static Bounds3 ComputeBounds(float[] xyz, int count)
    {
        var b = Bounds3.Empty;
        for (int i = 0; i < count; i++)
            b.Union(new Vector3(xyz[i * 3], xyz[i * 3 + 1], xyz[i * 3 + 2]));
        return b;
    }
}
