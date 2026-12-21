using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using PuddingPipelinePolicy.Contracts;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineTrxReader
{
    public static PipelineTrxEvidence Read(Stream stream, IReadOnlyList<string> targets)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 * 1024
        });
        var root = XElement.Load(reader);
        var ns = root.Name.Namespace;
        if (root.Name.LocalName != "TestRun") throw new InvalidDataException("TRX 缺少 TestRun。");
        XElement Required(XElement parent, string name)
        {
            var elements = parent.Elements(ns + name).Take(2).ToArray();
            return elements.Length == 1 ? elements[0] : throw new InvalidDataException($"TRX 缺少 {name} 或包含重复节点。");
        }
        var summary = Required(root, "ResultSummary");
        if ((string?)summary.Attribute("outcome") is not ("Completed" or "Passed"))
            throw new InvalidDataException("TRX 未正常完成。");
        var counters = Required(summary, "Counters");
        int Count(string name) => int.TryParse((string?)counters.Attribute(name), NumberStyles.None,
            CultureInfo.InvariantCulture, out var count) ? count : throw new InvalidDataException($"TRX 缺少有效的 {name} 计数。");

        var executed = Count("executed");
        if (executed <= 0) throw new InvalidDataException("TRX 执行数为零，请核对测试筛选条件。");
        var passed = Count("passed");
        var failed = Count("failed");
        var total = Count("total");
        foreach (var name in new[] { "error", "timeout", "aborted", "inconclusive", "passedButRunAborted",
                     "notRunnable", "disconnected", "inProgress", "pending" })
            if (counters.Attribute(name) is not null && Count(name) != 0)
                throw new InvalidDataException($"TRX 存在异常计数 {name}。");

        var wanted = targets.ToHashSet(StringComparer.Ordinal);
        var hits = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;
        var successes = 0;
        foreach (var result in Required(root, "Results").Elements())
        {
            var name = (string?)result.Attribute("testName");
            if (result.Name != ns + "UnitTestResult" || string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("TRX 含无法核实的用例。");
            switch ((string?)result.Attribute("outcome"))
            {
                case "Passed":
                    successes++;
                    if (wanted.Contains(name)) hits.Add(name);
                    break;
                case "NotExecuted" or "Skipped":
                    if (wanted.Contains(name)) throw new InvalidDataException($"目标用例 {name} 被跳过。");
                    skipped++;
                    break;
                default:
                    throw new InvalidDataException($"用例 {name} 未通过。");
            }
        }
        // VSTest 会将 NotExecuted 明细计入 total，但 notExecuted 仍写 0。以逐例结论和总数为准。
        var notExecuted = counters.Attribute("notExecuted") is null ? 0 : Count("notExecuted");
        if (failed != 0 || passed != executed || successes != passed || total != successes + skipped
            || (notExecuted != 0 && notExecuted != skipped))
            throw new InvalidDataException("TRX 存在失败或计数与用例明细不符。");
        return new(executed, passed, failed, skipped, hits.ToArray());
    }
}
