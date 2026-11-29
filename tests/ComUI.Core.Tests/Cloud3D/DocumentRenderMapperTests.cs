using System;
using System.Linq;
using ComUI.Domain.IO;
using ComUI.Domain.Points;
using ComUI.Plugin.Cloud3D.Workbench;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// D3b 渲染映射表测试（recording fake 桥调用序列断言——顺序+参数，非仅调用与否）：
/// 7 种 ChangeKind → IRenderBridge 五操作映射；模拟 Apply/Undo/Redo 命令序列 → 断言 fake 收到的
/// 精确调用序列（命令路径渲染唯一链 Do→Changed→映射表→桥 的 fake 侧锁定）。
/// StyleChanged/SelectionChanged/FrameReplaced/Renamed 尚无命令产生（D3a 登记现状）——经公开分派入口
/// Dispatch 直发载荷覆盖（映射表对全部 7 种 Kind 的分派路径仍逐一锁定）。
/// </summary>
public class DocumentRenderMapperTests
{
    private static PointFrame Frame(int count)
    {
        var b = FrameBuilder.Create(count, PointSchema.Xyz);
        var pts = new float[count * 3];
        for (int i = 0; i < count; i++) pts[i * 3] = i;
        b.SetXyz(pts);
        return b.Build();
    }

    private static EntityView Entity(string id, int count = 2) => new(id, Frame(count), "导入");

    private static (WorkbenchDocument Doc, RecordingRenderBridge Bridge, DocumentRenderMapper Mapper) Setup()
    {
        var doc = new WorkbenchDocument();
        var bridge = new RecordingRenderBridge();
        var mapper = new DocumentRenderMapper(doc, bridge);
        // 生产链模拟：映射表分派挂接 Changed（生产=Cloud3DView.OnDocumentChanged 尾段转派——账本跟随
        // 之后；fake 无账本段，分派位同构）。命令序列测试据此断言 Do→Changed→映射表→桥 全链。
        doc.Changed += mapper.Dispatch;
        return (doc, bridge, mapper);
    }

    // ==================== 命令路径：Apply → Changed → 映射表 → 桥（逐命令参数断言） ====================

    [Fact]
    public void Apply_AddEntityCmd_DispatchesUploadFrame_WithEntityState()
    {
        var (doc, bridge, _) = Setup();
        var e = Entity("A", 3);
        e.Style.ColorMode = 0;
        e.Style.PointSize = 5f;

        doc.Apply(new AddEntityCmd(e, "新建「A」"));

        var call = Assert.Single(bridge.Log);
        Assert.Equal("UploadFrame", call.Op);
        Assert.Equal("A", call.Id);
        Assert.Same(e, call.Entity);                       // 参数=文档实体引用（按实态上传）
        Assert.Equal(3, call.Entity!.Frame.Count);
        Assert.Equal(EntityView.Identity(), call.Entity.Transform);
        Assert.Equal(0, call.Entity.Style.ColorMode);      // 样式随实态（非默认值）
        Assert.Equal(5f, call.Entity.Style.PointSize);
    }

    [Fact]
    public void Apply_TransformEntityCmd_DispatchesApplyTransform_ExactMatrix_AndUndoRestoresBefore()
    {
        var (doc, bridge, _) = Setup();
        doc.Apply(new AddEntityCmd(Entity("A")));
        var after = EntityView.Identity();
        after[3] = 5; after[11] = -2;                      // 行主序末列平移（EntityView.Transform 同构布局）

        doc.Apply(new TransformEntityCmd("A", after, "变换「A」"));

        Assert.Equal(new[] { "UploadFrame", "ApplyTransform" }, bridge.Ops);
        Assert.Equal("A", bridge.Log[1].Id);
        Assert.Equal(after, bridge.Log[1].Matrix);         // 16 元素精确参数（逐元素）

        doc.Undo();                                        // Changed(Transformed) → before 矩阵精确回传
        Assert.Equal(new[] { "UploadFrame", "ApplyTransform", "ApplyTransform" }, bridge.Ops);
        Assert.Equal(EntityView.Identity(), bridge.Log[2].Matrix);
    }

