using Google.Protobuf;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Protocol.Tests;

[Trait("Component", "PuddingNode.Protocol")]
public sealed class ProtocolTests
{
    [Fact]
    public void ToolDeclarationsPreserveV1AndEgressTags()
    {
        Assert.Equal(5, Hello.SupportedToolsFieldNumber);
        Assert.Equal(6, Hello.ToolProtocolVersionFieldNumber);
        Assert.Equal(3, CapabilitiesSnapshot.SupportedToolsFieldNumber);
        Assert.Equal(8, OperationReceipt.EgressDenialsFieldNumber);
        Assert.Equal(9, OperationReceipt.OmittedDenialsFieldNumber);
        Assert.Equal(10, OperationReceipt.ErrorDetailFieldNumber);
        var old = Hello.Parser.ParseFrom(new byte[] { 8, 1 });
        Assert.Equal(0u, old.ToolProtocolVersion);
        Assert.Empty(old.SupportedTools);
        old.ToolProtocolVersion = NodeTools.Version;
        old.SupportedTools.Add(NodeTools.Baseline);
        old.ProbeKeys.Add("shell.sh");
        Assert.Equal(old, Hello.Parser.ParseFrom(old.ToByteArray()));
        var receipt = OperationReceipt.Parser.ParseFrom(new byte[] { 66, 2, 40, 3, 72, 1 });
        Assert.Equal(3u, Assert.Single(receipt.EgressDenials).Count);
        Assert.Equal(1u, receipt.OmittedDenials);
        receipt.ErrorDetail = "bounded";
        Assert.Equal(receipt, OperationReceipt.Parser.ParseFrom(receipt.ToByteArray()));
    }

    [Fact]
    public void JoinAllowsMissingCsrAndKeepsExistingCertificateTag()
    {
        var request = new JoinRequest { Token = ByteString.CopyFrom(new byte[32]), HardwareFingerprint = "device" };
        Assert.Empty(JoinRequest.Parser.ParseFrom(request.ToByteArray()).CsrDer);
        Assert.Equal(2, JoinRequest.CsrDerFieldNumber);
        Assert.Equal(1, CertificateReply.CertificateDerFieldNumber);
        Assert.Equal(2, CertificateReply.NodeTokenFieldNumber);
        var legacy = CertificateReply.Parser.ParseFrom(new byte[] { 0x0a, 1, 42 });
        Assert.Equal(42, legacy.CertificateDer[0]);
        Assert.Empty(legacy.NodeToken);
    }

    [Fact]
    public void OnlyNodeInitiatesDuplexStreamAndHelloCannotAssertIdentity()
    {
        var connect = NodeChannel.Descriptor.FindMethodByName("Connect");
        Assert.True(connect.IsClientStreaming && connect.IsServerStreaming);
        Assert.Equal(NodeFrame.Descriptor, connect.InputType);
        Assert.Equal(ControlFrame.Descriptor, connect.OutputType);
        Assert.Null(Hello.Descriptor.FindFieldByName("node_id"));
    }

    [Fact]
    public void LegacyV1DoesNotOptInAndFullDiskDiffersFromMissingSample()
    {
        Assert.False(Hello.Parser.ParseFrom(new byte[] { 8, 1 }).SupportsProbes);
        var beat = Heartbeat.Parser.ParseFrom(new byte[] { 16, 2 });
        Assert.Equal(2u, beat.ActiveRuns);
        Assert.Null(beat.Metrics);
        beat.Metrics = new() { DiskFreeBytes = 0 };
        var metrics = Heartbeat.Parser.ParseFrom(beat.ToByteArray()).Metrics;
        Assert.True(metrics.HasDiskFreeBytes);
        Assert.False(metrics.HasRootDiskFreeBytes);
    }

    [Fact]
    public void NodeFramesKeepCursorExitZeroAndGeneration()
    {
        NodeFrame[] frames =
        [
            new() { Hello = new() { Version = 1, ActiveOrRecentOps = { new OperationSummary { LastSeq = 13 } } } },
            new() { Heartbeat = new() { ActiveLeases = { new Lease { LeaseId = "lease" } } } },
            new() { Output = new() { OpId = "op", Seq = 12, Kind = OutputKind.Stdout, Data = ByteString.CopyFromUtf8("输出") } },
            new() { Receipt = new() { OpId = "op", Status = Status.Completed, ExitCode = 0, LastSeq = 12 } },
            new() { Degraded = new() { Key = "cap.gpu" } },
            new() { Pong = new() { Seq = 8 } },
            new() { Capabilities = new() { Seq = 9, Facts = { new Capability { Key = "git", Value = "true" } } } }
        ];
        foreach (var frame in frames)
        {
            frame.Generation = ulong.MaxValue;
            Assert.Equal(frame, NodeFrame.Parser.ParseFrom(frame.ToByteArray()));
        }
        Assert.True(frames[3].Receipt.HasExitCode);
        Assert.False(new OperationReceipt().HasExitCode);
    }

    [Fact]
    public void ControlFramesRoundTripAndKeepOneOfExclusive()
    {
        ControlFrame[] frames =
        [
            new() { HelloAck = new() { MaxInFlightOps = 32 } },
            new() { Execute = new() { OpId = "op", Payload = new ToolCall { Tool = "read_file" }.ToByteString() } },
            new() { Resume = new() { OpId = "op", AfterSeq = 10 } },
            new() { Ack = new() { OpId = "op", FinalReceipt = true } },
            new() { Lease = new() { Fenced = true } },
            new() { Cancel = new() { OpId = "op" } },
            new() { Ping = new() { Seq = 8 } },
            new() { Reprobe = new() { Seq = 9 } }
        ];
        foreach (var frame in frames)
            Assert.Equal(frame, ControlFrame.Parser.ParseFrom(frame.ToByteArray()));
        frames[1].Cancel = new() { OpId = "op" };
        Assert.Null(frames[1].Execute);
    }
}
