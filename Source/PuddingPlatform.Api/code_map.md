# PuddingPlatform.Api 代码地图

[Source](../code_map.md) · [项目与直接依赖](PuddingPlatform.Api.csproj) · [平台应用](../PuddingPlatform/code_map.md)

## 入口与装配

| 入口 | 职责 |
|------|------|
| [Controllers](Controllers/code_map.md) | 管理端、外部集成 API v1 和平台 MVC 页面 |
| [PlatformApiModule](PlatformApiModule.cs) | 注册会话访问检查、请求过滤器、认证失败处理与账号安全服务 |
| [宿主 MVC](../PuddingHost/Hosting/PuddingApplicationHost.cs) | 通过 BootstrapApiController 发现本程序集的控制器，加载平台共享视图并设置认证方案 |
| [宿主请求管道](../PuddingHost/Extensions/PuddingWebApplicationExtensions.cs) | 确定中间件顺序并映射属性路由和平台页面路由 |
| [工作区授权](Controllers/Api/WorkspaceRouteAuthorizationFilter.cs) | 绑定前检查请求，绑定后核对资源归属。Studio 与平台共用[会话资源接口](../PuddingPlatform/Services/IWorkspaceSessionResource.cs) |
| [可观测页面](Views/Observability/Index.cshtml) | 使用[控制器](Controllers/ObservabilityController.cs)所定义的视图模型，共享布局由[平台视图](../PuddingPlatform/Views/)提供 |

## 请求与认证

| 路径 | 职责 |
|------|------|
| [异常处理](Middleware/TraceableExceptionMiddleware.cs) | 输出带错误标识的失败响应 |
| [匿名限流](Middleware/MobileAuthRateLimitMiddleware.cs) · [设备验签](Middleware/DeviceSignatureMiddleware.cs) | 认证前限制匿名请求，认证后核对设备绑定 |
| [账号安全](Services/AccountSecurityServices.cs) · [登录保护](Services/LoginBruteForceGuard.cs) | 登录、通行密钥与二次验证 |
| [JWT](Services/JwtTokenFactory.cs) · [会话检查](Services/Security/UserSessionQuery.cs) | 令牌签发与账号版本校验 |
| [下载票据](Security/WorkspaceDownloadTickets.cs) | 文件下载路由的短效票据 |
| [SkillHub](Security/SkillHubApiKeyAuthenticationHandler.cs) | SkillHub 专用认证方案 |
| [外部认证](Services/Security/ExternalAccessTokenHandler.cs) · [授权](Services/Security/ExternalAccessTokenAuthorization.cs) | 外部访问令牌身份与工作区权限，令牌存储见[平台应用](../PuddingPlatform/Services/Security/) |
| [GitHub 请求校验](Services/WorkspaceGitHubAccess.cs) | 模型绑定前检查当前工作区授权 |

## 依赖边界

- L5 只直接引用 L4 平台应用。宿主负责装配，应用与存储均不反向引用 API。
- 保留 `PuddingPlatform.Controllers` 等命名空间，按程序集发现控制器。
- 平台业务数据、持久化与后台调度分别见[应用服务](../PuddingPlatform/Services/code_map.md)和[持久层](../PuddingPlatform.Persistence/code_map.md)。
