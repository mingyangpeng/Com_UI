using System;
using System.Collections.Generic;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>变更类别（7 种，与命令清单一一对应）。</summary>
public enum ChangeKind
{
    /// <summary>实体加入（AddEntityCmd.Do）。</summary>
    Added,

    /// <summary>实体移除（RemoveEntityCmd.Do / AddEntityCmd.Undo）。</summary>
    Removed,

    /// <summary>实体换帧（引用赋值）。</summary>
    FrameReplaced,

    /// <summary>实体变换更新。</summary>
    Transformed,

    /// <summary>显示风格变更。</summary>
    StyleChanged,

    /// <summary>选集变更。</summary>
    SelectionChanged,

    /// <summary>实体改名。</summary>
    Renamed,
}

/// <summary>文档变更通知载荷（粒度化 Changed 事件）：类别 + 实体 Id。</summary>
public readonly record struct DocumentChange(ChangeKind Kind, string EntityId);

/// <summary>
/// 工作台命令（蓝图 §3.4）：一切文档变更只经 WorkbenchDocument.Apply 单入口。
/// Do 前置校验失败抛 InvalidOperationException（文档与历史保持不变）。
/// </summary>
public interface ICommand
{
    /// <summary>状态栏/Undo 菜单文案。</summary>
    string Description { get; }

    /// <summary>执行（含前置校验）。可重复调用：Redo=再次 Do。</summary>
    void Do(WorkbenchDocument doc);

    /// <summary>撤销（恢复 Do 前状态）。</summary>
    void Undo(WorkbenchDocument doc);

    /// <summary>命令当前状态对应的变更载荷：Do 后=正向变更，Undo 后=逆向变更（Apply/Undo/Redo 各自据其抛 Changed）。
    /// D1 落地注记：§3.4 签名外的最小必要补充——Apply 需要载体才能发粒度化事件。</summary>
    DocumentChange Change { get; }
}
