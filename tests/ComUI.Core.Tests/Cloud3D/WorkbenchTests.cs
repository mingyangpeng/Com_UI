using ComUI.Domain.IO;
using ComUI.Domain.Points;
using ComUI.Plugin.Cloud3D.Workbench;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// Cloud3D·Workbench 骨架语义：Apply/Undo/Redo 指针语义（新操作丢弃 redo 分支、max=50 淘汰最旧、
/// 空栈抛类型化异常）、命令前置校验（重复 Id 抛且无副作用）、RemoveEntityCmd Undo=同一引用重插回
/// 原位置、TransformEntityCmd Undo=恢复 before 矩阵、Changed 事件载荷、SelectionMask 版本语义。
/// </summary>
public class WorkbenchTests
{
    private static PointFrame Frame()
    {
        var b = FrameBuilder.Create(1, PointSchema.Xyz);
        b.SetXyz(new float[] { 0, 0, 0 });
        return b.Build();
    }

    private static EntityView Entity(string id)
        => new(id, Frame());

    private static EntityView Entity(string id, int count)
    {
        var b = FrameBuilder.Create(count, PointSchema.Xyz);
        b.SetXyz(new float[count * 3]);
        return new(id, b.Build());
    }

    private static void ApplyAdd(WorkbenchDocument doc, string id)
        => doc.Apply(new AddEntityCmd(Entity(id)));

    // ==================== 指针语义 ====================

    [Fact]
    public void Document_ApplyUndoRedo_PointerSemantics()
    {
        var doc = new WorkbenchDocument();
        ApplyAdd(doc, "a");
        ApplyAdd(doc, "b");
        ApplyAdd(doc, "c");
        Assert.Equal(3, doc.Entities.Count);
        Assert.True(doc.CanUndo);
        Assert.False(doc.CanRedo);
        Assert.Equal(3, doc.UndoDepth);
        Assert.Equal(0, doc.RedoDepth);

        doc.Undo();
        doc.Undo();                              // 指针回退两次：[a]
        Assert.Equal(new[] { "a" }, doc.Entities.Select(e => e.Id));
        Assert.Equal(1, doc.UndoDepth);
        Assert.Equal(2, doc.RedoDepth);

        doc.Redo();                              // 重做 → [a, b]
        Assert.Equal(new[] { "a", "b" }, doc.Entities.Select(e => e.Id));
        Assert.Equal(2, doc.UndoDepth);
        Assert.Equal(1, doc.RedoDepth);

        // 新操作丢弃 redo 分支：undo 一次后 Apply(d) → redo 分支（b、c）不可再达，历史=[A,D]
        doc.Undo();
        ApplyAdd(doc, "d");
        Assert.Equal(new[] { "a", "d" }, doc.Entities.Select(e => e.Id));
        Assert.Equal(2, doc.UndoDepth);
        Assert.Equal(0, doc.RedoDepth);
        Assert.False(doc.CanRedo);

        // 空栈边界：类型化异常
        Assert.Throws<InvalidOperationException>(() => doc.Redo());
        while (doc.CanUndo) doc.Undo();
        Assert.Throws<InvalidOperationException>(() => doc.Undo());
        Assert.Empty(doc.Entities);
    }

    [Fact]
    public void Document_MaxHistory_EvictsOldest()
    {
        var doc = new WorkbenchDocument();
        for (int i = 0; i < WorkbenchDocument.MaxHistory + 2; i++)
            ApplyAdd(doc, $"e{i}");              // 52 条 > 50 → e0、e1 被淘汰

        Assert.Equal(WorkbenchDocument.MaxHistory, doc.UndoDepth);
        Assert.Equal(WorkbenchDocument.MaxHistory + 2, doc.Entities.Count);

        while (doc.CanUndo) doc.Undo();          // 撤到栈底：只能撤销 e2..e51
        Assert.Equal(new[] { "e0", "e1" }, doc.Entities.Select(e => e.Id));
    }

    // ==================== Apply 无历史模式（D3a 派工条款 3：派生命令"默认现行为=不入 Undo"） ====================

    [Fact]
    public void Apply_NoHistory_DoesNotEnterHistory_ButFiresChanged_AndKeepsRedoBranch()
    {
        var doc = new WorkbenchDocument();
        ApplyAdd(doc, "a");
        doc.Undo();                                  // 指针回退，redo 分支=[a]
        var events = new List<DocumentChange>();
        doc.Changed += events.Add;

        doc.Apply(new AddEntityCmd(Entity("b")), recordHistory: false);   // 派生命令应用模式

        Assert.Equal(new[] { "b" }, doc.Entities.Select(e => e.Id));      // Do 生效
        Assert.Equal(0, doc.UndoDepth);                                   // 不入历史
        Assert.Equal((ChangeKind.Added, "b"), (events[^1].Kind, events[^1].EntityId));   // Changed 照抛（统一刷新依赖）
        Assert.True(doc.CanRedo);                                         // 历史未动 → redo 分支保留（对齐现行为：提取/合并不触碰撤销栈）

        doc.Apply(new RemoveEntityCmd("b"), recordHistory: false);        // 逆向同样不入历史
        Assert.Empty(doc.Entities);
        Assert.Equal(0, doc.UndoDepth);
        Assert.Equal(1, doc.RedoDepth);
        Assert.False(doc.CanUndo);
        doc.Redo();                                  // redo 分支未被无历史 Apply 破坏
        Assert.Equal(new[] { "a" }, doc.Entities.Select(e => e.Id));
    }

