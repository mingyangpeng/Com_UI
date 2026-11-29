using System;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 删除实体命令（拦截点=现 PushRemoveUndo L942 语义）：按 Id 移除。
/// Do 时捕获 EntityView 引用与原位置；Undo=重新插回同一 EntityView 引用 + 原位置（§3.5，
/// 引用不重建 ⇒ 订阅/选中状态不丢）。重复 Do/Redo 幂等可用。
/// </summary>
public sealed class RemoveEntityCmd : ICommand
{
    private readonly string _id;
    private EntityView? _removed;   // Do 捕获：Undo 重插回同一引用
    private int _index;

    public RemoveEntityCmd(string entityId, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        _id = entityId;
        Description = description ?? $"删除实体 {_id}";
    }

    /// <inheritdoc/>
    public string Description { get; }

    /// <inheritdoc/>
    public DocumentChange Change { get; private set; }

    /// <inheritdoc/>
    public void Do(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int idx = doc.IndexOf(_id);
        if (idx < 0)
            throw new InvalidOperationException($"实体不存在：{_id}");
        _removed = doc.Entities[idx];
        _index = idx;
        doc.RemoveAt(idx);
        Change = new DocumentChange(ChangeKind.Removed, _id);
    }

    /// <inheritdoc/>
    public void Undo(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_removed is null)
            throw new InvalidOperationException("Undo 之前未执行 Do");
        doc.Insert(_index, _removed);   // 重新插回同一引用与原位置
        Change = new DocumentChange(ChangeKind.Added, _id);
    }
}
