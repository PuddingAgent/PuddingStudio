using Google.Protobuf;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Protocol.Tests;

[Trait("Component", "PuddingNode.Protocol")]
public sealed class ProtocolTests
{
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
    public void NodeFramesKeepCursorExitZeroAndGeneration()
    {
        NodeFrame[] frames =
        [
            new() { Hello = new() { Version = 1, ActiveOrRecentOps = { new OperationSummary { LastSeq = 13 } } } },
            new() { Heartbeat = new() { ActiveLeases = { new Lease { LeaseId = "lease" } } } },
            new() { Output = new() { OpId = "op", Seq = 12, Kind = OutputKind.Stdout, Data = ByteString.CopyFromUtf8("输出") } },
            new() { Receipt = new() { OpId = "op", Status = Status.Completed, ExitCode = 0, LastSeq = 12 } },
            new() { Degraded = new() { Key = "cap.gpu" } }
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
            new() { Cancel = new() { OpId = "op" } }
        ];
        foreach (var frame in frames)
            Assert.Equal(frame, ControlFrame.Parser.ParseFrom(frame.ToByteArray()));
        frames[1].Cancel = new() { OpId = "op" };
        Assert.Null(frames[1].Execute);
    }
}
