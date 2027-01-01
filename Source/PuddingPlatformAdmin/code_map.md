# PuddingPlatformAdmin 代码地图

> 上级索引：[Source](../code_map.md) · 定位：React 19 + Ant Design Pro v6 + UmiJS 前端工作台；包管理统一用 `pnpm`，构建产物 `dist/` 部署至 Core `wwwroot/admin`。

## 子级索引

| 目录 | 职责 | 地图入口 |
|------|------|----------|
| `src/` | 前端源码（应用入口、公共组件、API 服务层与全部业务页面） | [src/code_map.md](src/code_map.md) |

## 工程配置与目录入口

| 路径 | 用途 | 关键约束 |
|------|------|----------|
| [package.json](package.json) | 依赖与唯一前端版本号真源（`version`） | 每次改前端须递增 `version` 并重新构建部署 `wwwroot/admin` |
| [config/](config/) | Umi 路由、代理与构建期 `__PUDDING_FRONTEND__` 版本注入配置 | — |
| [public/](public/) | 静态资源、音频采集脚本与 `scripts/root-redirect.js` 基座外深链归一 | 同步 ES5 脚本以内容哈希 `?v=` 规避缓存 |
| [tests/](tests/) · [e2e/](e2e/) · [mock/](mock/) | Jest 单元测试配置、端到端测试与本地 Mock 数据 | — |
| [视觉烟测](e2e/visual.smoke.ts) · [配置](e2e/visual.config.ts) | [前端开发规程](../../Docs/10_conventions/前端开发规程.md) | `pnpm run build` 后执行 `pnpm run test:visual`，使用隔离的 [工作区数据](e2e/mockWorkspace.ts) |
| [scripts/](scripts/) | 构建与辅助脚本 | [默认界面文案扫描](scripts/scan-ui-copy.cjs) 通过 TypeScript 语法树检查系统文案、提示、直接渲染的错误字段和原始数据，运行 `pnpm run lint:ui-copy` |
| [任务展示规则](src/taskPresentation/index.ts) · [独立测试](tests/taskPresentation.mjs) | [审批影响与回滚提示](src/taskPresentation/approval.ts)、选择题、版本凭据、报告统计、系统提示翻译 | `pnpm run test:task-rules`，单独编译时禁止引用页面或网络服务 |
| [tsconfig.chat.json](tsconfig.chat.json) · [依赖检查](scripts/check-chat-boundaries.cjs) | 可嵌入 Chat 的独立工程 | 视图 → 会话运行时 → 纯规则。`pnpm run tsc` 同时检查工程引用、公开入口与宿主类型 |
| [Chat 包体门禁](scripts/check-chat-bundle-budget.cjs) | [构建配置](config/config.ts)合并[编辑依赖](src/components/markdown/codeMirror.ts) | 编辑内核及其依赖只在编辑器异步包加载 |
| [PUDDING004](scripts/check-layer-boundaries.cjs) · [存量依赖](scripts/layer-baseline.json) | `tsc` 与 `build` 检查分层、跨页、循环及 [API 入口](src/services/platform/api.ts) 的行数与纯重导出约束 | 页面可依赖共享组件、领域 API 和底层契约，禁止新增反向引用。清理存量后执行 `pnpm run check:layers --tighten` 同步收紧基线，`pnpm run test:layers` 验证门禁 |
| [tsconfig.json](tsconfig.json) · [biome.json](biome.json) · [jest.config.ts](jest.config.ts) | TypeScript、Biome 格式化与 Jest 配置 | — |

## 关键不变量

- **包管理唯一**：只用 `pnpm`（`pnpm install` / `pnpm run build` / `pnpm run test`），禁止 `npm install` / `yarn install`。
- **部署闭环**：前端版本徽标渲染 `v版本号[+dirty] · 短哈希 · 构建时间`；只重启 Core 不会更新静态产物。
