/// <summary>
/// 总线约定主题注册表（主题即插件之间的契约）：
/// 新增互联先在此登记（主题名/载荷/谁发谁订），再在各端引用常量——禁止散落字符串字面量（拼错即静默失联）。
/// 三类：数据（算法产出→显示，最新帧保留）、选择联动（面板对等广播，载荷带 Source 防回环）、工作流（事件通知）。
/// </summary>
public static class BusTopics
{
    // —— 数据主题（算法产出 → 显示面板；每主题保留最新帧，晚订阅立即拿到当前帧） ——

    /// <summary>合并/生成的点云（流水线 pub.cloud、算法 → 3D 显示）。载荷：CloudPayload。</summary>
    public const string CloudMerged = "cloud/merged";

    /// <summary>点云移除（pub.remove 算子 → 3D 显示移除实体）。载荷：string（实体 Id）。</summary>
    public const string CloudRemoved = "cloud/removed";

    /// <summary>拼接/生成的图像（流水线 pub.image、算法 → 2D 显示）。载荷：ImagePayload。</summary>
    public const string ImageStitched = "image/stitched";

    // —— 选择联动主题（面板对等广播；载荷 SelectionPayload 带 Source 字段防回环） ——

    /// <summary>3D 拾取单点（点云 → 图像高亮等联动）。载荷：SelectionPayload(Kind=Point3D，含 Uv)。</summary>
    public const string SelPoint3D = "sel/point3d";

    /// <summary>2D ROI 框选（图像 → 需要框选信息的一方）。载荷：SelectionPayload(Kind=Roi2D)。</summary>
    public const string SelRoi2D = "sel/roi2d";

    /// <summary>3D 框选区域。载荷：SelectionPayload(Kind=CloudBox，含 Bounds3D)。</summary>
    public const string SelCloudBox = "sel/cloud-box";

    // —— 工作流主题（算法侧边栏 ↔ 流水线插件；载荷 string 文件路径） ——

    /// <summary>打开算法（侧边栏单击 → 流水线插件开新页或跳转已打开页）。载荷：string（文件路径）。</summary>
    public const string PipelineOpen = "pipeline/open";

    /// <summary>请求新建一个空白流水线页面（侧边栏 ➕ → 流水线插件 NewPage）。载荷：无。</summary>
    public const string PipelineNew = "pipeline/new";

    /// <summary>算法文件已保存/列表变化（流水线、侧边栏改名 → 侧边栏刷新）。载荷：string（文件路径）。</summary>
    public const string AlgoSaved = "algo/saved";

    /// <summary>算法锁定状态切换（侧边栏 → 流水线插件同步已打开页只读态）。载荷：string（文件路径）。</summary>
    public const string AlgoLocked = "algo/locked";

    /// <summary>激活/聚焦一个窗口面板（载荷=面板 Id，如 "ui.cloud3d.view"）——数据树点击行名跳转对应工作台用。</summary>
    public const string PanelActivate = "ui/activate-panel";

    /// <summary>
    /// 请求宿主右侧属性栏显示自定义内容（载荷 PropsRequest）。
    /// 供 Tool 侧边栏（算子库等）用：它们不进标签页、无法走 CreateParamsContent 自动挂载，
    /// 故点击列表项时主动推送「标题/说明/参数控件」到属性栏。
    /// </summary>
    public const string PropsShow = "ui/props-show";
}
