using System;
using System.Collections.Generic;
using ComUI.Sdk;
using OpenTK.Mathematics;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 过渡期视图面（B4 收敛入口）：<see cref="ICloudWorkbench"/> 的最小扩展——Controller/ToolRunner
/// 经此读写"文档层尚未接管"的 View 拥有状态（相机/量测覆盖层/数据源订阅等），使 22 委托长参构造
/// 收敛为单接口依赖（行为零变化）。每个成员标注归宿：
/// D2 导入切换（Document 接管实体账本）、D3a 命令接线（PushUndo 退役，四路改 Document.Apply）、
/// D3b 渲染路径切换、D3c 单账本化（实体读写五成员退役：Entities/FindEntity/WorkingCloud/
/// 实体镜像同步/手动刷新触发——实体集唯一来源=Document.Entities，刷新唯一供能=
/// Changed 事件链；+RevealedPoints 上传游标读数）。最终只剩 <see cref="ICloudWorkbench"/>。
/// internal（成员引用插件内部面，G3 公共面契约由 <see cref="ICloudWorkbench"/> 承担）。
/// </summary>
internal interface ICloudWorkbenchView : ICloudWorkbench
{
    // ==================== 实体路径（D3c 单账本：实体集=Document.Entities，读写经命令/Notify） ====================

    /// <summary>新建/更新实体（同 Id 重发=换帧更新；新 Id 取景）。总线重发/导入/合并/算子直调路径
    /// （非命令、不可撤销=现行为）；工具产出走 AddToolEntity→AddEntityCmd（可撤销）。</summary>
    void SetCloud(int count, float[] points, byte[]? colorsRgb, string? source, string? id, bool keepCamera);

    /// <summary>实体已揭示（渐进上传已可见）点数：上传游标读数（D3c 新增——原账本 Loaded 读数收编为
    /// 渲染管线状态查询；无游标=全量）。工具输入载荷/守卫按揭示进度截取（现行为语义）。</summary>
    int RevealedPoints(string id);

    /// <summary>有效抽稀间隔（用户设置与交互上限取大者；渲染管线状态）。留 View。</summary>
    int EffStride { get; }

    /// <summary>清空全部实体选区（含面板联动）。D3c：SelectionMask=null 经 Notify(SelectionChanged)。</summary>
    void ClearSelection();

    // ==================== 渲染器扩面操作（IRenderBridge 五操作之外） ====================

    /// <summary>实体可见性查询（渲染器实态——Style.Visible 的渲染侧落点）。</summary>
    bool IsEntityVisible(string id);

    /// <summary>上传逐点法线（法线=渲染域派生数据，D3c 定位确认：不入文档帧——避免整帧重上传回归）。</summary>
    void SetEntityNormals(string id, float[] normals);

    /// <summary>实体光照开关（法线存在性驱动）。</summary>
    void SetEntityLit(string id, bool lit);

    /// <summary>读取实体法线（导出/重发保留/开关判定用）。</summary>
    bool TryGetEntityNormals(string id, out float[]? normals);

    // ==================== 相机/视图状态（渲染器域，不入文档；永久留 View） ====================

    void ResetView();
    void ApplyPreset(int idx);
    void SetLockPitch(bool locked);
    int Stride { get; set; }
    float FarClip { get; set; }

    // ==================== 量测/拾取覆盖层域（View 拥有；量测非文档实体） ====================

    int MeasureCount { get; }
    double[][] MeasurePolylines();

    /// <summary>拾取历史（只读）。</summary>
    IReadOnlyList<(double X, double Y, double Z)> PickHistory { get; }

    /// <summary>最近框选世界包围盒（ROI 类参数预填源）。</summary>
    (double x, double y, double z, double w, double h)? LastSelectionBounds { get; }

    /// <summary>最近一条量测折线的首/末点引用（剖面类参数预填源；无量测为 null）。</summary>
    ((string Cloud, int Index) First, (string Cloud, int Index) Last)? LastMeasureEndpoints { get; }

    /// <summary>点（局部坐标）经实体变换后的世界坐标；实体不存在/索引越界返回 null。</summary>
    Vector3? WorldOf(string cloudId, int index);

    // ==================== 视图设置持久化 / 数据源订阅（View 域；总线订阅归组合根） ====================

    void SaveViewSettings();
    string SourceTopic { get; }
    void SwitchSource(string topic);

    // ==================== 渲染器切片带/色带域/光照强度（面板提交面；色带域=渲染器持久状态） ====================

    void SetZClip(int axis, float? lo, float? hi);
    void SetEntityColorRange(string id, float? lo, float? hi);
    void SetLightStrength(float strength);

    // ==================== 宿主环境（对话框/文件选择器/总线发布） ====================

    /// <summary>宿主窗口（TopLevel；内嵌/测试场景可 null）。</summary>
    Avalonia.Controls.Window? HostWindow { get; }

    /// <summary>总线（高度图→2D 工作台发布用）。</summary>
    IBus Bus { get; }
}
