using System;
using System.Collections.Generic;
using System.Linq;
using ComUI.Domain.IO;
using ComUI.Domain.Points;
using ComUI.Plugin.Cloud3D;
using ComUI.Plugin.Cloud3D.Workbench;
using ComUI.Sdk;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// B4 行为测试（fake 可单测，G3）：CloudToolRunner 构造吃 ICloudWorkbenchView（ICloudWorkbench 过渡面），
/// 无实体时全部工具守卫文案与 Cloud3DView 时代逐字一致（17 工具守卫 grep 的行为侧锁定）；
/// ExtractSelected 走 ExtractSelectionCmd→Changed→ClearSelection 全链。
/// D3c 单账本化：实体=文档 EntityView（fake 直接登记进 WorkbenchDocument，选区=SelectionMask）。
/// </summary>
public class CloudToolRunnerTests
{
    private static EntityView MakeEntity(string id, int count)
    {
        var b = FrameBuilder.Create(count, PointSchema.Xyz);
        b.SetXyz(new float[count * 3]);
        return new EntityView(id, b.Build());
    }

    // ==================== 守卫文案逐字锁定（无实体路径） ====================

    [Fact]
    public void Guards_NoWorkingEntity_ExactMessages()
    {
        var wb = new FakeWorkbench();
        var r = new CloudToolRunner(wb);

        r.RandomSampleTool();
        r.OutlierTool();
        r.VoxelSampleTool();
        r.RansacTool();
        r.ExportTool();
        Assert.Equal(5, wb.Status.Count(s => s == "此工具需要先有加载完成的点云实体"));

        r.TransformTool();
        Assert.Equal("变换工具需要先有加载完成的点云实体", wb.Status[^1]);
        r.NormalsTool();
        Assert.Equal("法线估计需要先有加载完成的点云实体", wb.Status[^1]);
        r.HeightMapTool();
        Assert.Equal("高度图需要先有加载完成的点云实体", wb.Status[^1]);
        r.BoxCropTool();
        Assert.Equal("盒裁剪需要先有加载完成的点云实体", wb.Status[^1]);
        r.RunToolOp(new CloudToolOps.ToolOp { Id = "t", Name = "剖面量测", DllPath = "", Entry = "" });
        Assert.Equal("「剖面量测」需要先有加载完成的点云实体", wb.Status[^1]);
        Assert.Equal(0, wb.DrawCalls);   // 守卫路径不重绘
    }

    [Fact]
    public void Guards_EmptyEntities_ExtractMergeMatch()
    {
        var wb = new FakeWorkbench();
        var r = new CloudToolRunner(wb);

        r.ExtractSelected(keepInside: true);
        Assert.Equal("提取/剔除需要先框选：Ctrl+左键拖拽框选后重试", wb.Status[^1]);
        r.MergeTool();
        Assert.Equal("合并需要至少两个可见的已加载实体（隐藏不需要的实体即可参与选择）", wb.Status[^1]);
        r.MatchCentersTool();
        Assert.Equal("质心对齐需要两个可见的已加载实体（基准/被移动）", wb.Status[^1]);
    }

    // ==================== ExtractSelected 命令生产路径（D3a：ExtractSelectionCmd 派生命令，不入 Undo） ====================

    [Fact]
    public void ExtractSelected_WithSelection_AppliesDerivedCommand_NoHistory()
    {
        var wb = new FakeWorkbench();
        var src = wb.AddEntity("A", 2, new float[] { 1, 0, 0, 2, 0, 0 }, new byte[] { 255, 0, 0, 0, 255, 0 });
        src.Transform = new double[] { 2, 0, 0, 5, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };   // 渲染即所见：子集沿用源变换
        src.Selection = new SelectionMask();
        src.Selection.Add(0);
        var r = new CloudToolRunner(wb);

        r.ExtractSelected(keepInside: true);

        // 派生命令 Do：文档实体=烘焙新帧（拷贝选中点）+ 源样式/变换复制
        var ev = Assert.Single(wb.Document.Entities, e => e.Id.Contains("提取"));
        Assert.Equal(1, ev.Frame.Count);
        Assert.Equal(new float[] { 1, 0, 0 }, ev.Frame.Xyz);
        Assert.Equal(new byte[] { 255, 0, 0 }, ev.Frame.ColorRgb);
        Assert.Equal("工具", ev.Source);
        Assert.Equal(5, ev.Transform[3]);            // 源变换随复制
        Assert.Equal(1, ev.Style.ColorMode);         // 源默认 ColorMode 随复制（提取的 Col 在——样式复制对齐现行为）
        // 默认现行为：不入命令历史（recordHistory:false）
        Assert.Equal(0, wb.Document.UndoDepth);
        // 单账本：除新产出外仅源实体（无第二账本跟随步骤）
        Assert.Equal(2, wb.Document.Entities.Count);
        // 桥零调用（渲染刷新由 View 统一刷新体负责，Runner 摘除直调——双写去重）
        Assert.Empty(wb.Transforms);
        Assert.Empty(wb.Styles);
        Assert.Equal(1, wb.ClearSelectionCalls);
        Assert.Equal(1, wb.DrawCalls);
        Assert.Contains("提取框内完成：", wb.Status[^1]);
    }

