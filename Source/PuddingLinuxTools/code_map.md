# PuddingLinuxTools

Linux 系统工具适配器。只引用 BCL，工程禁止反向依赖产品程序集。

- [LinuxGrep.cs](LinuxGrep.cs) 实现 GNU grep 筛选。[宿主适配器](../PuddingHost/Tools/LinuxLiteralFileFilter.cs) 仅在 Linux 注册到 [Runtime 筛选接口](../PuddingRuntime/Services/Search/ILiteralFileFilter.cs)。调用方确定路径及扫描预算，适配器只筛选已准入文件，不遍历目录。
- 返回空集合表示无候选，返回 null 表示改用托管扫描。取消向上传播。
