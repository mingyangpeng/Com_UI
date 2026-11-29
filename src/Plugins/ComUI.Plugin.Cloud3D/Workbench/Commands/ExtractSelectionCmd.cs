using System;
using System.Collections.Generic;
using ComUI.Domain.IO;
using ComUI.Domain.Points;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 选区提取/剔除命令（蓝图 §3.5 派生命令，拦截点=现 CloudToolRunner.ExtractSelected 生产路径）：
/// 从源实体的帧+选区按抽稀步长采样，烘焙新帧（工具输出=不可逆，严格分离视图级变换）生成新实体。
/// <b>默认现行为=不入 Undo</b>（现 ExtractSelected 不压撤销栈）——经
/// <see cref="WorkbenchDocument.Apply(ICommand, bool)"/> 的 <c>recordHistory: false</c> 应用；
/// 禁止为撤销开放改语义（D3a 派工条款 3）。
/// Do 前置校验：源实体存在、步长 ≥1、输出非空（空输出抛 InvalidOperationException——调用方按
/// "选区内无可保留的点"语义静默跳过，对齐现行为 keep.Count==0 continue）。
/// </summary>
public sealed class ExtractSelectionCmd : ICommand
{
    private static readonly PointSchema SchemaXyz = PointSchema.Xyz;
    private static readonly PointSchema SchemaXyzRgb = new(
        new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
        new PointSlot(PointFrame.RgbSlot, PointSlotKind.ColorRgb, 3, typeof(byte)));

    private readonly string _sourceId;
    private readonly bool _keepInside;
    private readonly int _stride;
    private readonly int _pointLimit;
    private readonly string _newId;

    /// <param name="sourceId">源实体 Id（文档内须存在）。</param>
    /// <param name="keepInside">true=取选中点（提取），false=取未选中点（剔除框内=保留框外）。</param>
    /// <param name="stride">抽稀步长（与框选一致的 EffStride 采样语义）。</param>
    /// <param name="pointLimit">参与采样的点数上限（对齐现行为 c.Loaded 已上传前缀；负数=全帧）。</param>
    /// <param name="newEntityId">新实体 Id（调用方生成，文档内须唯一）。</param>
    public ExtractSelectionCmd(string sourceId, bool keepInside, int stride, int pointLimit, string newEntityId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newEntityId);
        _sourceId = sourceId;
        _keepInside = keepInside;
        _stride = stride;
        _pointLimit = pointLimit;
        _newId = newEntityId;
    }

    /// <inheritdoc/>
    public string Description => $"{(_keepInside ? "提取" : "剔除")}「{_sourceId}」→ {_newId}";

    /// <inheritdoc/>
    public DocumentChange Change { get; private set; }

    /// <summary>Do 成功后的输出点数（状态栏文案用；Do 前=0）。</summary>
    public int ExtractedCount { get; private set; }

    /// <inheritdoc/>
    public void Do(WorkbenchDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_stride < 1)
            throw new ArgumentException($"抽稀步长须 ≥1，实为 {_stride}", nameof(_stride));
        var src = doc.Find(_sourceId) ?? throw new InvalidOperationException($"源实体不存在：{_sourceId}");
        if (doc.ContainsId(_newId))
            throw new InvalidOperationException($"实体 Id 已存在：{_newId}");

        // 保留点集：步长采样 + 选区判定（mask=null=全未选 → keepInside 恒空 / keepOutside 全留——与现版 c.Sel[i]==255 语义一致）
        var frame = src.Frame;
        var mask = src.Selection;
        int limit = _pointLimit < 0 ? frame.Count : Math.Min(_pointLimit, frame.Count);
        var keep = new List<int>();
        for (int i = 0; i < limit; i += _stride)
            if ((mask?.Contains(i) ?? false) == _keepInside) keep.Add(i);
        if (keep.Count == 0)
            throw new InvalidOperationException($"源实体 {_sourceId} 的选区内无可保留点（提取/剔除空输出）");

        // 烘焙新帧（Wrap：数组为本命令新分配，帧冻结后不再变更——构造契约 §3.0）
        var pts = new float[keep.Count * 3];
        byte[]? col = null;
        var srcCol = frame.ColorRgb;
        bool hasRgb = srcCol is not null && srcCol.Length >= frame.Count * 3;
        if (hasRgb) col = new byte[keep.Count * 3];
        for (int k = 0; k < keep.Count; k++)
        {
            int s = keep[k];
            pts[k * 3] = frame.Xyz[s * 3];
            pts[k * 3 + 1] = frame.Xyz[s * 3 + 1];
            pts[k * 3 + 2] = frame.Xyz[s * 3 + 2];
            if (hasRgb)
            {
                col![k * 3] = srcCol![s * 3];
                col[k * 3 + 1] = srcCol[s * 3 + 1];
                col[k * 3 + 2] = srcCol[s * 3 + 2];
            }
        }

        Dictionary<string, Array>? slots = null;
        if (hasRgb) slots = new Dictionary<string, Array>(1, StringComparer.Ordinal) { [PointFrame.RgbSlot] = col! };
        var baked = FrameBuilder.Wrap(keep.Count, hasRgb ? SchemaXyzRgb : SchemaXyz, pts, slots, Origin3.Zero);

        // 渲染即所见：样式与变换随源复制（对齐现行为 Xform/ColorMode/PointSize/SingleColor 四项；锁定/可见不随）
        var ev = new EntityView(_newId, baked, "工具") { Transform = src.Transform };
        ev.Style.ColorMode = src.Style.ColorMode;
        ev.Style.PointSize = src.Style.PointSize;
        ev.Style.SingleColor = src.Style.SingleColor;
        doc.Insert(doc.Entities.Count, ev);
        ExtractedCount = keep.Count;
        Change = new DocumentChange(ChangeKind.Added, _newId);
    }

    /// <summary>派生命令不入历史（默认现行为），Undo 不可达——防御性拒绝。</summary>
    public void Undo(WorkbenchDocument doc)
        => throw new InvalidOperationException("ExtractSelectionCmd 不入命令历史（默认现行为），Undo 不可达");
}
