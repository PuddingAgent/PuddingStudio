---
title: "任务大空间 Markdown 编辑器、独立 Tab 工作台与全链路图文协作架构设计（#526）"
author: Antigravity
date: 2027-01-01
last_reviewed: 2027-01-01
status: active
description: "承接母卡 #526，从「宽屏大空间 Markdown 创作 + 丝滑开源编辑器 + 流程图/公式等高级渲染 + 讨论区插图与智能体读图/传图闭环」核心需求反推全栈架构设计：将富媒体渲染下沉 F2、引入基于 CodeMirror 6 的统一编辑器基元 PuddingMarkdownEditor（独立异步分包守住 496 KiB Chat 门禁与 PUDDING004 SCC=0）、在 Studio 新增 task-editor 独立大 Tab 宽屏工作台并收口两套旧表单、落地无阻塞乐观插图与现代化微交互，同时补强后端智能体全写入口传图与可控预算读图机制。"
categories: [docs, features]
tags: [markdown-editor, codemirror, studio-tab, mermaid, multimodal, task-discussion, frontend-architecture, ux]
related_docs:
  - Docs/12_features/2026-12-30-单机产品体验打磨与富媒体协作规划方案.md
  - Docs/12_features/2026-12-31-验收规则包编辑重设计规划方案.md
  - Docs/12_features/2026-12-30-多用户角色权限-Issue分诊闸门与制成品发布中心架构设计.md
related_files:
  - Source/PuddingPlatformAdmin/src/pages/chat/components/MarkdownBlock.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/components/richblocks/RichBlockRegistry.ts
  - Source/PuddingPlatformAdmin/src/pages/chat/studio/tabModel.ts
  - Source/PuddingPlatformAdmin/src/pages/chat/studio/StudioWorkspace.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/studio/TaskMarkdownEditor.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/studio/TaskDiscussion.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/studio/EditTask.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskEditorDrawer.tsx
  - Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskMarkdown.tsx
  - Source/PuddingPlatformAdmin/src/components/tasks/taskPictures.tsx
  - Source/PuddingPlatformAdmin/src/components/tasks/TaskPicture.tsx
  - Source/PuddingPlatformAdmin/scripts/check-layer-boundaries.cjs
  - Source/PuddingPlatformAdmin/scripts/check-chat-bundle-budget.cjs
  - Source/PuddingPlatform/Services/Studio/StudioTaskImages.cs
  - Source/PuddingPlatform/Services/Tasks/TaskCommentTool.cs
slug: features-task-markdown-editor-studio-tab-and-multimodal-architecture-2027-01-01
draft: false
---

# 任务大空间 Markdown 编辑器、独立 Tab 工作台与全链路图文协作架构设计（#526）

> **上位归属**：母卡 **`#526`**（[单机产品体验打磨、项目上下文与富媒体多模态协作规划方案](2026-12-30-单机产品体验打磨与富媒体协作规划方案.md)），同时为 **`#562`**（[验收规则包编辑重设计规划方案](2026-12-31-验收规则包编辑重设计规划方案.md)）提供统一的宽屏长文本 Markdown 编辑器基元。
>
> **核心目标**：从真实高频使用痛点反推出干净、可维护、具现代质感的前后端架构：
> 1. **彻底解放任务编辑空间**：在 Studio 顶部多标签页体系新增 `task-editor` 独立大 Tab，宽屏双栏创作、边查对话/代码边写任务，收口现网割裂的窄抽屉与弹窗；
> 2. **丝滑开源 Markdown 编辑器 + 高级特性渲染**：引入 **CodeMirror 6** 轻量编辑内核，并将现网 Chat 的 **GFM / Mermaid 流程图 / KaTeX 公式 / Prism 高亮 / 鉴权图片 / XSS 白名单** 渲染内核下沉到 F2 共享层，全站统一复用；
> 3. **全链路图文与智能体读图/传图闭环**：前端升级为无阻塞乐观占位插图与灯箱交互，后端将智能体传图能力从留言扩展至任务正文/验收标准，并为智能体读图补齐预算裁剪、按需补读与非视觉驱动显式降级提示。

