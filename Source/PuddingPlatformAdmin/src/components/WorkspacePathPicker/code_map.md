# WorkspacePathPicker 代码地图

> 上级索引：[src/code_map.md](../../code_map.md) · 定位：工作区「项目基路径」（`ProjectBasePath`）的公共选择器与表单接入封装。

## 文件

| 文件 | 用途 | 关键约束 |
|------|------|----------|
| [index.tsx](index.tsx) | `WorkspacePathPicker`（受控：路径输入 + 目录浏览弹窗 + 400ms 防抖即时校验）；`WorkspacePathFormItems`（antd Form 一站式接入：路径 + 「目录不存在时自动创建」勾选 + onBlur/提交校验规则） | 浏览/校验仅 Admin 可用；403/404/网络错误降级为纯文本输入并提示「无法在线校验」，不阻塞提交，服务端 `WorkspacePathValidator` 仍强校验 |
| [pathValidation.ts](pathValidation.ts) | 纯逻辑：`interpretValidation`、`checkWorkspacePath`、`buildCreate/EditProjectBasePathPayload`、`resolveEditProjectBasePath`、`extractApiErrorMessage` | **即时校验永不带 `createDirectoryIfMissing=true`**（否则输入过程会真的建目录）；编辑必须回填原值，用户显式清空才发送 `null` |
| [WorkspacePathPicker.test.tsx](WorkspacePathPicker.test.tsx) | 选择器 / 表单接入 / 纯逻辑单测 | — |

## 后端契约（Card 2）

- `GET /api/filesystem/directories?path=`、`POST /api/filesystem/validate-directory`（`FileSystemBrowseApiController`，admin）；前端封装见 [`services/platform/api.ts`](../../services/platform/api.ts) 的 `browseDirectories` / `validateDirectory`。
- `CreateWorkspaceRequest` / `UpdateWorkspaceRequest` 带 `projectBasePath`、`createDirectoryIfMissing`；`PUT /api/workspaces/{id}` 为整体覆盖语义，缺省 `projectBasePath` 会清空已有值。

## 接入点

| 入口 | 文件 |
|------|------|
| 新建（3） | `pages/workspace/index.tsx` · `pages/chat/index.tsx`（懒加载） · `pages/team-management/index.tsx` |
| 编辑（2） | `pages/workspace/[id]/index.tsx` · `pages/team-management/index.tsx` |
| 只读展示 | `pages/workspace/index.tsx` 列表 · `pages/workspace/[id]/index.tsx` 概览 · `pages/chat/components/AgentCreateDrawer.tsx`（继承路径） |

## 后续（非本卡）

- Card 5：Desktop WebView2 原生文件夹选择器桥接，可在 `WorkspacePathPicker` 的「浏览…」入口优先调用，失败回落本组件的服务端浏览弹窗。
