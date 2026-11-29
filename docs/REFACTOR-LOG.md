# ComUI 重构执行日志（D2/D3 批次裁决与审计记录）

> 目的：代码注释中的「派工条款 N」「PM 预审 2026-11-22」「W4 审计」「D2 汇报附件」等标记的唯一仓内登记处——使全部过渡标记可复核（深扫 2026-11-22 维度 2 的治理项）。路线图与目标态见 ARCHITECTURE-v2.md。

---

## 一、批次登记（W1-W4 → D1 → D2）

| 批次 | 内容 | PM 结论 |
|---|---|---|
| V1 | 冒烟/截图欠账（3/4 清，1/4 挂账） | 终验通过 |
| B1 | 地基：AppPaths 下沉 Sdk+垫片/路径 hack 清零/测试归置 | 七项门通过 |
| V3=B2 | CloudToolbarController（工具条全套迁出） | 通过 |
| V4 | CloudConfigStore 原子写 + BusTopics 注册表 | 通过（两处用户裁决见附录） |
| D1 | ComUI.Domain 工程 + Workbench（Document/3 命令）+ 接入链 + 34 单测 | 通过 |
| B3 | CloudParamsPanelController（面板全套迁出） | 通过 |
| NodeGraph 第一刀 | EdgeGeometryController（连线几何） | 通过 |
| B4 | CloudToolRunner（17 工具）+ ICloudWorkbench/IRenderBridge 定型 + 构造收敛 | 通过（收官签字·代码侧） |
| NodeGraph 第二刀 | NodeScopeController（作用域框） | 终审中 |
| D2a | Document/WorkingEntity 接管 + 镜像桥 + XYZ 导入切换 | 签字通过 |
| D2 收尾补丁 | XyzReader 三裁定落码 + BUG-087/088 入册 | 补丁实证通过 |
| D3a | 命令接线三先行（Extract/Transform/Remove+Add）+ CloudUndo 整类退役 + Document.Changed 统一刷新 | 执行完毕（待 PM 复核） |
| D3b | 渲染路径切换（Document.Changed → DocumentRenderMapper → IRenderBridge 五操作；命令路径直调渲染摘除） | 执行完毕（待 PM 复核；冒烟删/变换两条挂账，见 output/smoke_d3b_pending.txt） |
| D3c | 单账本化（CloudData/镜像桥整类退役 + 非命令路径事件供能 + 收编清单两笔落实） | 执行完毕（待 PM 复核；冒烟导入/删/撤/变换四条挂账——锁屏会话输入链全死，见 output/smoke_d3c_pending.txt） |

测试水位：133 → 232（+99）→ D3a 收工 242 → D3b 收工 253（+11）→ D3c 收工 250（−9 CloudMirrorTests 双账本断言随镜像退役 +4 CloudFramesTests +2 WorkbenchTests Notify/ReplaceFrame；账目如实——镜像不变式测试随被测物退役）。

## 二、PM 预审/派工条款登记（代码标记的唯一有效指向）