---

## 一、现网基线盘点与 4 大根因断层

在 `#526_08` 完成后，底层受鉴权图文存储（`vision-artifacts`）与多模态传递骨架已经落地，但经全仓代码核查，仍存在 4 处结构性架构断层：

| 维度 | 现网已有资产 | 结构性断层（本次架构解决目标） |
|---|---|---|
| **高级 Markdown 渲染** | [MarkdownBlock.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/components/MarkdownBlock.tsx) + [RichBlockRegistry.ts](../../Source/PuddingPlatformAdmin/src/pages/chat/components/richblocks/RichBlockRegistry.ts) 已支持 GFM、Mermaid 流程图、KaTeX、Prism、Chart 与 `TaskPicture` 鉴权图片 | 位于 **F3 `pages/chat/components/`**；受 [check-layer-boundaries.cjs](../../Source/PuddingPlatformAdmin/scripts/check-layer-boundaries.cjs)（`PUDDING004`）跨页禁令限制，任务侧 [TaskMarkdown.tsx](../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskMarkdown.tsx) 仅剩裸 `remarkGfm`，**流程图/公式/代码高亮在任务界面全部失效** |
| **任务编辑空间与表单** | [TaskEditorDrawer.tsx](../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskEditorDrawer.tsx)（640px 抽屉）与 [EditTask.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/EditTask.tsx)（680px 弹窗）各自维护表单；[TaskMarkdownEditor.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/TaskMarkdownEditor.tsx) 提供基础格式按钮 | ① 两套表单字段与体验割裂；② 编辑框被锁在 3–9 行原生 `TextArea`，无语法高亮、无分栏预览、无 `/` 快捷命令；③ 抽屉/弹窗遮挡主工作台，无法边查对话/代码边撰稿 |
| **图片粘贴与讨论区** | [taskPictures.tsx](../../Source/PuddingPlatformAdmin/src/components/tasks/taskPictures.tsx) + [TaskPicture.tsx](../../Source/PuddingPlatformAdmin/src/components/tasks/TaskPicture.tsx) 已支持粘贴/拖拽/选图并走 Bearer 鉴权渲染 | ① 上传中强制 `readOnly: busy` **锁死用户输入**，一旦编辑器内容变动即失败报错「编辑内容已变化」；② 多图缺少自适应网格与高质感灯箱体验；③ [TaskDiscussion.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/TaskDiscussion.tsx) 写长篇图文评审/交付时无法一键展开大编辑空间 |
| **智能体读图与传图** | [StudioTaskImages.cs](../../Source/PuddingPlatform/Services/Studio/StudioTaskImages.cs) 与 [TaskCommentTool.cs](../../Source/PuddingPlatform/Services/Tasks/TaskCommentTool.cs) 已支持派单/查卡附图及留言带 `images`（`{{image:1}}`） | ① 仅 `comment` 支持智能体传图，`create/update` 任务正文与验收标准不支持；② 读图遇到长讨论多图时缺乏预算裁剪与按 `artifactId` 按需补读工具，且异常被静默吞掉；③ 非视觉模型或不支持读图的 CLI 缺少显式降级说明 |

---

## 二、开源 Markdown 编辑器技术选型

PuddingStudio 前端具备 4 条硬工程约束：
1. **React 19.1 + Ant Design 5 + pnpm**；
2. **私有鉴权图片**：所有 `vision-artifacts` 图片必须经 React `TaskPicture`（`useProtectedImage` 携带 Bearer Token 转 Blob URL）渲染，原生 `<img>` 直连必然 `401`；
3. **安全与富媒体统一**：必须复用现网 `rehype-sanitize` XSS 白名单与懒加载 `MermaidBlock` / `KaTeX` / `Prism`；
4. **严格首屏体积红线**：[check-chat-bundle-budget.cjs](../../Source/PuddingPlatformAdmin/scripts/check-chat-bundle-budget.cjs) 强制 `chat` 路由 chunk `≤ 496 KiB`、`sync entry ≤ 1536 KiB`。

### 选型对比与决策

