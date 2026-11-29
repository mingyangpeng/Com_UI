using System;
using System.Collections.Generic;

namespace ComUI.Domain.Points;

/// <summary>槽位类别。快路径=帧上已知槽直读属性（热路径零字典开销）；慢路径=GetBuffer&lt;T&gt;(slot) 未知槽随加随用（蓝图 §3.1）。</summary>
public enum PointSlotKind
{
    /// <summary>坐标槽（3×float，恒有）。</summary>
    Xyz,

    /// <summary>颜色槽（3×byte，0~255）。</summary>
    ColorRgb,

    /// <summary>法线槽（3×float，SoA nx,ny,nz）。</summary>
    Normal,

    /// <summary>标量槽（1×float，如 intensity/confidence——只装外部带来的标量，几何派生量不入槽）。</summary>
    Scalar,
}

/// <summary>一个点属性槽位声明（SoA 槽位化：新属性零契约改动）。</summary>
/// <param name="Name">槽位名（约定："xyz"/"rgb"/"normal" 为快路径槽，其余为慢路径标量/自定义槽）。</param>
/// <param name="Kind">槽位类别。</param>
/// <param name="Components">每点分量数（xyz/rgb/normal=3、标量=1）。</param>
/// <param name="ElementType">分量元素类型（类别契约：Xyz/Normal/Scalar=float，ColorRgb=byte）。</param>
public sealed record PointSlot(string Name, PointSlotKind Kind, int Components, Type ElementType);

/// <summary>
/// 点帧的槽位清单（不可变）。声明帧携带哪些槽；合帧/适配的兼容判定用 <see cref="Has"/>。
/// </summary>
public sealed class PointSchema
{
    private readonly Dictionary<string, PointSlot> _byName;

    /// <summary>槽位声明（顺序即构造顺序；只读）。</summary>
    public IReadOnlyList<PointSlot> Slots { get; }

    /// <summary>最小 schema：仅 xyz 槽。</summary>
    public static PointSchema Xyz { get; } = new(
        new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)));

    /// <summary>构造 schema。槽名唯一；类别与元素类型契约不符（ColorRgb→byte，其余→float）抛 ArgumentException。</summary>
    public PointSchema(params PointSlot[] slots)
        : this((IEnumerable<PointSlot>)slots)
    {
    }

    /// <summary>构造 schema（多槽版本）。</summary>
    public PointSchema(IEnumerable<PointSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var list = new List<PointSlot>(slots);
        _byName = new Dictionary<string, PointSlot>(list.Count, StringComparer.Ordinal);
        foreach (var s in list)
        {
            if (string.IsNullOrWhiteSpace(s.Name))
                throw new ArgumentException("槽位名不能为空", nameof(slots));
            if (_byName.ContainsKey(s.Name))
                throw new ArgumentException($"槽位名重复：{s.Name}", nameof(slots));

            var expected = s.Kind switch
            {
                PointSlotKind.ColorRgb => typeof(byte),
                PointSlotKind.Xyz => typeof(float),
                PointSlotKind.Normal => typeof(float),
                PointSlotKind.Scalar => typeof(float),
                _ => throw new ArgumentException($"未知槽位类别：{s.Kind}", nameof(slots)),
            };
            if (s.ElementType != expected)
                throw new ArgumentException($"槽位 {s.Name}（{s.Kind}）元素类型须为 {expected.Name}，实为 {s.ElementType.Name}", nameof(slots));

            if (s.Components <= 0)
                throw new ArgumentException($"槽位 {s.Name} 分量数须为正，实为 {s.Components}", nameof(slots));

            _byName.Add(s.Name, s);
        }

        Slots = list.AsReadOnly();
    }

    /// <summary>帧是否声明该槽位（合帧/适配的兼容判定）。槽名精确匹配（区分大小写）。</summary>
    public bool Has(string slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        return _byName.ContainsKey(slot);
    }

    /// <summary>槽位声明查找（Domain 内部构造/校验用；未声明返回 null）。</summary>
    internal PointSlot? Find(string slot)
    {
        return _byName.TryGetValue(slot, out var s) ? s : null;
    }
}