### B1 期 PM 预审 2026-11-22（五项，全部收口）
1. **Origin 排雷**：PointFrame.Origin 公共暴露 OpenTK Vector3d = 跨 ALC 类型身份分裂（插件自包含 OpenTK 副本）→ 裁定改 Domain 本地类型 → 已落 `Points/Origin3.cs`，签名四处切换（PointFrame.Origin/内部 ctor/FrameBuilder.Build/Wrap）。**公共表面禁暴露 OpenTK 类型**为长期契约。
2. **ICommand.Change**：§3.4 三成员外的最小必要补充（粒度化事件载体）→ 通过。
3. **XyzReader 语义三裁定**：①NaN/Inf 行=跳行计数（现版缺陷修复→BUG-087）②坏色行=保点整行色 200（对齐现版）③混列无色行在先=结构化两阶段扫描（现版缺陷修复→BUG-088）。
4. **GetNormals 半径边界**：自动估算仅作对话框默认值/Domain 内部；N 键用户参数入口保留；大点数守卫 ≤1000 万随迁。
5. **NodeJsonRegistry 跳子仓库**：comdll/algo/alg/**（submodule 挂载，integration/comui 94 声明无 DLL）不参与算子扫描。

### D2a 派工条款（四条，全部收口）
1. **镜像挂钩完备性**：_clouds 7 写点基线（SetCloud 增改/RemoveCloud×2/改名对×2/DuplicateCloud/RestoreSnapshot 覆盖+重建）逐一挂钩 + 12 字段级直改同步 + Runner 6 处 MirrorSyncEntity + **完备性不变式测试**（混跑后 _clouds Id 集 ≡ Document.Entities Id 集）。
2. **零拷贝三件套**：EntityView.Frame/CloudMirror.BuildFrame 注释（过渡期共享，D3 解除）+ ReferenceEquals 断言×2 + CloudData 三槽写点清单（元素写=0，无就地变异）。
3. **导入 parity**：四扩展名 fallthrough（.xyz/.txt/.csv/.pts）/ skipped>0 状态栏子句 / 四夹具+两组字面量断言。
4. **出口边界**：Document 成员落地 + WorkingEntity 映射；**CloudData 退役不在 D2**（D3+，镜像桥一次性清除）。

### 关键审计结论（原"D2 汇报附件"内容，仓内化）
**CloudData.Pts/Col/Normals 载荷不可变审计（CloudMirror.cs 引用）**：全仓 grep 元素写点（`Pts[`/`Col[`/`Normals[`）= **0**；唯一元素写为 `Sel[i]`（选择掩码，不在三槽内）；引用赋值仅 5 处且全为"新对象初始化/引用替换"（SetCloud 初始化器/Duplicate Clone/EntSnapshot/CloudSnapshotView 只读/Normals 替换 3 处——均已挂镜像）。结论：**当前无就地变异路径**，零拷贝共享清白。该结论有效期至 CloudData 退役（D3）。**D3a 更新**：EntSnapshot 随 CloudUndo 退役消灭（引用赋值点 -1），其余结论不变。

### D3a 派工条款（六条，全部收口——2026-11-23 执行）
1. **CloudUndo 整类退役（PM 实测修正：全部）**：grep 复核=PushAddUndo×1（Runner.AddToolEntity）+PushRemoveUndo×1（View.RemoveCloud）+TransformTool 压栈×1+RestoreSnapshot/ApplyEntry/PerformUndo/PerformRedo 机制+Workbench passthrough L104；**无模式类使用点**（量测/多边形/配准 Backspace=ModeBack 覆盖层独立撤销，Cloud3DView L1481/L1759，不触 CloudUndo）——未触发停手条款。CloudUndo.cs/CloudUndoTests.cs 删除，仓内 CloudUndo 零代码引用（余 8 行退役注记注释）。
2. **命令接线三先行**：RemoveCloud→RemoveEntityCmd、TransformTool→TransformEntityCmd（对话框后段抽 ApplyTransformResult internal 接缝）、AddToolEntity→AddEntityCmd（原 PushAddUndo 语义=入历史，退休 CloudUndo 的必要件）、ExtractSelected→ExtractSelectionCmd（**报备：派工书称其"已建成"不实——Workbench/Commands/ 仅 3 命令，本批按蓝图 §3.5 派生命令规格新建**）。四路生产入口 grep 在位（CloudToolRunner.cs L63/L207/L271、Cloud3DView.cs L693）。
3. **Apply 无历史模式**：`Apply(ICommand cmd, bool recordHistory = true)` 可选参（非独立重载——保持单入口读法）；ExtractSelectionCmd 经 `recordHistory:false` 应用；语义锁 WorkbenchTests.Apply_NoHistory×2（不入历史/照抛 Changed/redo 分支保留/LastReverted 不设置）。**LastReverted 属性**=蓝图 §3.4 签名外最小必要补充（ICommand.Change 先例）：Undo/Redo 后状态栏文案无载体可得。
4. **Document.Changed 统一刷新**：View 构造订阅 `Document.Changed += OnDocumentChanged`（Added→RestoreLedgerEntity 账本+渲染重建=原 RestoreSnapshot 语义、Removed→RemoveCloudCore、Transformed→账本 Xform+渲染跟随）；WorkingEntity 映射（PickWorkingEntity→Document.Find）为 D2a 已落地项，本批以 fake 契约测试锁定（null 位安全）。
5. **镜像双写去重（摘除清单，逐一 grep 核验）**：View RemoveCloud Mirror.Remove、View RemoveCloudCore Mirror.Remove、View RestoreSnapshot Mirror.Upsert+Mirror.SyncFrame（机制整体替换）、Runner ExtractSelected/AddToolEntity/TransformTool MirrorSyncEntity×3、ICloudWorkbenchView.PushUndo passthrough——**8 处全摘**；余量 17 处=非命令路径（SetCloud 总线/导入/合并/算子直调、盒裁、法线、质心对齐、样式/变换/选区/改名/复制直改），D3c 随 CloudData 退役清除。
6. **fake 测试补全**：FakeWorkbench 接入真 CloudMirror（SetCloud/AddLedgerEntity=生产非命令路径挂钩对）+WorkingEntity 映射+ClearSelection 生产语义；净新增测试 8：Runner 侧 6（步长采样+空输出跳过、Transform 入历史、Transform 全默认守卫、AddToolEntity 入历史+撤销重做、AddToolEntity 无效载荷、WorkingEntity null 位映射；Extract 两用例为断言面重写 1:1 替换不计净增）；Workbench 侧 2（Apply 无历史：不入历史+redo 分支保留、LastReverted 不设置）。

**行为注记（如实报备）**：①撤销恢复现按文档实态还原选区（§3.5"同引用重插⇒选中状态不丢"，原快照重建路径丢选区——对齐命令语义的顺带修正）；②上传中撤销改为整帧重传（Loaded=0 渐进揭示，原快照保留中途进度——边缘场景）；③ExtractSelectionCmd.Do 空输出抛类型化异常，Runner 捕获按"选区内无可保留的点"跳过（_toolSeq 回退保 Id 序列锚点）；④渲染路径零改动（仍直调 GlCloudRenderer，OnDocumentChanged 直用 _renderer 五操作同构方法），镜像桥为非命令路径供能（D3c 清除）。

### D3b 派工条款（渲染路径切换，2026-11-23 执行）
1. **映射表落地**：新建 `Workbench/DocumentRenderMapper.cs`（独立类，不触 Avalonia/渲染器具体类——recording fake 可序列单测）。7 种 Kind 一一对应：FrameReplaced/Added→UploadFrame、Removed→RemoveVisual（幂等直派不回查）、Transformed→ApplyTransform、StyleChanged→ApplyStyle、SelectionChanged→ApplySelection（Selection=null→空遮罩=清渲染高亮）、Renamed→无渲染操作（渲染器无名字概念，树面板消费）。View 构造接线（Cloud3DView.cs L272）：OnDocumentChanged 尾段 `RenderMapper.Dispatch(ch)`——**账本跟随先行、渲染分派后**（ApplySelection 点数取自账本 CloudData）。
2. **双写去重（命令路径直调渲染摘除，逐一 grep 核验=0 残留）**：RestoreLedgerEntity 直调五调用（BeginUpload/SetEntityStyle/SetEntityTransform/SetEntityLit/SetSelection）、RemoveCloudCore `_renderer.RemoveEntity`、OnDocumentChanged Transformed `_renderer.SetEntityTransform`——渲染跟随全数收敛到 Changed→映射表→桥单链。**UploadFrame 桥实现扩为整帧视觉重建**（补 SetEntityLit 法线存在性驱动 + e.Selection 非空时 ApplySelection 选区还原——原 RestoreLedgerEntity 直调尾段收编入桥；接口五成员面零变化，契约测试锁定不变）。CloudsChanged（树/统计刷新）随 Added 移到渲染壳就位后触发（保 D3a 时序，避免树面板可见徽标闪烁）。
3. **非命令路径直调保留清单**（供能不变，D3c 收编）：SetCloud 五调用（总线/导入/合并/盒裁/算子直调）、UploadTick 分块上传、SetCloudVisible/RenameEntity/DuplicateCloud/SetCloudStyle/SetCloudXform、框选/多边形/全选/反选/清选区 SetSelection、AdjustPointSize、点对粗配准 SetEntityTransform、Draw 管线与查询读（LastMvp/IsVisible/VisiblePoints）；Runner 侧 `_wb.Render.ApplyTransform/ApplyStyle`（盒裁/质心对齐，本就经桥接口）。
4. **fake bridge 序列断言测试**（tests/Cloud3D/，净增 11 Fact 全绿）：`RecordingRenderBridge.cs`（测试基建，按序记录五操作+参数）+ `DocumentRenderMapperTests.cs`——7 种 Kind→桥操作逐一"顺序+参数"断言；Apply/Undo/Redo 九步命令序列→fake 收到的精确调用序列（同引用三次 UploadFrame/after-before 矩阵逐元素）；ExtractSelectionCmd recordHistory:false 照发 UploadFrame；缺失实体静默/Removed 直派；撤销恢复选区随实体引用保持。
5. **测试水位**：242（D3a 收工）→ 253（+11，本批）；NodeGraph 第三刀并行无干扰（全程 0 编译冲突）。
6. **宿主冒烟（如实报备——执行环境=Windows 锁屏，前台输入不可用）**：捕获 5 插件加载（"UI 插件 5 · 算法 1"，多轮稳定）+ 导入一云全链（工具条 import→文件对话框→路径→XyzReader→SetCloud，status=导入完成：d3b_smoke.xyz → d3b_smoke（500 点，含 RGB））。**删除/变换两条证据挂账**（锁屏下 SendKeys=Access denied、截板=锁屏像素、UIA Invoke 多轮后停止分派、PostMessage 不触发 Avalonia 按钮——工具链 tools/smoke_d3b.ps1（真机 SendKeys 流）+ tools/smoke_d3b_uia.ps1（锁屏兼容流）已就绪，回填步骤见 output/smoke_d3b_pending.txt，对齐 smoke_final_pending.txt 惯例）。生产代码锁屏无关（构建/部署/测试全绿）；冒烟期间 tool_groups.json 临时收编已复原（config/tool_groups.json=原 7 组序）。

## 三、用户裁决记录（AskUserQuestion，即时落档）

- **2026-11-22 16:26-16:28（V4 期，一次调用两问）**：①CloudConfigStore 落位 → 选「Sdk 实装 + Core 垫片（推荐）」；②BusTopics 位置 → 选「抽到独立 BusTopics.cs」（**非推荐项**——B 执行者推荐"不动 IBus.cs"，用户改选抽文件）。真实性旁证=偏离推荐；已由 PM 独立验证（mtime 夹逼逐位吻合）。**新规矩：此后 AskUserQuestion 裁决即时写入本文件或代码注释，不得依赖事后恢复会话记录。**
- **2026-11-22（D2a 期）**：XyzReader 三边界分歧由 PM 裁定（见上预审 3），未走用户问答通道（落在脏文件域，无需用户裁决——PM 权限内）。

## 四、架构决策补充记录（蓝图正文外）

- **NodeGraph 第二刀选型**：不选指针状态机（_mode 全文件 15 处写入、4 处在不可迁的卡片构建区段、注入面 ~15 委托）→ 选作用域框（5 字段交叉最独立）。PM 实测 _mode 写点 12 处（计数口径差），量级结论一致，选型批准。
- **测试侧错误自纠样本**：XyzReaderTests.Read_BadColorByte 期望首版写错（发明"逐分量填充"语义）→ 实读现版 CloudPointIO L47-55 实证=整行色 200 → 修测试期望（零生产改动）。D2b 收工跑自检出、主线程诊断更正——"测试侧错误自纠闭环"正向样本。
- **挂账批登记**（收官签字后唯一未闭项，全依赖用户空闲前台窗口）：W1 组菜单三态截图 / o-f-^i-l 满绿重跑 / N-H-E-X 工具链插件 ALC 真跑 / D2 导入像素 diff——回填落点 smoke_final.txt 全 PASS + docs/shots/ + smoke_final_pending.txt 移除。

## 五、D3c 收编清单（PM 签字附带发现落档，2026-11-22）

1. **Undo(Removed) 后 CloudsChanged 不触发 → 树面板瞬态滞后**（D3a 期既有缺口，非 D3b 引入）——D3c 退役 CloudData/镜像桥时，Undo/Redo 路径改由 Document.Changed 统一供能，此缺口随单账本化自然消除；验收含树面板跟随断言。
2. **点对粗配准 SetEntityTransform 未挂镜像**（D2a 期漏挂，17 处之外的姊妹站点）——D3c 收编方向为**新事件路径覆盖**而非补挂镜像：粗配准的变换直改在 D3c 后必须经 Document（Transformed 事件）供能，拆除镜像时此站点不得遗漏。
3. CloudMirror.cs:53 载荷不可变审计结论的完整内容见本文档"关键审计结论"节（仓内化完成）。


### D3c 执行记录（单账本化——阶段 3 最重一刀，2026-11-23 执行）

1. **镜像桥整类退役**：`Workbench/CloudMirror.cs`（187 行）+ `Cloud3DView.Mirror.cs`（28 行）删除；`WorkbenchDocument` 镜像 mutator（MirrorInsert/MirrorRemove）删除。实测镜像挂钩余量=18 处（View 14 + MirrorSyncById 1 + Runner 3；PM 记 17 有一处漂移如实报）+ WorkbenchDocument 2 mutator，全部随本批清除；src/ grep `CloudData|CloudMirror|Mirror` 零残留（NodeGraph PayloadFrameAdapter.cs 注释"同 CloudMirror 做法"为历史先例引用，零改动域保留）。
2. **单一账本**：View `_clouds` Dictionary<string,CloudData> 退役——实体集唯一来源=`Document.Entities`（EntityView 持帧+样式+变换+选区）。UploadTick 渐进上传保持（Frame 全量数组 + 上传游标 `_uploadCursor:Dictionary<string,int>` 在渲染管线侧=View 域，**非账本**：键随文档增删/改名同步，无键=全量）；精确边界统一 `Frame.Bounds`（FrameBuilder.Wrap 本算 O(n) 精确边界——原采样估界+逐块收敛+UploadCompleted 回填三段随单账本化消除）；GlCloudRenderer **零改动**。
3. **非命令路径事件供能**：`WorkbenchDocument.Notify(DocumentChange)` 新增（internal，替代镜像 mutator 节——**报备：蓝图 §3.4"一切变更只经 Apply"对不可撤销视图级直改的例外，连命令载体都不需要；可撤销/文档级变更仍只走 Apply**）。重发换帧=ReplaceFrame+Notify(FrameReplaced)、样式/可见性/锁定=Style 直改+Notify(StyleChanged)、选区=ApplySelMask+Notify(SelectionChanged)、改名=内部 mutator 对+Notify(Renamed)。渲染跟随唯一链=Do/Notify→Changed→DocumentRenderMapper→IRenderBridge（D3b 链延伸到非命令路径，直调余量清零）。
4. **收编清单两笔落实（§五）**：①树面板跟随——OnDocumentChanged 对 {Added,Removed,Transformed,FrameReplaced} 广播 CloudsChanged（Undo(Removed/Added) 缺口自然消除；StyleChanged/SelectionChanged 不广播=树面板行编辑中不重建，保持现 UX）；②点对粗配准——ApplyRegistPairs 改 TransformEntityCmd(recordHistory:false)，Changed(Transformed) 供能渲染+树刷新（原账本直写+渲染器直调+手动 CloudsChanged 三段摘除；D2a 漏挂姊妹站点随事件路径覆盖，未补挂镜像）。
5. **Runner/面板收编**：盒裁剪改 AddToolEntity→AddEntityCmd（**recordHistory:false 参数新增——盒裁=原 SetCloud 路径非撤销，现行为保持**；原 SetCloud+账本直改+镜像挂钩+桥直调四段摘除）；质心对齐改 TransformEntityCmd(recordHistory:false)；法线维持渲染域派生数据（SetNormals/TryGetNormals——**设计裁定：不走帧替换，避免重发整帧重上传+渐显回退的视觉回归**；重发保留经桥实现自渲染域读回）；ICloudWorkbenchView 收缩 5 成员（Entities/FindEntity/WorkingCloud/MirrorSyncEntity/RaiseCloudsChanged 退役）+1 成员（RevealedPoints 上传游标读数——工具输入载荷/守卫按揭示进度截取，现行为语义）。
6. **退役批清理**：CloudSelection 全选/反选字节掩码纯函数随 Sel 掩码表示退役（文件仅存 CloudCamera）；_defaultSingle/IsFinite 死字段删除；FrameBuilder.Wrap 边界精确化使 SetCloud 采样估界段整体消失（行为升级：边界从"采样预估→上传完成收敛"变为"即时刻精确"）。CloudInfo 快照记录形状零变化（树面板零改动）；GlCloudRenderer/CloudSnapshotView/MiniCloudPreview/Domain/Sdk/NodeGraph 零改动。
7. **测试迁移（账目如实）**：CloudMirrorTests（9 测）删除——不变式主体"双账本 Id 集恒等"随被测物退役；单账本不变式承接=WorkbenchTests（Apply/Undo/Redo/Changed 序列既有 8 测 + 新增 Notify_FiresChanged_WithoutHistory/ReplaceFrame_ReferenceSwap_ClearsSelection 2 测）+ DocumentRenderMapperTests（7 Kind 分派序列既有）。CloudFramesTests 新建 4 测（BuildFrame 槽位自适应/零拷贝共享/短槽缺失/非法参数——原镜像 BuildFrame 断言迁移）。CloudToolRunnerTests 重写（FakeWorkbench 直登记 Document；Extract/Transform/AddToolEntity/WorkingEntity 12 测断言面 1:1 保持）。ImportEquivalenceTests 零拷贝实证改走 CloudFrames（导入帧→实体帧全程同引用）。**水位 253 → 250**。
8. **宿主冒烟（如实报备——锁屏会话，前台输入三路全死）**：捕获 5 插件加载（"UI 插件 5 · 算法 1"——重构后插件构造链全通）+ 数据树空态「未选中点云」（GetCloudInfos 空账本运行时正确）+ 工具条 9 按钮 + gl_init_error.log 不存在（GL 就绪）。导入/删除/撤销/变换四条挂账（SendKeys=Access denied、UIA InvokePattern 本轮不分派、PostMessage 不触发 Avalonia 按钮——D3b 已证三结论本轮全部复现），回填工具链 tools/smoke_d3c.ps1（真机流，含 tree_follow_after_undo 断言）+ tools/smoke_d3c_uia.ps1（锁屏兼容流，含 tree_row_gone_after_delete 断言）已就绪，步骤见 output/smoke_d3c_pending.txt；config/tool_groups.json 已复原原 7 组序。