| 方案 | 编辑体验与高级特性 | 鉴权图片 & 复用 Mermaid | React 19 / 包体与门禁 | 结论 |
|---|---|---|---|---|
| **CodeMirror 6**（`@codemirror/view` + `@codemirror/state` + `@codemirror/lang-markdown` + `@codemirror/autocomplete` + `@codemirror/commands` + `@codemirror/search`）+ **F2 `RichMarkdown` 实时预览** | 万行虚拟滚动零卡顿、Markdown 语法着色、智能列表/清单回车续行、多光标、`Ctrl+F/H` 搜索替换、原生扩展承接 `/` `@` `#` 补全、中文 IME 稳健、源码/分栏/纯预览三态自由切换 | **100% 掌控**：右侧预览直接挂载 F2 `RichMarkdown`，天然鉴权 `TaskPicture` + 懒加载 Mermaid/KaTeX/Prism，零 401、零 XSS 扩大 | 纯框架无关 TS 内核，无 React 19 冲突；经 `React.lazy` 打入独立异步 chunk，**Chat 首屏 0 字节增长** | **主选方案** |
| **TipTap / Milkdown**（ProseMirror WYSIWYG） | Notion 式单栏直写 | 需为 `TaskPicture` / `Mermaid` / `KaTeX` 分别封装自定义 NodeView，复杂代码块/Mermaid DSL/表格往返序列化易产生格式漂移 | 依赖重、与智能体原始 Markdown 双向同步维护成本高 | 不作为首版底座 |
| **Vditor / ByteMD / md-editor-rt** | 开箱集成度高 | 自带渲染器与 `innerHTML` 管线，难以无缝替换为 Bearer 鉴权 `TaskPicture`，且重复打包一套 Mermaid/KaTeX/消毒器 | React 19 peerDeps 与暗/亮主题 Token 适配成本高 | 不采用 |

---

## 三、前端与代码分层架构设计（严守 `PUDDING004 SCC=0`）

遵循 [check-layer-boundaries.cjs](../../Source/PuddingPlatformAdmin/scripts/check-layer-boundaries.cjs) 的四层单向依赖规则（`F3 → F2 → F1 → F0`，严禁同层 `pages/*` 跨页直连，严禁任何循环 `SCC > 0`）：

```mermaid
flowchart TB
    subgraph F0["F0 契约与纯函数（无 React/AntD）"]
        C1["contracts/tasks.ts"]
        C2["utils/markdownSanitizeSchema.ts"]
        C3["utils/markdownOps.ts（格式包裹 / 模板片段 / 乐观占位符替换 / 摘要提取）"]
    end

    subgraph F1["F1 领域 API（services/）"]
        S1["services/domains/sessions/conversation.ts（uploadVisionArtifact）"]
        S2["services/domains/workspaces/tasks.ts（任务与讨论接口）"]
    end

    subgraph F2["F2 共享富媒体与任务基元（components/ · 独立异步分包）"]
        R1["components/markdown/RichMarkdown.tsx<br/>统一安全渲染：GFM · KaTeX · Prism · 懒加载 Mermaid · TaskPicture"]
        R2["components/markdown/richblocks/（MermaidBlock 增强版 + Registry）"]
        E1["components/markdown/PuddingMarkdownEditor.tsx（React.lazy）<br/>CodeMirror 6 内核 · 吸附工具栏 · / @ # 补全 · 编辑/分栏/预览"]
        E2["components/markdown/useOptimisticImageUpload.ts<br/>无阻塞乐观占位上传 · 并发队列 · 单张重试"]
        P0["components/tasks/TaskPicture.tsx + TaskImageLightbox.tsx<br/>鉴权缩略网格 · 全屏灯箱（缩放/切换/下载/预留圈图入口）"]
        W1["components/tasks/TaskEditorWorkspace.tsx<br/>统一任务表单核心（收口 TaskEditorDrawer 与 EditTask）"]
    end

    subgraph F3["F3 页面与工作台装配（pages/）"]
        ST["pages/chat/studio/StudioWorkspace.tsx + tabModel.ts<br/>新增 task-editor 独立大 Tab 页签"]
        TD["pages/chat/studio/TaskDiscussion.tsx<br/>行内 compact 编辑器 + 一键展开大编辑浮层"]
        CB["pages/chat/components/MarkdownBlock.tsx<br/>薄包装复用 F2 RichMarkdown（补 Chat 专属 Panel/Voice 围栏）"]
        WT["pages/workspace-tasks/（TaskMarkdown / QuickBugModal / #562 规则包）<br/>直接复用 F2 RichMarkdown 与 PuddingMarkdownEditor"]
    end

    F3 --> F2 --> F1 --> F0
```

