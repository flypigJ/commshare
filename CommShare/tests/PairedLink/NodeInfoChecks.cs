using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HwCommShare.Independent;
using HwCommShare.Independent.Protocol;

internal static class NodeInfoChecks
{
    private enum Case { Ordinary, Request, BadAccount, Certificate, NoAck, Rejected, EarlyAck, Compression }

    internal static byte[] Identity(string deviceId, string uuid, bool request)
    {
        static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            TECmd = "retAuthInfo", TEData = uuid, TEDeviceId = deviceId,
            authVersion = 3, USERID = 100, IS_NEED_PACK_CERT = request,
            UDID_SHORT_HASH = Hash(deviceId)[..16], accountHash = Hash("12345")
        });
    }

    internal static byte[] Node(string deviceId, bool badAccount = false, bool certificate = false)
    {
        var node = new Dictionary<string, object>
        {
            ["CODE"] = 5, ["DEVICE_UDID"] = deviceId, ["NETWORK_ID"] = new string('e', 64),
            ["authVersion"] = 3, ["USERID"] = 100, ["ACCOUNT_ID"] = badAccount ? 12346 : 12345
        };
        if (certificate) node["ATTEST_CERTS"] = "invalid";
        return JsonSerializer.SerializeToUtf8Bytes(node);
    }

    internal static async Task RunAsync(LocalIdentity own, IndependentBinding binding, byte[] peerSeed)
    {
        foreach (var scenario in Enum.GetValues<Case>())
        {
            using var phone = new Phone(binding, peerSeed, scenario);
            bool entered = false;
            bool expected = scenario is Case.Ordinary or Case.Request;
            var report = await IndependentAuthentication.RunAsync(phone, own, binding, CancellationToken.None,
                continuation: (_, _) => Task.FromResult<object>(entered = true));
            if (entered != expected || !Equals(report["authenticated"], expected) ||
                !Equals(report["peerRequiresCertificates"], scenario != Case.Ordinary))
                throw new Exception($"BR {scenario}: {report["outcome"]} at {report["lastStage"]}, " +
                    $"verified={report["hiChainVerified"]}, node={report["nodeInfoVerified"]}, ack={report["closeAckReceived"]}");
            if (expected && !(phone.ReceivedAck && report["hiChainVerified"] is true &&
                report["nodeInfoVerified"] is true && report["closeAckReceived"] is true))
                throw new Exception("BR completed without mutual proof and NodeInfo confirmation.");
            if (scenario is Case.BadAccount or Case.Certificate && (report["nodeInfoVerified"] is true || phone.ReceivedAck))
                throw new Exception($"Unexpected NodeInfo acceptance for {scenario}.");
            if (scenario == Case.Rejected && !Equals(report["peerErrorCode"], 16387))
                throw new Exception("Phone rejection was lost.");
            if (scenario == Case.Compression && report["validationIssue"] is not "unnegotiated-compression")
                throw new Exception("Unnegotiated compression was misdiagnosed.");
            if (scenario == Case.Certificate && report["validationIssue"] is not "peer-certificate-chain")
                throw new Exception("Unsupported attestation was misdiagnosed.");
            if (scenario == Case.NoAck && report["validationIssue"] is not "missing-peer-ack")
                throw new Exception("Missing phone confirmation was misdiagnosed.");
        }
        Console.WriteLine("Paired BR authVersion=3 NodeInfo and peer confirmation checks passed");
        await CheckP2pClientAsync(own, binding, peerSeed);
    }

    // The phone can be the TCP server after BR authentication. Exercise the same request on that path.
    private static async Task CheckP2pClientAsync(LocalIdentity own, IndependentBinding binding, byte[] peerSeed)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var phone = new Phone(binding, peerSeed, Case.Request);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var pc = new TcpClient();
        await pc.ConnectAsync((IPEndPoint)listener.LocalEndpoint, stop.Token);
        using var remote = await listener.AcceptTcpClientAsync(stop.Token);
        var stream = remote.GetStream();
        var client = P2pTcpAuthenticationClient.RunAsync(pc.GetStream(), own, binding, new string('c', 64),
            BrNodeInfoCodec.CreateOwnNodeInfo(own.DeviceId).Payload, IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2"),
            "02:00:00:00:00:01", "02:00:00:00:00:02", stop.Token);
        while (!phone.ReceivedAck)
        {
            var frame = await P2pTcpAuthenticationServer.ReadAsync(stream, stop.Token);
            await phone.WriteFrameAsync(frame, TimeSpan.FromSeconds(2), stop.Token);
            while (phone.TryRead(out var response))
                await P2pTcpAuthenticationServer.WriteAsync(stream, response, stop.Token);
        }
        if (await client is not { Authenticated: true, LinkHandshakeWritten: true })
            throw new Exception("Paired P2P client did not complete a mutually accepted PC profile.");
        Console.WriteLine("Paired P2P client authVersion=3 NodeInfo checks passed");
    }

    // Use the production responder with synthetic pairing material. Only the radio and phone policy are simulated.
    private sealed class Phone(IndependentBinding binding, byte[] peerSeed, Case scenario) : IBrSessionTransport, IDisposable
    {
        private readonly HiChainPskEcV1Server server = new(peerSeed, binding.OwnPublicKey, binding.PeerAuthId,
            Encoding.UTF8.GetBytes(binding.OwnDeviceId), binding.GroupId);
        private readonly Queue<ConnectionFrame> incoming = new();
        private byte[] key = [];
        private long sequence = 1;
        public bool ReceivedAck { get; private set; }
        public ulong? LocalBluetoothAddress => null;
        public RfcommReadStatistics GetReadStatistics() => throw new NotSupportedException();
        public RfcommWriteStatistics GetWriteStatistics() => throw new NotSupportedException();
        public Task<ConnectionFrame> ReadSessionFrameAsync(TimeSpan timeout, CancellationToken token) => throw new NotSupportedException();
        internal bool TryRead(out ConnectionFrame frame) => incoming.TryDequeue(out frame!);
        public Task<ConnectionFrame> ReadFrameAsync(TimeSpan timeout, CancellationToken token) =>
            Task.FromResult(TryRead(out var next) ? next : throw new EndOfStreamException());

        public Task WriteFrameAsync(ConnectionFrame frame, TimeSpan timeout, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var sent = SoftBusFrames.DecodeAuthentication(frame.Payload);
            void Reply(uint type, int module, byte[] payload, int flag = 0)
            {
                var auth = new AuthenticationFrame(type, module, sent.Sequence, flag, payload);
                incoming.Enqueue(new(14, sequence, 3, SoftBusFrames.EncodeAuthentication(auth)));
                sequence += 2;
            }
            switch (sent.DataType)
            {
                case AuthConversation.DeviceIdentityDataType:
                    Reply(sent.DataType, 1, Identity(binding.PeerConnDeviceId, new string('c', 64), scenario != Case.Ordinary));
                    if (scenario == Case.EarlyAck) Reply(AuthConversation.CloseAckDataType, 0, [0]);
                    break;
                case AuthConversation.HiChainDataType:
                    var json = sent.Payload.AsSpan();
                    if (json[^1] == 0) json = json[..^1];
                    var request = JsonSerializer.Deserialize<JsonElement>(json);
                    if (request.GetProperty("message").GetInt32() == 0x11)
                        Reply(sent.DataType, 3, server.ProcessClientRequest(request));
                    else
                    {
                        var response = server.ProcessClientConfirm(request);
                        key = response.SessionKey;
                        Reply(sent.DataType, 3, response.Confirm);
                    }
                    break;
                case AuthConversation.DeviceInfoDataType:
                    var ownNode = SoftBusSessionCipher.Decrypt(key, sent.Sequence, sent.Payload);
                    try
                    {
                        var fields = BrNodeInfoCodec.ValidatePeerNodeInfo(ownNode, binding.OwnDeviceId).FieldNames;
                        if (fields.Any(f => f.EndsWith("_CERTS", StringComparison.Ordinal)))
                            throw new Exception("Unexpected device attestation in a plain PC profile.");
                    }
                    finally { CryptographicOperations.ZeroMemory(ownNode); }
                    if (scenario == Case.Rejected)
                    {
                        Reply(AuthConversation.HiChainDataType, 3, "{\"errorCode\":16387}"u8.ToArray());
                        break;
                    }
                    var node = Node(binding.PeerConnDeviceId, scenario == Case.BadAccount, scenario == Case.Certificate);
                    Reply(sent.DataType, 5, SoftBusSessionCipher.Encrypt(key, sent.Sequence, node), scenario == Case.Compression ? 1 : 0);
                    if (scenario is not (Case.NoAck or Case.EarlyAck)) Reply(AuthConversation.CloseAckDataType, 0, [0]);
                    break;
                case AuthConversation.CloseAckDataType:
                    ReceivedAck = true;
                    break;
                default: throw new Exception("Unexpected BR packet.");
            }
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            server.Dispose();
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
