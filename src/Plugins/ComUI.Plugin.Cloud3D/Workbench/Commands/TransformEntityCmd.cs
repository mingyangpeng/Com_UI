using System;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 变换实体命令（拦截点=现 Transform 快照 L2434-2438 语义）：视图级 4×4 矩阵替换（可逆）。
/// Do 时快照 before 矩阵（防御性拷贝）；Undo=恢复 before 矩阵（§3.5）。工具输出走烘焙新帧，
/// 不走本命令——严格分离。
/// </summary>
public sealed class TransformEntityCmd : ICommand
{
    private readonly string _id;
    private readonly double[] _after;
    private double[]? _before;   // Do 快照

    /// <param name="entityId">目标实体 Id。</param>
    /// <param name="afterMatrix">目标行主序 4×4 矩阵（16 元素；内部拷贝，调用方可复用数组）。</param>
    /// <param name="description">状态栏文案（null=默认）。</param>
    public TransformEntityCmd(string entityId, double[] afterMatrix, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(afterMatrix);
        if (afterMatrix.Length != EntityView.TransformLength)
            throw new ArgumentException(
                $"变换矩阵须为 {EntityView.TransformLength} 元素（行主序 4×4），实为 {afterMatrix.Length}", nameof(afterMatrix));
        _id = entityId;
        _after = (double[])afterMatrix.Clone();
        Description = description ?? $"变换实体 {_id}";
    }

    /// <inheritdoc/>
    public string Description { get; }

    /// <inheritdoc/>
    public DocumentChange Change { get; private set; }

    /// <inheritdoc/>
    public void Do(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var e = doc.Find(_id) ?? throw new InvalidOperationException($"实体不存在：{_id}");
        _before = (double[])e.Transform.Clone();   // before 快照（对应现 L2434-2438）
        e.Transform = _after;
        Change = new DocumentChange(ChangeKind.Transformed, _id);
    }

    /// <inheritdoc/>
    public void Undo(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_before is null)
            throw new InvalidOperationException("Undo 之前未执行 Do");
        var e = doc.Find(_id) ?? throw new InvalidOperationException($"实体不存在：{_id}");
        e.Transform = _before;   // 恢复 before 矩阵
        Change = new DocumentChange(ChangeKind.Transformed, _id);
    }
}