### 3.1 关键模块职责与接口边界

1. **渲染内核下沉（`src/components/markdown/RichMarkdown.tsx`）**：
   - 承接原 `MarkdownBlock.tsx` 的核心管线：`preprocessMarkdown`（emoji run 安全包裹）→ `ReactMarkdown`（`remarkGfm` + `remarkMath`）→ `rehypeRaw` → `[rehypeSanitize, markdownSanitizeSchema]` → `[rehypeKatex, { trust: false }]` → `Prism` 语法高亮与复制按钮 → 懒加载 `MermaidBlock` → 鉴权 `TaskPicture`；
   - 通过可选扩展槽 `extraRichBlocks`（例如 Chat 专属的 `panel` / `voice` / `chart` 与 `deliverableLinks`）保持 F2 零反向依赖 `pages/chat/`；
   - [TaskMarkdown.tsx](../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskMarkdown.tsx) 改为直接薄包装 F2 `RichMarkdown`（保留 `stripMarkdownPreview`），任务列表详情、预览区、验收规则包立刻获得完整 Mermaid / KaTeX / 代码高亮能力。

2. **统一编辑器基元（`src/components/markdown/PuddingMarkdownEditor.tsx`）**：
   - 对外暴露极简契约：
     ```ts
     export interface PuddingMarkdownEditorProps {
       workspaceId: string;
       value: string;
       onChange: (next: string) => void;
       variant?: 'workbench' | 'compact'; // 大空间双栏工作台 vs 讨论区紧凑行内
       defaultViewMode?: 'edit' | 'split' | 'preview';
       placeholder?: string;
       disabled?: boolean;
       maxLength?: number;                // 默认 32_000
       mentions?: MentionCandidate[];     // @智能体 / @成员候选
       taskRefs?: TaskRefCandidate[];     // #任务号候选
       onSubmitShortcut?: () => void;     // Ctrl/Cmd + Enter
       onFileAttachment?: (file: File) => void; // 非图片拖拽/粘贴分流
       onPendingUploadsChange?: (count: number) => void;
       onExpandFullscreen?: () => void;   // compact 模式一键升格大编辑浮层
     }
     ```
   - **按需异步分包**：外层提供轻量壳组件（带 Skeleton 占位），内部通过 `React.lazy(() => import('./CodeMirrorMarkdownCore'))` 动态加载 CodeMirror 6，确保 `pnpm run build` 的 `check-chat-bundle-budget.cjs` 零回归。

3. **无阻塞乐观插图状态机（`useOptimisticImageUpload.ts`）**：
   - 彻底取代旧 [taskPictures.tsx](../../Source/PuddingPlatformAdmin/src/components/tasks/taskPictures.tsx) 的 `readOnly: busy` 锁死逻辑：
     1. 用户 `Ctrl+V` 粘贴、拖拽或点击选图（1–4 张，单张 ≤ 10 MB，合计 ≤ 20 MB）；
     2. 前端为每张图生成 `tmpId` 与本地 `blobUrl = URL.createObjectURL(file)`，**立即在当前光标位置插入占位标记** `![上传中...](uploading://tmpId)`，同时释放输入焦点——用户继续打字零阻塞；
     3. 预览侧遇到 `uploading://tmpId` 时，从内存 Map 读取 `blobUrl` 即时渲染缩略图 + 微光上传进度态；
     4. `uploadVisionArtifact` 成功后，以 **CodeMirror 事务（`ChangeSpec`）按 `uploading://tmpId` 精准定位替换**为 `![图片](/api/workspaces/{ws}/vision-artifacts/{artifactId})`，不影响用户刚输入的其他文本；
     5. 单张失败时在预览卡片与编辑器底部状态条提供 **「重试」/「移除占位」** 快捷按钮，卸载时自动 `revokeObjectURL` 防内存泄漏。

