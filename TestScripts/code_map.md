# TestScripts 代码地图

> 上级索引：[根索引](../code_map.md) · 定位：门禁、部署验收、生命周期测试与性能/IO 诊断脚本集合（完整说明见 [README.md](README.md)）。

## 关键脚本分类

| 类别 | 关键入口 | 用途 |
|------|----------|------|
| 临时产物 | [test-temp-artifacts.py](test-temp-artifacts.py) | 隔离仓库验证过期、文件锁和保留规则 |
| Git 工作树 | [test-worktree.py](test-worktree.py) | 独立仓库验证工作树复用、回收和文件保护 |
| 节点安装包 | [打包](test-node-bundle.ps1) · [Linux 服务](test-node-systemd.sh) | 离线验证下载源、传输模式和独立挂载下的安装、启动与卸载 |
| 工程归属与选测 | [check-slnx-coverage.ps1](check-slnx-coverage.ps1) · [check-dependent-suites.ps1](check-dependent-suites.ps1) · [Invoke-ComponentSuite.ps1](Invoke-ComponentSuite.ps1) | 两份解文件的覆盖检查、传递依赖选测与专项 TRX 验证 |
| 合并基线 | [measure-consolidation-baseline.ps1](measure-consolidation-baseline.ps1) | 仅在冻结修订上按旧版清单采集离线 TRX，独立记录 Live 发现项 |
| 提交与文档门禁 | [check-round-gates.ps1](check-round-gates.ps1) · [check-staged-tests.ps1](check-staged-tests.ps1) · [run-gates.ps1](run-gates.ps1) · [脚本分组](Get-ScriptGateScope.ps1) · [套件](test-pudding-suite-gates.ps1) | 文档 Front Matter/链接/BOM、暂存变更定向单测、分引擎脚本检查与套件门禁 |
| 架构与引用门禁 | [引用方向](test-reference-direction-gate.ps1) · [分层变异](test-layer-gate-mutations.ps1) · [流水线状态](check-pipeline-state.cs) · [基础组件边界](test-foundation-component-boundaries.ps1) · [算子架构](test-operators-architecture-gates.ps1) | Source 全员分层、豁免只减不增、隔离变异构建。引用白名单或自定义检查另覆盖 MiniProject 以外工程 |
| 分布式节点验收 | [NodeRestartAcceptance.cs](NodeRestartAcceptance.cs) 在独立宿主内核对长命令续传、原操作重试与回退本机执行 |
| Desktop 与 Guardian 验收 | [test-pudding-guardian.ps1](test-pudding-guardian.ps1) · [test-pudding-guardian-exit.ps1](test-pudding-guardian-exit.ps1) · [test-pudding-desktop-launcher.ps1](test-pudding-desktop-launcher.ps1) | 隔离环境下验证启动、重启、回滚与退出回收 |
| 浏览器与桌面交互 | [BrowserDeliveryReview/](BrowserDeliveryReview/README.md) · [ComputerUseSmoke/](ComputerUseSmoke/) · [test-computer-use.ps1](test-computer-use.ps1) | 浏览器交付回归、WebView2 与 Computer Use 实测 |
| 浏览器扩展 | [test-browser-extension.mjs](test-browser-extension.mjs) | 由宿主测试启动隔离 Chromium，使用原版扩展和本机测试页 |
| 插件与公共 API 验收 | [test-pudding-tool-plugins.ps1](test-pudding-tool-plugins.ps1) · [test-plugin-agent-api.ps1](test-plugin-agent-api.ps1) · [test-operator-api.ps1](test-operator-api.ps1) · [test-model-evaluation-api.ps1](test-model-evaluation-api.ps1) | 可执行插件 Worker 隔离与公共 API 端到端验证 |
| 检索与存储运维 | [verify-retrieval-delivery.ps1](verify-retrieval-delivery.ps1) · [verify-fulltext-incremental-latency.ps1](verify-fulltext-incremental-latency.ps1) | 检索交付延迟验证、数据库 VACUUM 预检与安全换库 |
| ↳ | [verify-storage-vacuum-readiness.ps1](verify-storage-vacuum-readiness.ps1) · [swap-compacted-platform-db.ps1](swap-compacted-platform-db.ps1) | — |
| 内存对照 | [test-core-memory-budget.ps1](test-core-memory-budget.ps1) · [test-sqlite-page-cache.cs](test-sqlite-page-cache.cs) · [test-llm-tool-measurement.cs](test-llm-tool-measurement.cs) | 专用工作集、页缓存与长历史请求计量对照 |
| IO 与会话诊断 | [sample-host-io-shape.ps1](sample-host-io-shape.ps1) · [watch-read-io-anomaly.ps1](watch-read-io-anomaly.ps1) · [diagnose_session_logs.py](diagnose_session_logs.py) | 宿主读 IO 形态采样、异常捕获与会话日志排障 |