    [Fact]
    public void ExtractSelected_KeepOutside_UsesUnselectedPoints()
    {
        var wb = new FakeWorkbench();
        var src = wb.AddEntity("A", 2, new float[] { 1, 0, 0, 2, 0, 0 });
        src.Selection = new SelectionMask();
        src.Selection.Add(0);
        var r = new CloudToolRunner(wb);

        r.ExtractSelected(keepInside: false);

        var ev = Assert.Single(wb.Document.Entities, e => e.Id.Contains("剔除"));
        Assert.Equal(new float[] { 2, 0, 0 }, ev.Frame.Xyz);   // 框外点（剔除框内=保留框外）
        Assert.Null(ev.Frame.ColorRgb);                        // 源无颜色 → 输出无颜色
        Assert.Contains("剔除框内完成：", wb.Status[^1]);
    }

    [Fact]
    public void ExtractSelected_StrideSampling_AndEmptyOutputSkipped()
    {
        var wb = new FakeWorkbench();
        var src = wb.AddEntity("A", 4, new float[] { 1, 0, 0, 2, 0, 0, 3, 0, 0, 4, 0, 0 });
        src.Selection = new SelectionMask();
        src.Selection.Add(0);
        wb.StrideValue = 2;   // EffStride 采样：索引 0、2 参与判定
        var r = new CloudToolRunner(wb);

        r.ExtractSelected(keepInside: true);
        var ev = Assert.Single(wb.Document.Entities, e => e.Id.Contains("提取"));
        Assert.Equal(new float[] { 1, 0, 0 }, ev.Frame.Xyz);   // 步长采样命中选中点 0

        // 空输出：步长采样跳过选中点 → 状态栏"选区内无可保留的点"（对齐现行为 keep.Count==0 continue）
        var src2 = wb.AddEntity("B", 4, new float[] { 1, 0, 0, 2, 0, 0, 3, 0, 0, 4, 0, 0 });
        src2.Selection = new SelectionMask();
        src2.Selection.Add(1);   // 选中索引 1——步长 2 采样 0、2，不命中
        r.ExtractSelected(keepInside: true);
        Assert.Contains("选区内无可保留的点", wb.Status[^1]);
        Assert.Single(wb.Document.Entities, e => e.Id.Contains("提取"));   // 空输出不产生第二实体
    }

    // ==================== Transform 命令生产路径（D3a：TransformEntityCmd 入历史） ====================

    [Fact]
    public void ApplyTransformResult_AppliesCommandToDocument_WithHistory()
    {
        var wb = new FakeWorkbench();
        wb.AddEntity("A", 2);
        wb.Working = wb.Document.Find("A");
        var r = new CloudToolRunner(wb);

        r.ApplyTransformResult(wb.Working!, new ToolParamResult
        {
            Values = new List<object?> { 5, 0, 0, 0, 0, 0, 1, 1, 1, false, false, false, false },   // 平移 X=5
        });

        // 命令 Do：文档实体已变换（行主序布局：平移=[3]/[7]/[11]）
        var e = wb.Document.Find("A");
        Assert.NotNull(e);
        Assert.Equal(5, e!.Transform[3]);
        Assert.Equal(1, wb.Document.UndoDepth);
        Assert.Contains("变换已应用：A", wb.Status[^1]);

        // Undo=恢复 before 矩阵（命令自捕获；渲染跟随=View OnDocumentChanged 职责）
        wb.Document.Undo();
        Assert.Equal(0, wb.Document.Find("A")!.Transform[3]);
        Assert.Equal("变换「A」", wb.Document.LastReverted!.Description);   // 状态栏文案源（View PerformUndo 消费）
        Assert.Equal(1, wb.DrawCalls);   // RequestDraw ×1（守卫路径不重绘的阴性对照见 Guards）
    }