4. **Studio Tab 模型扩展（[tabModel.ts](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/tabModel.ts)）**：
   - `Page` 联合类型新增：
     ```ts
     | {
         kind: 'task-editor';
         mode: 'create' | 'edit';
         draftId: string;               // create 用短随机 ID 支持多开；edit 固定为 taskId
         taskId?: string;
         initialKind?: WorkItemKind;
         parentTaskId?: string;
         title?: string;
       }
     ```
   - `pageKey`：`mode === 'edit' ? 'task-editor:edit:' + page.taskId : 'task-editor:new:' + page.draftId`；
   - 在 [StudioWorkspace.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/StudioWorkspace.tsx) 中挂载 `TaskEditorWorkspace`（`React.lazy`），Tab 图标使用 `<EditOutlined />`，标题实时反映 `新建任务` / `编辑 #562 · 标题前缀`，有未保存修改时展示草稿状态圆点，关闭 Tab 前做脏表单拦截（继续编辑 / 保留草稿关闭 / 放弃）。

5. **表单统一收口（`TaskEditorWorkspace.tsx`）**：
   - 完整继承 [TaskEditorDrawer.tsx](../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/TaskEditorDrawer.tsx) 的全部业务语义（3 态启动意图、模块/排期/依赖/策略模板、版本冲突三选一合并、`sessionStorage` 自动草稿），统一替换原 `TaskEditorDrawer` 与 Studio 内的 [EditTask.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/EditTask.tsx)；
   - 「+ 快速提 Bug」保留轻量弹窗（[QuickBugModal.tsx](../../Source/PuddingPlatformAdmin/src/pages/workspace-tasks/QuickBugModal.tsx)），右上角新增 **「在新标签页展开完整编辑」** 按钮，一键将当前标题、严重度与复现草稿无损迁移进 `task-editor` Tab；
   - 独立访问 `/workspace-tasks` 非 Studio 壳模式时，`TaskEditorWorkspace` 退化为宽屏全尺寸 Drawer（`min(1120px, 96vw)`）承载，保证所有路由入口体验一致。

---

## 四、UI 空间布局、现代风味与微交互设计

### 4.1 宽屏双栏工作台（`task-editor` Tab）

- **空间配比（桌面端 `≥ 1024px`）**：左侧主创作区 **68%** + 右侧可折叠属性配置侧栏 **32%（340–380px）**；快捷键 `Ctrl+\` 或点击顶栏按钮一键收起右侧栏，正文编辑器独占全屏宽；
- **主创作区层次**：
  - 顶部极简操作栏：单据类型胶囊（任务 / 需求 / 缺陷）+ 静默草稿状态（「已自动保存 · 08:42」，不弹打扰 Toast）+ 主操作按钮（保存待办 / 创建并指派 / 创建并立即执行 / 保存修改）；
  - 无边框大字号标题输入框（`22px` 粗体，聚焦态柔和底部高亮线）；
  - 轻量页签切换 **「任务描述」 / 「验收标准」**（带字数与是否含图小徽标），各自拥有铺满视口剩余高度的 `PuddingMarkdownEditor`（宽屏默认开启 **`左右分栏实时预览`**，也可一键切换 `纯编辑` / `纯预览`）。
- **窄屏 / 移动端自适应（`< 1024px`）**：自动切回单栏「编辑 / 预览」切换，右侧属性栏转为正文下方的手风琴折叠区。

### 4.2 现代化微交互清单（Modern Craft）

1. **顶部吸附极简工具栏（Sticky Toolbar）**：按「视图模式（编辑 / 分栏 / 预览）· 排版（H / B / I / S / 引用 / 代码块）· 富插入（图片 / Mermaid 模板下拉 / 表格 / 任务清单）· 专注全屏」四组微分割排布，严格复用 AntD Design Token（暗/亮双主题零违和）；
2. **斜杠 `/` 快捷命令浮层**：在行首或空格后输入 `/` 弹出极简浮层（键盘上下选择、回车插入）：
   - `流程图 (Mermaid flowchart)`、`时序图 (Mermaid sequence)`、`架构/状态图`、`3×3 表格`、`代码块`、`任务清单 (- [ ])`、`Callout 提示框`、`上传本地图片`；
3. **富联想补全**：输入 `@` 联想工作区智能体（头像 + 在线状态灯 + 模型名），输入 `#` 联想看板任务（`#编号` + 状态标签 + 标题）；
4. **拖拽落点蒙层**：拖文件悬停编辑器上时整块浮现半透明虚线蒙层，自动按 MIME 类型提示「松开以插入正文图片」或「松开以添加任务附件」；
5. **分栏滚动同步**：左右分栏模式按行号/块比例平滑同步滚动，编辑长文档时右侧预览自动跟随光标所在段落；
6. **Mermaid 与图片高质感浏览**：
   - Mermaid 块右上角悬停浮现轻工具条：**全屏缩放查看 / 切换 DSL 源码 / 一键复制源码**，且切换暗/亮主题自动重绘；
   - 单图圆角自适应限高，多图自动排布为 2–3 列整洁网格；点击任意图片打开全屏灯箱（缩放、左右切换、下载原图，并预留 `#526_09` 圈图批注回传入口）；
