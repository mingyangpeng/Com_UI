using System;
using System.Collections.Generic;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 实体点选遮罩（可变）。null=全未选语义由 Document/EntityView 层处理（EntityView.Selection 为 null 即全未选）；
/// 本类只表示"有选集"的状态。<see cref="Version"/> 随变更递增，驱动面板/渲染刷新（替代手动调用）。
/// 线程约定：仅 UI 线程访问（蓝图 §5）。
/// </summary>
public sealed class SelectionMask
{
    private readonly HashSet<int> _indices = new();

    /// <summary>变更版本号：任何实际变更 +1（驱动面板/渲染刷新）。</summary>
    public int Version { get; private set; }

    /// <summary>选中点数。</summary>
    public int Count => _indices.Count;

    /// <summary>枚举选中索引（O(n)；顺序不承诺升序）。</summary>
    public IEnumerable<int> SelectedIndices() => _indices;

    /// <summary>索引是否被选中。</summary>
    public bool Contains(int index) => _indices.Contains(index);

    /// <summary>选中一个索引；实际新增返回 true 并递增 Version。</summary>
    public bool Add(int index) => Mutate(_indices.Add(index));

    /// <summary>取消选中一个索引；实际移除返回 true 并递增 Version。</summary>
    public bool Remove(int index) => Mutate(_indices.Remove(index));

    /// <summary>替换为给定选集（增量加/删不是原子的场合用）；整体变化才递增 Version。</summary>
    public void SetAll(IEnumerable<int> indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        var fresh = new HashSet<int>(indices);
        if (fresh.SetEquals(_indices)) return;
        _indices.Clear();
        foreach (var i in fresh) _indices.Add(i);
        Version++;
    }

    /// <summary>清空选集；有实际清空才递增 Version。</summary>
    public void Clear()
    {
        if (_indices.Count == 0) return;
        _indices.Clear();
        Version++;
    }

    private bool Mutate(bool changed)
    {
        if (changed) Version++;
        return changed;
    }
}