    [Fact]
    public void Apply_NoHistory_LastReverted_Unset_UndoThrows()
    {
        var doc = new WorkbenchDocument();
        doc.Apply(new AddEntityCmd(Entity("a")), recordHistory: false);
        Assert.Null(doc.LastReverted);               // Do/Apply 不设置（仅 Undo/Redo 设置——PerformUndo 文案源）
        Assert.Throws<InvalidOperationException>(() => doc.Undo());   // 无历史可撤销
    }

    // ==================== 命令前置校验 ====================

    [Fact]
    public void AddEntityCmd_DuplicateId_Throws_NoSideEffects()
    {
        var doc = new WorkbenchDocument();
        ApplyAdd(doc, "a");
        int changes = 0;
        doc.Changed += _ => changes++;

        Assert.Throws<InvalidOperationException>(() => ApplyAdd(doc, "a"));   // 重复 Id
        Assert.Single(doc.Entities);                 // 文档不变
        Assert.Equal(1, doc.UndoDepth);              // 历史不变
        Assert.Equal(0, changes);                    // 失败的 Apply 不抛 Changed
    }

    [Fact]
    public void AddEntityCmd_Undo_RemovesById_Redo_ReAdds()
    {
        var doc = new WorkbenchDocument();
        var e = Entity("a");
        var cmd = new AddEntityCmd(e);
        doc.Apply(cmd);
        Assert.Equal((ChangeKind.Added, "a"), (cmd.Change.Kind, cmd.Change.EntityId));

        doc.Undo();
        Assert.Empty(doc.Entities);
        doc.Redo();
        Assert.Same(e, doc.Entities[0]);             // 重做=同一 EntityView 引用回归
    }

    // ==================== RemoveEntityCmd：Undo=同一引用重插回原位置 ====================

    [Fact]
    public void RemoveEntityCmd_Undo_ReinsertsSameReferenceAtOriginalIndex()
    {
        var doc = new WorkbenchDocument();
        ApplyAdd(doc, "a");
        ApplyAdd(doc, "b");
        ApplyAdd(doc, "c");
        var b = doc.Entities[1];                     // 捕获 b 的引用
        int changes = 0;
        DocumentChange last = default;
        doc.Changed += ch => { changes++; last = ch; };

        doc.Apply(new RemoveEntityCmd("b"));
        Assert.Equal(new[] { "a", "c" }, doc.Entities.Select(e => e.Id));
        Assert.Equal((ChangeKind.Removed, "b"), (last.Kind, last.EntityId));

        doc.Undo();
        Assert.Equal(new[] { "a", "b", "c" }, doc.Entities.Select(e => e.Id));
        Assert.Same(b, doc.Entities[1]);             // 同一引用 + 原位置（订阅/选中状态不丢）
        Assert.Equal((ChangeKind.Added, "b"), (last.Kind, last.EntityId));

        doc.Redo();                                  // Redo=再 Do：幂等可用
        Assert.Equal(new[] { "a", "c" }, doc.Entities.Select(e => e.Id));

        Assert.Throws<InvalidOperationException>(() => doc.Apply(new RemoveEntityCmd("b")));  // 不存在 → 抛
    }

    // ==================== TransformEntityCmd：Undo=恢复 before 矩阵 ====================

    [Fact]
    public void TransformEntityCmd_Undo_RestoresBeforeMatrix()
    {
        var doc = new WorkbenchDocument();
        ApplyAdd(doc, "a");
        var e = doc.Entities[0];
        var identity = (double[])e.Transform.Clone();

        double[] after = EntityView.Identity();
        after[12] = 10; after[13] = 20; after[14] = 30;   // 末列平移（行主序）

        int changes = 0;
        DocumentChange last = default;
        doc.Changed += ch => { changes++; last = ch; };

        var cmd = new TransformEntityCmd("a", after);
        doc.Apply(cmd);
        Assert.Equal((ChangeKind.Transformed, "a"), (last.Kind, last.EntityId));
        Assert.Equal(10, e.Transform[12]);

        // 防御性拷贝：改命令外的源数组不影响实体
        after[12] = 999;
        Assert.Equal(10, e.Transform[12]);

        doc.Undo();                                  // 恢复 before 矩阵（§3.5）
        Assert.Equal(identity, e.Transform);
        Assert.Equal((ChangeKind.Transformed, "a"), (last.Kind, last.EntityId));

        doc.Redo();
        Assert.Equal(10, e.Transform[12]);

        Assert.Throws<InvalidOperationException>(() => doc.Apply(new TransformEntityCmd("missing", after)));

        // 非法矩阵形状直接在命令构造期拒绝
        Assert.Throws<ArgumentException>(() => new TransformEntityCmd("a", new double[4]));
    }