7. **讨论区双态编辑（[TaskDiscussion.tsx](../../Source/PuddingPlatformAdmin/src/pages/chat/studio/TaskDiscussion.tsx)）**：
   - 默认底部紧凑行内模式（`variant="compact"`），支持直接粘贴/拖拽图片、`/` 快捷插入、`@` 邀请、`Ctrl+Enter` 发送；
   - 点击右上角 **「展开大编辑器」**，即时升格为宽屏分栏浮层（共享同一份讨论草稿与上传队列），撰写图文交付说明或长篇代码评审毫不局促。

---

## 五、后端与智能体图文能力闭环补强

复用 `#526_08` 既有 `vision-artifacts` 存储与 `ITaskImages` 服务，精准补齐 3 处短板：

```mermaid
sequenceDiagram
    participant U as 人类用户（Tab / 讨论）
    participant API as PuddingPlatform.Api
    participant Img as ITaskImages / VisionArtifacts
    participant Read as StudioTaskImages
    participant A as 智能体（API 视觉 / CLI）

    U->>API: 粘贴/拖拽上传图片（前端乐观占位不阻塞）
    API->>Img: 魔数 + 尺寸校验，按工作区隔离落盘
    API-->>U: 返回 artifactId，精准回填 Markdown

    A->>API: manage_tasks(create / update / comment, images=[...])
    API->>Img: EmbedAsync 沙箱路径校验 + 魔数校验 → 替换 {{image:n}}
    API-->>U: 前端实时渲染图文混排 + Mermaid + 灯箱

    A->>API: 派单 / task_get / task_comments
    API->>Read: 按预算注入任务正文与最近留言图片
    alt 驱动支持视觉
        Read-->>A: 注入图片帧 + omittedImages 历史清单
        A->>API: （可选）manage_tasks(read_image, task_id, artifact_id) 按需补读历史图
    else 非视觉模型 / 不支持读图 CLI
        Read-->>A: 文本 + 显式降级提示「含 N 张图，当前执行者不支持读图」
    end
```

1. **智能体「上传图片」覆盖全部任务写入口**：
   - 将 [TaskCommentTool.cs](../../Source/PuddingPlatform/Services/Tasks/TaskCommentTool.cs) 已验证的 `images: string[]`（最多 4 张相对路径，`{{image:1}}` 槽位定位或自动附文末）扩展至 `ManageTasksTool` 与 `Tools/StudioCliAgents/pudding-hub.mjs` 的 `create` / `update`（`description` 与 `acceptance_criteria`）及 `comment`；
   - 统一经 `ITaskImages.EmbedAsync` 强制执行 **工作区/worktree 相对路径沙箱校验（防 `..` 穿越）+ 文件头魔数校验（PNG/JPEG/WebP/GIF）+ 单张/总尺寸上限**。