    [Fact]
    public void Apply_RemoveEntityCmd_DispatchesRemoveVisual_UndoReuploadsSameEntity()
    {
        var (doc, bridge, _) = Setup();
        var e = Entity("A");

        doc.Apply(new AddEntityCmd(e));
        doc.Apply(new RemoveEntityCmd("A", "删除「A」"));

        Assert.Equal(new[] { "UploadFrame", "RemoveVisual" }, bridge.Ops);
        Assert.Equal("A", bridge.Log[1].Id);
        Assert.Null(bridge.Log[1].Entity);                 // 删除无实体参数

        doc.Undo();                                        // §3.5：同引用重插 → Changed(Added) → UploadFrame
        Assert.Equal(new[] { "UploadFrame", "RemoveVisual", "UploadFrame" }, bridge.Ops);
        Assert.Same(e, bridge.Log[2].Entity);              // 撤销恢复=同一引用（选区/订阅不丢，桥实现据此还原）
    }

    [Fact]
    public void Apply_TransformSequence_UndoRedo_ExactBridgeCallSequence()
    {
        var (doc, bridge, _) = Setup();
        var e = Entity("A");
        var m1 = EntityView.Identity();
        m1[3] = 10;

        doc.Apply(new AddEntityCmd(e));                    // 1 UploadFrame(A)
        doc.Apply(new TransformEntityCmd("A", m1));        // 2 ApplyTransform(A, m1)
        doc.Apply(new RemoveEntityCmd("A"));               // 3 RemoveVisual(A)
        doc.Undo();                                        // 4 UploadFrame(A)（Removed→Added 同引用）
        doc.Undo();                                        // 5 ApplyTransform(A, identity)（before 恢复）
        doc.Undo();                                        // 6 RemoveVisual(A)（Added→Removed）
        doc.Redo();                                        // 7 UploadFrame(A)（再 Do）
        doc.Redo();                                        // 8 ApplyTransform(A, m1)
        doc.Redo();                                        // 9 RemoveVisual(A)

        Assert.Equal(9, bridge.Log.Count);
        Assert.Equal(
            new[]
            {
                "UploadFrame", "ApplyTransform", "RemoveVisual",
                "UploadFrame", "ApplyTransform", "RemoveVisual",
                "UploadFrame", "ApplyTransform", "RemoveVisual",
            },
            bridge.Ops);
        Assert.All(bridge.Log, c => Assert.Equal("A", c.Id));
        Assert.Same(e, bridge.Log[0].Entity);              // 三次 UploadFrame 全部=同一引用
        Assert.Same(e, bridge.Log[3].Entity);
        Assert.Same(e, bridge.Log[6].Entity);
        Assert.Equal(m1, bridge.Log[1].Matrix);            // Do 后=after 矩阵
        Assert.Equal(EntityView.Identity(), bridge.Log[4].Matrix);   // Undo 后=before（单位阵）
        Assert.Equal(m1, bridge.Log[7].Matrix);            // Redo 后=after 矩阵
    }

    [Fact]
    public void Apply_ExtractSelectionCmd_NoHistory_StillDispatchesUploadFrame()
    {
        var (doc, bridge, _) = Setup();
        var src = Entity("A", 4);
        var mask = new SelectionMask();
        mask.Add(1);
        src.Selection = mask;                              // internal setter（InternalsVisibleTo）
        doc.Apply(new AddEntityCmd(src));
        bridge.Log.Clear();
        int depthBefore = doc.UndoDepth;

        doc.Apply(new ExtractSelectionCmd("A", keepInside: true, stride: 1, pointLimit: -1, "A·提取"),
            recordHistory: false);                         // 派生命令：不入历史（默认现行为）

        Assert.Equal(new[] { "UploadFrame" }, bridge.Ops); // 照发 Changed(Added) → UploadFrame（渲染链不受 recordHistory 影响）
        Assert.Equal("A·提取", bridge.Log[0].Id);
        Assert.Equal(1, bridge.Log[0].Entity!.Frame.Count);   // 选中 1 点烘焙新帧
        Assert.Equal(depthBefore, doc.UndoDepth);          // 不入历史（深度不变）
    }

    [Fact]
    public void Undo_RestoreKeepsSelection_EntityCarriesMaskForBridgeImpl()
    {
        var (doc, bridge, _) = Setup();
        var e = Entity("A", 4);
        var mask = new SelectionMask();
        mask.Add(2);
        e.Selection = mask;
        doc.Apply(new AddEntityCmd(e));
        doc.Apply(new RemoveEntityCmd("A"));
        bridge.Log.Clear();

        doc.Undo();

        var restore = Assert.Single(bridge.Log);
        Assert.Equal("UploadFrame", restore.Op);
        Assert.Same(mask, restore.Entity!.Selection);      // §3.5"同引用重插 ⇒ 选中状态不丢"（桥实现据此还原选区视觉）
    }

