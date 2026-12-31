using Microsoft.Data.Sqlite;
using PuddingCode.Configuration;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingHost.Storage;

public static class PlatformCompactionCommand
{
    public static string? Build(string root)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "PuddingAgent.exe");
        if (!File.Exists(exe) || !Path.IsPathFullyQualified(root)) return null;
        // PowerShell 也将弯引号解释为定界符。只生成可安全逐字粘贴的本机命令。
        if ((exe + root).IndexOfAny(['\r', '\n', '\u2018', '\u2019', '\u201a', '\u201b']) >= 0) return null;
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        return $"& {Quote(exe)} --compact-platform {Quote(root)}";
    }

    public static int Run(string[] args)
    {
        if (args.Length != 2 || args[0] is not ("--compact-platform" or "--compact-memory")
            || !Path.IsPathFullyQualified(args[1]) || !Directory.Exists(args[1]))
        {
            Console.Error.WriteLine("用法：PuddingAgent.exe --compact-platform 或 --compact-memory，后接数据目录完整路径。");
            return 2;
        }

        try
        {
            var paths = new PuddingDataPaths { DataRoot = args[1] };
            var memory = args[0] == "--compact-memory";
            var database = memory ? OfflinePlatformCompactor.DatabaseKind.Memory : OfflinePlatformCompactor.DatabaseKind.Platform;
            var name = memory ? "记忆库" : "平台库";
            var plan = OfflinePlatformCompactor.Inspect(paths, database);
            Console.WriteLine($"{name} {paths.DatabasesRoot}，库内空闲约 {plan.FreePageBytes / 1048576d:N1} MB。");
            if (!plan.RequiresCompaction) return 0;
            if (plan.AvailableBytes < plan.RequiredBytes) throw new IOException("临时空间不足，请先清理磁盘。");
            Console.WriteLine("请先在运行中心停止服务。请输入已有的私有备份目录完整路径，推荐使用其他磁盘。");
            var backup = Console.ReadLine()?.Trim().Trim('"');
            if (string.IsNullOrEmpty(backup)) return 2;
            Console.WriteLine($"将保留独立备份并压缩{name}、开启增量回收，期间无法使用服务。输入 COMPACT 确认，其他输入取消。");
            if (Console.ReadLine() != "COMPACT") return 2;
            var result = OfflinePlatformCompactor.Compact(paths, backup, Console.WriteLine, database);
            Console.WriteLine($"校验通过，增量回收已开启。主文件由 {result.BeforeBytes / 1048576d:N1} MB 变为 {result.AfterBytes / 1048576d:N1} MB（不含备份）。");
            Console.WriteLine($"备份已保留在 {result.BackupPath}。请在运行中心启动服务。");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or SqliteException or ArgumentException)
        {
            Console.Error.WriteLine("未能完成压缩。请检查服务是否停止、磁盘空间和目录权限，保留已生成的备份。");
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