    [Fact]
    public void ApplyTransformResult_AllDefaults_NoCommandApplied()
    {
        var wb = new FakeWorkbench();
        var src = wb.AddEntity("A", 2);
        var r = new CloudToolRunner(wb);

        r.ApplyTransformResult(src, new ToolParamResult
        {
            Values = new List<object?> { 0, 0, 0, 0, 0, 0, 1, 1, 1, false, false, false, false },   // 全默认
        });

        Assert.Equal("变换未改动（全默认值）", wb.Status[^1]);
        Assert.Equal(0, wb.Document.UndoDepth);   // 未入历史
        Assert.Equal(0, wb.DrawCalls);            // 未重绘
    }

    // ==================== AddToolEntity 命令生产路径（D3a：AddEntityCmd 入历史=原快照压栈语义） ====================

    [Fact]
    public void AddToolEntity_RegistersAddCommandWithHistory_AndCarriesSourceStyle()
    {
        var wb = new FakeWorkbench();
        var styleFrom = wb.AddEntity("src", 2);
        styleFrom.Style.ColorMode = 0;
        styleFrom.Style.PointSize = 5f;
        styleFrom.Style.SingleColor = new OpenTK.Mathematics.Vector3(1, 0, 0);
        styleFrom.Transform = new double[] { 1, 0, 0, 7, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };   // 行主序布局：平移 X=[3]
        var payload = new CloudPayload { Count = 2, Points = new float[] { 1, 0, 0, 2, 0, 0 }, ColorsRgb = null, Source = null };
        var r = new CloudToolRunner(wb);

        r.AddToolEntity("out", payload, styleFrom);

        // 命令 Do：文档实体=零拷贝载荷帧 + 源样式/变换复制
        var e = wb.Document.Find("out");
        Assert.NotNull(e);
        Assert.Equal(2, e!.Frame.Count);
        Assert.Equal("工具", e.Source);              // payload.Source null → "工具"（现行为）
        Assert.Equal(0, e.Style.ColorMode);
        Assert.Equal(5f, e.Style.PointSize);
        Assert.Equal(new OpenTK.Mathematics.Vector3(1, 0, 0), e.Style.SingleColor);
        Assert.Equal(7, e.Transform[3]);   // 源变换随复制（行主序布局）
        Assert.Equal(1, wb.Document.UndoDepth);      // =原快照压栈语义（Ctrl+Z 删除该实体）

        // Undo=按 Id 移除（§3.5；渲染跟随=View OnDocumentChanged 职责）
        wb.Document.Undo();
        Assert.Null(wb.Document.Find("out"));
        Assert.Equal(0, wb.Document.UndoDepth);
        wb.Document.Redo();
        Assert.NotNull(wb.Document.Find("out"));     // 重做=同一引用回归
    }

    [Fact]
    public void AddToolEntity_InvalidPayload_NothingRegistered()
    {
        var wb = new FakeWorkbench();
        var r = new CloudToolRunner(wb);
        r.AddToolEntity("out", new CloudPayload { Count = 0, Points = Array.Empty<float>() }, null);
        r.AddToolEntity("out2", new CloudPayload { Count = 2, Points = new float[3] }, null);   // 长度不足
        Assert.Empty(wb.Document.Entities);
        Assert.Equal(0, wb.Document.UndoDepth);
    }

    // ==================== WorkingEntity 映射（D2a 出口条件·D3c 单账本直返） ====================

    [Fact]
    public void WorkingEntity_DocumentEntity_NullPositionSafe()
    {
        var wb = new FakeWorkbench();
        var src = wb.AddEntity("A", 2);

        Assert.Null(wb.WorkingEntity);      // null 位：无工作实体
        wb.Working = src;
        var we = wb.WorkingEntity;
        Assert.NotNull(we);
        Assert.Same(wb.Document.Find("A"), we);   // 工作实体=文档实体（单一账本）
        wb.Working = null;
        Assert.Null(wb.WorkingEntity);
    }

    // ==================== 生命周期 ====================

    [Fact]
    public void Construct_NullWorkbench_Throws()
        => Assert.Throws<ArgumentNullException>(() => new CloudToolRunner(null!));

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var r = new CloudToolRunner(new FakeWorkbench());
        r.Dispose();
        r.Dispose();   // 幂等
    }
}

/// <summary>
/// 工作台 fake（共享给 ICloudWorkbenchContractTests）：记录状态栏/重绘/桥操作；
/// 不触 GlCloudRenderer/Avalonia 顶层。实体=文档 EntityView（D3c 单账本：AddEntity 即登记进
/// WorkbenchDocument——recordHistory:false，测试内 Uut 的 UndoDepth 断言不受装配污染）；
/// WorkingEntity=Working 直映射（同构组合根 PickWorkingEntity，D2a 出口条件）。
/// </summary>
internal sealed class FakeWorkbench : ICloudWorkbenchView, IRenderBridge
{
    public List<string> Status { get; } = new();
    public int DrawCalls;
    public int ClearSelectionCalls;
    public List<(string Id, double[] M)> Transforms { get; } = new();
    public List<(string Id, DisplayStyle Style)> Styles { get; } = new();
    public List<(int Count, float[] Points, byte[]? Col, string? Source, string Id, bool KeepCamera)> SetClouds { get; } = new();
    public EntityView? Working { get; set; }
    public int StrideValue = 1;