    // ==================== 分派路径：尚无命令产生的 Kind（直发载荷覆盖） ====================

    [Fact]
    public void Dispatch_StyleAndSelectionChanged_MapsWithCurrentEntityState()
    {
        var (doc, bridge, mapper) = Setup();
        var e = Entity("A");
        e.Style.PointSize = 7f;
        e.Style.ColorMode = 0;
        var mask = new SelectionMask();
        mask.Add(0); mask.Add(1);
        e.Selection = mask;
        doc.Apply(new AddEntityCmd(e));
        bridge.Log.Clear();

        mapper.Dispatch(new DocumentChange(ChangeKind.StyleChanged, "A"));
        mapper.Dispatch(new DocumentChange(ChangeKind.SelectionChanged, "A"));

        Assert.Equal(new[] { "ApplyStyle", "ApplySelection" }, bridge.Ops);
        Assert.Same(e.Style, bridge.Log[0].Style);         // 参数=实体当前风格引用
        Assert.Equal(7f, bridge.Log[0].Style!.PointSize);
        Assert.Equal(0, bridge.Log[0].Style.ColorMode);
        Assert.Same(mask, bridge.Log[1].Mask);             // 参数=实体当前选区引用
        Assert.Equal(2, bridge.Log[1].Mask!.Count);
    }

    [Fact]
    public void Dispatch_SelectionChanged_NullSelection_MapsEmptyMask()
    {
        var (doc, bridge, mapper) = Setup();
        doc.Apply(new AddEntityCmd(Entity("A")));
        bridge.Log.Clear();

        mapper.Dispatch(new DocumentChange(ChangeKind.SelectionChanged, "A"));   // Selection=null（全未选）

        var call = Assert.Single(bridge.Log);
        Assert.Equal("ApplySelection", call.Op);
        Assert.Empty(call.Mask!.SelectedIndices());        // 空遮罩 → 渲染高亮清零
    }

    [Fact]
    public void Dispatch_FrameReplaced_MapsUploadFrameWithNewFrame_Renamed_MapsNothing()
    {
        var (doc, bridge, mapper) = Setup();
        var e = Entity("A", 2);
        doc.Apply(new AddEntityCmd(e));
        bridge.Log.Clear();

        e.ReplaceFrame(Frame(5));                          // internal mutator（命令 Do 完成态直调模拟）
        mapper.Dispatch(new DocumentChange(ChangeKind.FrameReplaced, "A"));

        var upload = Assert.Single(bridge.Log);
        Assert.Equal("UploadFrame", upload.Op);
        Assert.Equal(5, upload.Entity!.Frame.Count);       // 换帧后新帧随实态上传

        mapper.Dispatch(new DocumentChange(ChangeKind.Renamed, "A"));
        Assert.Single(bridge.Log);                         // Renamed → 无渲染操作（渲染器无名字概念，树面板消费）
    }

    [Fact]
    public void Dispatch_MissingEntity_EntityKindsSkip_RemovedStillDispatches()
    {
        var (doc, bridge, mapper) = Setup();

        mapper.Dispatch(new DocumentChange(ChangeKind.Added, "ghost"));
        mapper.Dispatch(new DocumentChange(ChangeKind.Transformed, "ghost"));
        mapper.Dispatch(new DocumentChange(ChangeKind.StyleChanged, "ghost"));
        mapper.Dispatch(new DocumentChange(ChangeKind.SelectionChanged, "ghost"));
        mapper.Dispatch(new DocumentChange(ChangeKind.Renamed, "ghost"));
        Assert.Empty(bridge.Log);                          // 回查不到文档实体 → 静默（渲染只跟随文档实态）

        mapper.Dispatch(new DocumentChange(ChangeKind.Removed, "ghost"));
        var call = Assert.Single(bridge.Log);
        Assert.Equal("RemoveVisual", call.Op);             // 删除按载荷直派（幂等，不回查）
    }

    [Fact]
    public void Construct_NullDocOrBridge_Throws()
    {
        var doc = new WorkbenchDocument();
        var bridge = new RecordingRenderBridge();
        Assert.Throws<ArgumentNullException>(() => new DocumentRenderMapper(null!, bridge));
        Assert.Throws<ArgumentNullException>(() => new DocumentRenderMapper(doc, null!));
    }
}