    // ==================== Changed 事件序列 ====================

    [Fact]
    public void Document_Changed_EventSequence()
    {
        var doc = new WorkbenchDocument();
        var events = new List<DocumentChange>();
        doc.Changed += events.Add;

        ApplyAdd(doc, "a");
        doc.Apply(new TransformEntityCmd("a", EntityView.Identity()));
        doc.Undo();                                  // Transformed（自逆）
        doc.Apply(new RemoveEntityCmd("a"));
        doc.Undo();                                  // Removed → Added
        doc.Redo();                                  // Added

        Assert.Equal(
            new[]
            {
                (ChangeKind.Added, "a"),
                (ChangeKind.Transformed, "a"),
                (ChangeKind.Transformed, "a"),
                (ChangeKind.Removed, "a"),
                (ChangeKind.Added, "a"),
                (ChangeKind.Removed, "a"),
            },
            events.Select(c => (c.Kind, c.EntityId)).ToArray());
    }

    // ==================== SelectionMask ====================

    [Fact]
    public void SelectionMask_VersionAndIndices()
    {
        var mask = new SelectionMask();
        Assert.Equal(0, mask.Count);
        Assert.Equal(0, mask.Version);

        Assert.True(mask.Add(1));
        Assert.True(mask.Add(3));
        Assert.True(mask.Add(7));
        Assert.Equal(3, mask.Count);
        Assert.Equal(3, mask.Version);
        Assert.Equal(new[] { 1, 3, 7 }, mask.SelectedIndices().OrderBy(i => i));

        Assert.False(mask.Add(1));                   // 重复 → 不递增版本
        Assert.Equal(3, mask.Version);
        Assert.True(mask.Contains(3));

        Assert.True(mask.Remove(3));
        Assert.Equal(4, mask.Version);
        Assert.False(mask.Contains(3));
        Assert.False(mask.Remove(3));

        mask.Clear();
        Assert.Equal(5, mask.Version);
        Assert.Empty(mask.SelectedIndices());
        mask.Clear();                                // 空清空 → 不递增
        Assert.Equal(5, mask.Version);

        mask.SetAll(new[] { 9, 8 });
        Assert.Equal(6, mask.Version);
        mask.SetAll(new[] { 8, 9 });                 // 等集替换 → 不递增
        Assert.Equal(6, mask.Version);
        Assert.Equal(2, mask.Count);
    }

    [Fact]
    public void EntityView_TransformAndDefaults()
    {
        var e = Entity("a");
        Assert.Equal("", e.Source);                  // 来源缺省空串
        Assert.Null(e.Selection);                    // null=全未选
        Assert.True(e.Style.Visible);
        Assert.Equal(3f, e.Style.PointSize);
        Assert.Equal(16, e.Transform.Length);
        Assert.Equal(1, e.Transform[0]);
        Assert.Equal(1, e.Transform[15]);

        Assert.Throws<ArgumentException>(() => new EntityView("", Frame()));
        Assert.Throws<ArgumentException>(() => new EntityView(" ", Frame()));
        Assert.Throws<ArgumentNullException>(() => new EntityView("a", null!));
        Assert.Throws<ArgumentException>(() => e.Transform = new double[4]);
    }

    // ==================== D3c 单账本化：非命令路径 Notify + 换帧语义 ====================

    [Fact]
    public void Notify_FiresChanged_WithoutHistory()
    {
        var doc = new WorkbenchDocument();
        ApplyAdd(doc, "a");
        var events = new List<DocumentChange>();
        doc.Changed += events.Add;

        // 非命令路径直改收尾（样式/可见性/选区/重发换帧/改名——View 侧模式）：发事件、不入历史
        doc.Notify(new DocumentChange(ChangeKind.StyleChanged, "a"));

        Assert.Equal(new[] { (ChangeKind.StyleChanged, "a") }, events.Select(c => (c.Kind, c.EntityId)).ToArray());
        Assert.Equal(1, doc.UndoDepth);              // Notify 不产生历史
        Assert.Null(doc.LastReverted);               // 不可撤销（状态栏文案源不设置）
        Assert.NotNull(doc.Find("a"));               // 文档实态不变（直改由调用方先行完成）
    }

    [Fact]
    public void ReplaceFrame_ReferenceSwap_ClearsSelection()
    {
        var doc = new WorkbenchDocument();
        var e = Entity("a");
        e.Selection = new SelectionMask();
        e.Selection.Add(1);
        doc.Apply(new AddEntityCmd(e));
        var frame1 = e.Frame;

        var fresh = Entity("a", 7);                  // 同 Id 重发=新帧（新数组）
        e.ReplaceFrame(fresh.Frame);

        Assert.NotSame(frame1, e.Frame);             // 换帧=引用赋值
        Assert.Equal(7, e.Frame.Count);
        Assert.Same(e, doc.Find("a"));               // 同一实体实例（样式/变换保留的载体）
        Assert.Null(e.Selection);                    // 换帧清空选区（§3.4，同重发清选区语义）
        Assert.Same(e.Style, doc.Find("a")!.Style);  // 样式随实例保留（重发不清样式）
    }
}