    public WorkbenchDocument Document { get; } = new();

    /// <summary>实体登记（D3c 单账本：直入文档；帧=给定 xyz（可空=零值帧）；recordHistory:false
    /// 不污染 Uut 的 UndoDepth 断言）。返回登记实体（测试续写选区/样式/变换）。</summary>
    public EntityView AddEntity(string id, int count, float[]? xyz = null, byte[]? col = null)
    {
        var schema = col is not null && col.Length >= count * 3
            ? new PointSchema(
                new PointSlot(PointFrame.XyzSlot, PointSlotKind.Xyz, 3, typeof(float)),
                new PointSlot(PointFrame.RgbSlot, PointSlotKind.ColorRgb, 3, typeof(byte)))
            : PointSchema.Xyz;
        var xyzArr = xyz ?? new float[count * 3];
        var slots = col is not null && col.Length >= count * 3
            ? new Dictionary<string, Array> { [PointFrame.RgbSlot] = col }
            : null;
        var frame = FrameBuilder.Wrap(count, schema, xyzArr, slots, Origin3.Zero);
        var e = new EntityView(id, frame, "测试");
        Document.Apply(new AddEntityCmd(e), recordHistory: false);
        return e;
    }

    public IRenderBridge Render => this;
    public void SetStatus(string message) => Status.Add(message);
    public void RequestDraw() => DrawCalls++;
    public EntityView? WorkingEntity => Working;
    public event Action? WorkbenchRefresh { add { } remove { } }

    public void SetCloud(int count, float[] points, byte[]? colorsRgb, string? source, string? id, bool keepCamera)
    {
        AddEntity(id ?? "未命名", count, points, colorsRgb);
        SetClouds.Add((count, points, colorsRgb, source, id ?? "未命名", keepCamera));
    }
    public int EffStride => StrideValue;
    public void ClearSelection()
    {
        ClearSelectionCalls++;
        foreach (var e in Document.Entities)
            e.Selection = null;   // fake 无渲染跟随（生产=Notify(SelectionChanged) 事件链）
    }

    /// <summary>实体已揭示点数：fake 视为全量加载（Frame.Count——测试装配语义，对应生产全量揭示态）。</summary>
    public int RevealedPoints(string id) => Document.Find(id)?.Frame.Count ?? 0;

    public bool IsEntityVisible(string id) => true;
    public void SetEntityNormals(string id, float[] normals) { }
    public void SetEntityLit(string id, bool lit) { }
    public bool TryGetEntityNormals(string id, out float[]? normals) { normals = null; return false; }

    public void ResetView() { }
    public void ApplyPreset(int idx) { }
    public void SetLockPitch(bool locked) { }
    public int Stride { get => StrideValue; set => StrideValue = value; }
    public float FarClip { get; set; }

    public int MeasureCount => 0;
    public double[][] MeasurePolylines() => Array.Empty<double[]>();
    public IReadOnlyList<(double X, double Y, double Z)> PickHistory { get; } =
        new List<(double X, double Y, double Z)>();
    public (double x, double y, double z, double w, double h)? LastSelectionBounds { get; set; }
    public ((string Cloud, int Index) First, (string Cloud, int Index) Last)? LastMeasureEndpoints { get; set; }
    public OpenTK.Mathematics.Vector3? WorldOf(string cloudId, int index) => null;

    public void SaveViewSettings() { }
    public string SourceTopic => "cloud/merged";
    public void SwitchSource(string topic) { }
    public void SetZClip(int axis, float? lo, float? hi) { }
    public void SetEntityColorRange(string id, float? lo, float? hi) { }
    public void SetLightStrength(float strength) { }
    public Avalonia.Controls.Window? HostWindow => null;
    public IBus Bus => throw new NotSupportedException("fake 不提供总线");

    // —— IRenderBridge（fake 侧记录）——
    public void UploadFrame(EntityView e) => throw new NotSupportedException("fake 不做整帧上传");
    public void RemoveVisual(string id) { }
    public void ApplyTransform(string id, double[] m) => Transforms.Add((id, m));
    public void ApplyStyle(string id, DisplayStyle s) => Styles.Add((id, s));
    public void ApplySelection(string id, SelectionMask m) { }
}
