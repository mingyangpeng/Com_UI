using System;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 添加实体命令（拦截点=现 PushAddUndo L2366 语义）：末尾插入实体。
/// Do 前置校验 Id 唯一（重复抛 InvalidOperationException，文档/历史不变）；Undo=按 Id 移除（§3.5）。
/// </summary>
public sealed class AddEntityCmd : ICommand
{
    private readonly EntityView _entity;

    public AddEntityCmd(EntityView entity, string? description = null)
    {
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
        Description = description ?? $"添加实体 {_entity.Id}";
    }

    /// <inheritdoc/>
    public string Description { get; }

    /// <inheritdoc/>
    public DocumentChange Change { get; private set; }

    /// <inheritdoc/>
    public void Do(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.ContainsId(_entity.Id))
            throw new InvalidOperationException($"实体 Id 已存在：{_entity.Id}");
        doc.Insert(doc.Entities.Count, _entity);
        Change = new DocumentChange(ChangeKind.Added, _entity.Id);
    }

    /// <inheritdoc/>
    public void Undo(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        doc.RemoveById(_entity.Id);   // 按 Id 移除（§3.5；找不到=不变式被破坏，抛类型化异常）
        Change = new DocumentChange(ChangeKind.Removed, _entity.Id);   // 逆向变更（Undo 后 Changed 载荷）
    }
}
