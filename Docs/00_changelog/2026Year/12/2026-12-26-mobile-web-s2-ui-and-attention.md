---
title: "2026-12-26 移动端底座 S2：国密 SM2 账号管理界面、扫码登录、4 档焦点提醒与移动端 Web 适配"
author: 前端和规划智能体
date: 2026-12-26
last_reviewed: 2026-12-26
status: archived
description: "完成任务 S2（52b45cf7）：落地 PuddingMobile 配套的账号安全页 SM2 设备绑定与吊销、登录页 SM2 扫码登录、管理员移动设备治理与接入策略页、工具审批低打扰健康度与临时租约回收看板、Chat 4 档提醒开关（默认静音）+ HTML5 焦点通知中枢、Web 端 AskUserQuestionCard 与扩展 ApprovalCard，以及移动端竖屏适配与 PWA manifest（前端版本 6.103.0）。"
categories: [docs, changelog]
tags: [changelog, mobile-web, sm2, qr-login, attention-preferences, ask-user-question, approval-lease, pwa]
related_docs:
  - Docs/12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md
  - Docs/12_features/2026-12-26-全渠道焦点感知-移动端Web与轻App扫码认证架构设计.md
related_files:
  - Source/PuddingPlatformAdmin/package.json
  - Source/PuddingPlatformAdmin/src/services/mobileApi.ts
  - Source/PuddingPlatformAdmin/src/pages/account/security/MobileDevicesCard.tsx
  - Source/PuddingPlatformAdmin/src/pages/user/login/QrLoginPanel.tsx
  - Source/PuddingPlatformAdmin/src/pages/mobile-devices/index.tsx
  - Source/PuddingPlatformAdmin/src/pages/tool-approval/components/LowNoiseGovernancePanel.tsx
  - Source/PuddingPlatformAdmin/src/utils/attentionCenter.ts
  - Source/PuddingPlatformAdmin/src/components/attention/AskUserQuestionCard.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/components/ApprovalCard.tsx
  - Source/PuddingPlatformAdmin/src/pages/chat/studio/MobileBottomNav.tsx
  - Source/PuddingPlatformAdmin/public/manifest.webmanifest
slug: changelog-2026-12-26-mobile-web-s2-ui-and-attention
draft: false
---

# 2026-12-26 移动端底座 S2：国密 SM2 账号管理界面、扫码登录、4 档焦点提醒与移动端 Web 适配

## 关联任务与规范

- 任务卡：`52b45cf74fb54f8bbef402ae55e6f429`（S2）
- 权威设计文档：
  - [PuddingMobile 服务端功能、管理/账号界面与国密 SM2 接口契约设计](../../../12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md)
  - [全渠道焦点感知、移动端 Web 与轻 App 架构与产品设计](../../../12_features/2026-12-26-全渠道焦点感知-移动端Web与轻App扫码认证架构设计.md)

## 改了什么

1. **统一移动端与焦点通知 API 封装**：
   - 新增 `Source/PuddingPlatformAdmin/src/services/mobileApi.ts`，覆盖 SM2 设备绑定与自管、远程扫码登录（QR SSO）、管理员全局设备治理与策略配置、高频打扰热点与临时放行租约、`ask_user_question` 问答、4 档提醒偏好、统一待办收件箱与焦点心跳上报。
   - 扩展 `Source/PuddingPlatformAdmin/src/services/platform/api.ts`、`Source/PuddingPlatformAdmin/src/pages/chat/client/types.ts` 与 `Source/PuddingPlatformAdmin/src/pages/chat/surface/types.ts`，向后兼容既有 `allow_once / always_allow / deny`，新增 `approve / approve_lease / reject`、`leaseMinutes`、`leaseScope`、`comment`、`suggestAutoRule`、`idempotencyKey`。
2. **用户账号安全页 `/account/security`**：
   - 新增 `Source/PuddingPlatformAdmin/src/pages/account/security/MobileDevicesCard.tsx` 并挂载到 `Source/PuddingPlatformAdmin/src/pages/account/security/index.tsx`；支持 120s 倒计时二维码 + 可复制手动配对码、轮询 `/web-status` 切换大号 6 位视觉核对码与 SM2 公钥指纹确认授权/拒绝，以及已绑定设备列表与一键吊销。
3. **登录页 `/user/login` 远程扫码登录（SM2 SSO）**：
   - 新增 `Source/PuddingPlatformAdmin/src/pages/user/login/QrLoginPanel.tsx` 并接入 `Source/PuddingPlatformAdmin/src/pages/user/login/index.tsx`；支持 90s 倒计时二维码、轮询 `/api/auth/qr-login/{loginId}/status` 完成自动登录与工作台跳转。
4. **管理员系统管理页 `/system-config/mobile-devices`**：
   - 新增 `Source/PuddingPlatformAdmin/src/pages/mobile-devices/index.tsx`（含管理员权限守卫、全局设备台账搜索与强制吊销、接入/令牌/超时升级与飞书兜底策略表单），接入 `config/routes.ts`、`src/layouts/AdminLayout/menuIcons.ts`、`src/layouts/AdminLayout/navigation.ts` 与中英文菜单文案。
