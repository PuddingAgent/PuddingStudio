# PuddingStudio Docker Compose

目标目录为 `/raid10/docker/pudding`。仓库只存部署模板，密钥、业务数据和发布包留在服务器。详细操作见[运行手册](../../../Docs/13_runbooks/PuddingStudio-Linux-Core-Web.md)。

- [compose.yaml](compose.yaml) 定义 Core 与 Web 容器、回环端口和读写边界。
- [Dockerfile](build/Dockerfile) 使用 `build/release/` 下的 Linux x64 发布包，[健康检查](build/healthcheck.sh)请求就绪接口。
- [凭据单元](maintenance/pudding-credentials.service) 由宿主解封加密密钥，需在 Docker 启动前就绪。
- [重置脚本](maintenance/reset.sh) 显式确认后保留当前数据并恢复初始化快照。
- [迁移脚本](maintenance/transfer.sh) 调用[实例配置工具](../PuddingConfigTransfer/code_map.md)，在独立容器内预览、导入和验证加密配置包。
