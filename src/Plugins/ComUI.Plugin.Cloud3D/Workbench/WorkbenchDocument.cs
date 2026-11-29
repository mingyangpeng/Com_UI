using System;
using System.Collections.Generic;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 工作台文档：实体有序集（顺序=树序）+ 命令历史。可撤销/文档级变更只经 <see cref="Apply"/> 单入口
/// （Do+前置校验+入历史[派生命令可免]+抛 Changed）；不可撤销的视图级直改经 <see cref="Notify"/>
/// 发同一 Changed（渲染/树跟随统一事件链）；Undo/Redo 为指针栈语义（新操作丢弃 redo 分支，
/// 上限 <see cref="MaxHistory"/> 条、淘汰最旧）。线程约定：仅 UI 线程（蓝图 §5）。
/// </summary>
public sealed class WorkbenchDocument
{
    /// <summary>命令历史上限（超过淘汰最旧）。</summary>
    public const int MaxHistory = 50;

    private readonly List<EntityView> _entities = new();
    private readonly IReadOnlyList<EntityView> _entitiesView;
    private readonly List<ICommand> _history = new();   // 指针栈：[0,_pos)=可撤销，[_pos,Count)=可重做
    private int _pos;

    public WorkbenchDocument()
    {
        _entitiesView = _entities.AsReadOnly();
    }

    /// <summary>实体有序集（顺序=树序；只读视图，随文档实时变化）。</summary>
    public IReadOnlyList<EntityView> Entities => _entitiesView;

    /// <summary>粒度化变更事件（Apply/Undo/Redo 后各抛一次）。</summary>
    public event Action<DocumentChange>? Changed;

    /// <summary>是否有可撤销命令。</summary>
    public bool CanUndo => _pos > 0;

    /// <summary>是否有可重做命令。</summary>
    public bool CanRedo => _pos < _history.Count;

    /// <summary>最近一次 Undo/Redo 的命令（状态栏文案用；Do/Apply 不设置）。蓝图 §3.4 签名外的最小必要补充
    /// （同 <see cref="ICommand.Change"/> 先例）：撤销/重做后命令描述不可从 Changed 载荷获得。</summary>
    public ICommand? LastReverted { get; private set; }

    /// <summary>可撤销深度（测试/面板用）。</summary>
    public int UndoDepth => _pos;

    /// <summary>可重做深度（测试/面板用）。</summary>
    public int RedoDepth => _history.Count - _pos;

    /// <summary>按 Id 查实体（未找到返回 null）。</summary>
    public EntityView? Find(string id)
    {
        foreach (var e in _entities)
        {
            if (e.Id == id) return e;
        }
        return null;
    }

    /// <summary>Id 是否已被占用。</summary>
    public bool ContainsId(string id) => Find(id) is not null;

    /// <summary>
    /// 应用命令（唯一变更入口）：Do（前置校验失败抛 InvalidOperationException，文档/历史不变）
    /// → 入历史（超上限淘汰最旧，<paramref name="recordHistory"/>=false 时跳过）→ 抛 Changed。
    /// </summary>
    /// <param name="cmd">命令。</param>
    /// <param name="recordHistory">是否入命令历史（默认 true）。D3a 补充（派工条款 3，设计报备）：
    /// 派生命令（ExtractSelectionCmd 等，蓝图 §3.5"默认现行为"）经 <c>recordHistory: false</c> 应用——
    /// 只走 Do+Changed 不入历史，撤销语义与现行为一致（禁止为撤销开放改语义）。</param>
    public void Apply(ICommand cmd, bool recordHistory = true)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        cmd.Do(this);
        if (recordHistory)
        {
            if (_history.Count > _pos)
                _history.RemoveRange(_pos, _history.Count - _pos);   // 新操作丢弃 redo 分支
            _history.Add(cmd);
            if (_history.Count > MaxHistory)
                _history.RemoveAt(0);   // 淘汰最旧
            _pos = _history.Count;
        }
        Changed?.Invoke(cmd.Change);
    }

    /// <summary>撤销最近一条命令（无历史抛 InvalidOperationException）。Changed 载荷=命令 Undo 后自报的逆向变更。</summary>
    public void Undo()
    {
        if (!CanUndo) throw new InvalidOperationException("无可撤销命令");
        var cmd = _history[--_pos];
        cmd.Undo(this);
        LastReverted = cmd;
        Changed?.Invoke(cmd.Change);
    }

    /// <summary>重做下一条命令（无可重做抛 InvalidOperationException）。</summary>
    public void Redo()
    {
        if (!CanRedo) throw new InvalidOperationException("无可重做命令");
        var cmd = _history[_pos];
        cmd.Do(this);
        _pos++;
        LastReverted = cmd;
        Changed?.Invoke(cmd.Change);
    }

    // ==================== 内部 mutator（仅命令调用，同程序集） ====================

    /// <summary>在指定位置插入实体（Id 唯一性由命令 Do 前置校验负责；此处防重复兜底）。</summary>
    internal void Insert(int index, EntityView entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (index < 0 || index > _entities.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"插入位置 {index} 超出范围 [0,{_entities.Count}]");
        if (ContainsId(entity.Id))
            throw new InvalidOperationException($"实体 Id 已存在：{entity.Id}");
        _entities.Insert(index, entity);
    }

    /// <summary>按位置移除实体。</summary>
    internal void RemoveAt(int index)
    {
        if (index < 0 || index >= _entities.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"移除位置 {index} 超出范围 [0,{_entities.Count})");
        _entities.RemoveAt(index);
    }

    /// <summary>按 Id 查位置（未找到返回 -1）。</summary>
    internal int IndexOf(string id)
    {
        for (int i = 0; i < _entities.Count; i++)
        {
            if (_entities[i].Id == id) return i;
        }
        return -1;
    }

    /// <summary>按 Id 移除（未找到抛 InvalidOperationException）。</summary>
    internal void RemoveById(string id)
    {
        int idx = IndexOf(id);
        if (idx < 0) throw new InvalidOperationException($"实体不存在：{id}");
        _entities.RemoveAt(idx);
    }

    // ==================== 非命令路径变更通知（D3c：镜像桥退役后的替代供能） ====================

    /// <summary>非命令路径直改完成后的变更通知：不进命令历史的视图级直改（重发换帧/样式/可见性/锁定/
    /// 选区标记/改名重建）在完成文档变更后由此发 <see cref="Changed"/>——渲染（映射表）与树/统计跟随
    /// 统一走事件链，D2 过渡期双账本镜像桥随单账本化整体拆除。
    /// 语义边界：可撤销/文档级变更仍必须走 <see cref="Apply"/> 单入口；本方法仅供"不可撤销的
    /// 视图级直改"收尾（与派生命令 recordHistory:false 的差别=连命令载体都不需要——纯字段赋值无前置校验）。</summary>
    internal void Notify(DocumentChange change) => Changed?.Invoke(change);
}
