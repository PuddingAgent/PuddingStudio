# PuddingMobileApp 代码地图

[运行与验收](README.md) · [上级索引](../code_map.md)

## 应用入口

| 路径 | 用途 |
|---|---|
| [lib/main.dart](lib/main.dart) | 安全存储、缓存、通知启动及 Riverpod 作用域 |
| [lib/app/app.dart](lib/app/app.dart) | 应用生命周期与生物识别锁 |
| [lib/app/router.dart](lib/app/router.dart) | 四个导航栈及通知路径 |
| [lib/app/state.dart](lib/app/state.dart) | 服务器、工作区、共享待办与焦点上报 |
| [lib/app/theme.dart](lib/app/theme.dart) | 亮暗主题与通用交互 |

## 基础能力

| 路径 | 用途 |
|---|---|
| [配置与契约](lib/core/config/) | 服务器地址、Debug 本机白名单、令牌、审批、事件 |
| [设备身份](lib/core/auth/device.dart) | SM2 签名、SM3 指纹、系统安全存储和生物识别 |
| [扫码登录网页](lib/core/auth/web_login.dart) | 绑定服务器与设备校验、预览登录信息、确认或拒绝 |
| [网络](lib/core/network/) | Dio、刷新互斥、任务接口和实时订阅 |
| [缓存](lib/core/storage/) | Hive 加密缓存与草稿 |
| [通知](lib/core/notifications/) | 系统提醒、免打扰和可选前台服务 |
| [仿真](lib/core/mock/) | 内存工作区与可交互示例 |

## 业务与验证

| 路径 | 用途 |
|---|---|
| [接入](lib/features/onboarding/) | 扫码绑定与授权网页登录、手动配对、账号登录 |
| [待我处理](lib/features/inbox/) | 问答、审批、阶段与规则建议 |
| [对话](lib/features/chat/) | 历史、增量、排队、附件和内嵌卡片 |
| [任务管理](lib/features/tasks/) | 折叠树、[任务编号与缺陷徽标](lib/features/tasks/identity.dart)、编辑、调度与依赖 |
| [我的与设备](lib/features/settings/) | 连接、提醒、设备和隐私 |
| [测试](test/) | 单元、接口契约与组件交互 |
