using System;
using ComUI.Domain.Points;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 工作台实体视图（文档内节点）：帧引用 + 视图级状态。Id 文档内唯一（Do 前置校验保证）。
/// 工具输出=烘焙进新帧（不可逆）；视图级变换=可逆——严格分离（蓝图 §3.4）。
/// </summary>
public sealed class EntityView
{
    public const int TransformLength = 16;   // 行主序 4×4（末列平移），对齐现实体 Xform 契约

    private double[] _transform;

    /// <summary>文档内唯一 Id。</summary>
    public string Id { get; }

    /// <summary>当前帧（引用）。换帧=一次引用赋值（经命令或内部 mutator + Document.Notify，保证 Changed 通知）。</summary>
    public PointFrame Frame { get; internal set; }

    /// <summary>视图级 4×4 变换（行主序 16 元素，末列平移；可逆）。写入做防御性拷贝。</summary>
    public double[] Transform
    {
        get => _transform;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length != TransformLength)
                throw new ArgumentException($"变换矩阵须为 {TransformLength} 元素（行主序 4×4），实为 {value.Length}", nameof(value));
            _transform = (double[])value.Clone();
        }
    }

    /// <summary>显示风格。</summary>
    public DisplayStyle Style { get; set; }

    /// <summary>选中遮罩；null=全未选（语义由 Document 层处理）。换帧清空（显式设置除外）；变换/样式保留。</summary>
    public SelectionMask? Selection { get; internal set; }

    /// <summary>来源描述（如"导入"、算子名；未知为空串）。</summary>
    public string Source { get; }

    public EntityView(string id, PointFrame frame, string? source = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(frame);
        Id = id;
        Frame = frame;
        Style = new DisplayStyle();
        _transform = Identity();
        Selection = null;
        Source = source ?? "";
    }

    /// <summary>单位变换（行主序 4×4）。</summary>
    public static double[] Identity() => new double[]
    {
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    };

    /// <summary>换帧（内部 mutator，命令/SetCloud 重发路径调用）：引用赋值 + 选集清空（§3.4：换帧清空，显式设置除外）。</summary>
    internal void ReplaceFrame(PointFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Frame = frame;
        Selection = null;
    }
}