2. **智能体「阅读图片」预算控制 + 按需补读**：
   - 升级 [StudioTaskImages.cs](../../Source/PuddingPlatform/Services/Studio/StudioTaskImages.cs)：设置单次自动注入图片数量与总字节预算（最多 4 张，单张 10 MB、合计 20 MB。按正文、验收标准、最新到最早的留言顺序去重，同一留言内按出现顺序排列），超出预算的历史图片在工具返回 JSON 中附带 `omittedImages: [{ artifactId, commentId, mimeType, sizeBytes }]` 元数据清单；
   - 新增按需读图动作 `manage_tasks(action="read_image", task_id, artifact_id)`（及 MCP 透传），经同工作区归属校验后单张返回多模态图片帧，既防长讨论爆上下文又不丢失任何历史截图。
   - `attachedImages` 按图片帧顺序列出原始引用，`omittedImages` 保留未发送的图片。两者均使用原始 `artifactId`，正文和验收标准的 `commentId` 为空。文件缺失时无法取得的类型和字节数为空；
   - 补读须同时核对本轮权限、工作区和卡片内的引用。受邀讨论只读已获准的留言页，补读历史页时沿用该页请求的 `before`。写入时两字段共用序号，未定位的图片追加在正文末尾，仅提交验收标准时追加在该字段末尾。仅传图片更新时按版本追加到原正文。
3. **非视觉驱动显式降级与可观测性**：
   - 不再静默吞掉图片加载或驱动不支持错误：当目标执行者为纯文本模型或不支持视觉输入的 CLI 驱动时，在派单提示与查卡回执的 `imageNotice` 中明确注入降级说明（含图片数量与 `artifactId`），避免智能体在未看图的情况下盲目猜测。

---

## 六、分波次实施路线（挂靠母卡 `#526`）

| 子卡 | 范围 | 依赖 | 核心交付与验收门禁 |
|---|---|---|---|
| **M1 · F2 富媒体渲染下沉与 CodeMirror 6 统一 Markdown 编辑器** | 前端 F2 基元 | 无 | ① `RichMarkdown`（GFM/Mermaid/KaTeX/Prism/鉴权图/灯箱）下沉 `src/components/markdown/`，Chat 与 `TaskMarkdown` 共享；② 引入 CodeMirror 6 实现 `React.lazy` 的 `PuddingMarkdownEditor`（工具栏、`/` `@` `#` 补全、三态分栏、无阻塞乐观插图、拖拽落点蒙层）；③ 通过 `pnpm run tsc`（`PUDDING004 SCC=0`）、`pnpm run build`（`chat-bundle-budget ≤ 496 KiB`）与单测 |
| **M2 · Studio `task-editor` 独立大 Tab、双表单收口与讨论区升级** | 前端工作台 | 依赖 M1 | ① `tabModel` 新增 `task-editor` 页签（草稿圆点、多新建并存、编辑去重、脏关闭拦截）；② 落地 `TaskEditorWorkspace` 宽屏 68/32 双栏工作台并收口 `TaskEditorDrawer` 与 `EditTask`；③ `QuickBugModal` 补「在新 Tab 放大编辑」；④ `TaskDiscussion` 接入 `PuddingMarkdownEditor`（紧凑行内 + 一键展开大浮层 + 多图网格与灯箱）；⑤ 同步开放给 `#562` 验收规则包复用；⑥ 递增前端版本号并完成双主题与响应式验收 |
| **M3 · 智能体图文写/读全链路补强与显式降级** | 后端 + MCP | 无（可与 M1/M2 并行） | ① `ManageTasksTool` / `pudding-hub.mjs` 的 `create` / `update` 补齐 `images` 上传与 `{{image:n}}` 嵌入；② `StudioTaskImages` 落地图片预算裁剪、`omittedImages` 清单与 `read_image` 按需补读（带工作区隔离校验）；③ 非视觉模型/不支持读图 CLI 注入显式降级提示；④ 全量后端单测与 MCP 往返测试通过 |