5. **工具审批页 `/tool-approval/allowlist` 升级**：
   - 新增 `Source/PuddingPlatformAdmin/src/pages/tool-approval/components/LowNoiseGovernancePanel.tsx` 并挂载到 `Source/PuddingPlatformAdmin/src/pages/tool-approval/allowlist/index.tsx` 顶部，展示低打扰健康度统计、24h 高频打扰热点（一键收编白名单 / 忽略）与生效中临时放行租约表（支持提前回收）。
6. **Chat 4 档提醒（默认静音）、HTML5 焦点通知与内联问答/审批卡**：
   - 新增 `Source/PuddingPlatformAdmin/src/utils/attentionCenter.ts`（4 档级别默认 `muted`、静音 1h、跨午夜免打扰时段、前台同会话静默、15s 冷却、按工作区 `tag` 折叠、BroadcastChannel + localStorage 多标签去重、冷启动基线静默、渐进式通知授权与 0.45 柔和提示音兜底）。
   - 收编 `Source/PuddingPlatformAdmin/src/pages/chat/hooks/useNotificationSound.ts` 与 `useWorkspaceNotifications.ts`；新增 `useAttentionPreferences.ts`、顶栏 `AttentionMenuTrigger.tsx` 与懒加载 `AttentionSettingsPopover.tsx`，接入 `StudioHeader.tsx` 与 `ChatMain.tsx`。
   - 新增 Web 端 `Source/PuddingPlatformAdmin/src/components/attention/AskUserQuestionCard.tsx` 与 `PendingQuestionsDock.tsx`（支持附图、推荐选项置顶、强制「其他意见」与整卡兜底意见、409 冲突提示）；升级 `ApprovalCard.tsx` 支持 15/30/60m/本任务临时放行下拉、附言回传与建议加入自动审批规则。
7. **移动端 Web 竖屏优先适配与 PWA**：
   - 新增 `Source/PuddingPlatformAdmin/public/manifest.webmanifest` 并在 `config/config.ts` 注入 manifest 与 `viewport-fit=cover` 元信息；新增懒加载 `MobileBottomNav.tsx`（待办/对话/任务/更多 4 入口底部导航与待办抽屉），并在 `studio.less` 与 `global.less` 补齐 `360–430px` 竖屏安全区与触控适配。
   - 递增 `Source/PuddingPlatformAdmin/package.json` 版本号：`6.102.0` → `6.103.0`。

## 验证状态

- `pnpm run tsc`（含 `tsconfig.taskPresentation.json`、`tsconfig.chat.json`、`check-chat-boundaries.cjs`、`tsc --noEmit`）：通过（0 errors）。
- 目标 Jest 单元测试（9 个测试套件，共 39/39 通过：`attentionCenter.test.ts`、`AskUserQuestionCard.test.tsx`、`MobileDevicesCard.test.tsx`、`QrLoginPanel.test.tsx`、`mobile-devices/index.test.tsx`、`LowNoiseGovernancePanel.test.tsx`、`ApprovalCard.test.tsx`、`ChatMain.surface.test.tsx`、`navigation.test.ts`）：全部通过。
- `pnpm run build`（含 `max build` 与 `check-chat-bundle-budget.cjs`）：通过（`sync=1427789`, `chat=272174`, `common=1009112`，`chat` 路由主 chunk 远低于 496 KB 预算）。
- 文档门禁：本工作机未安装 `python`，已用等效 Node 脚本校验本修改日志全部 12 项 Front Matter 字段、`related_docs`/`related_files` 路径及 2 处相对 Markdown 链接均真实存在有效（`DOC_CHECK_OK links=2`）。

## 未完成部分

- 后端接口联调需待 S1（`ask_user_question` 后端）与 S3（SM2 认证/租约/热点/焦点通知后端）合入主干后在集成环境做端到端联调验收。
- PuddingDesktop WebView2 侧的桌面通知权限自动放行需在桌面宿主侧补齐。

## 更正与合入复验（2026-12-26）

- 代码复审发现 `Source/PuddingPlatformAdmin/src/pages/mobile-devices/index.tsx` 中 `filteredDevices` 的 `useMemo` 位于 `if (!access.canAdmin) return ...` 条件分支之后（违反 React Hooks 调用顺序规则，若 `access.canAdmin` 异步水合变化会触发运行时异常）；已在主干合入后将其前移至条件返回之前，并按前端版本规范递增修订号 `6.103.0` → `6.103.1`。
- 主干独立复验结果：
  - `pnpm run tsc`：通过（0 errors）；
  - 目标 Jest 单测：9/9 套件、39/39 用例全部通过；
  - `pnpm run build`（含 `check-chat-bundle-budget.cjs`）：通过（`sync=1427773`, `chat=272168`, `common=1009146`）；
  - 官方 Python 文档门禁：`py Tools/Docs/front_matter.py --check`（0 不合规）与 `py Tools/Docs/check_md_links.py`（扫描 2694 篇，0 失效目标、0 失效锚点）全部通过。
