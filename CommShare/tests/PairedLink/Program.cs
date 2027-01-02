using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HwCommShare.Independent;
using HwCommShare.Independent.Protocol;
using Org.BouncyCastle.Math.EC.Rfc8032;

var query = new InterfaceQuery(CancellationToken.None);
if (query.ShouldRepeat(false)) throw new Exception("Unexpected immediate query repeat.");
using (var stop = new CancellationTokenSource())
{
    var stopped = new InterfaceQuery(stop.Token);
    stop.Cancel();
    try { stopped.ShouldRepeat(false); throw new Exception("Query ignored stop."); }
    catch (OperationCanceledException) { }
}
await query.NextWake;
if (query.ShouldRepeat(true) || !query.ShouldRepeat(false) || query.ShouldRepeat(false))
    throw new Exception("Only one unanswered query may be repeated.");
await query.NextWake;
try { query.ShouldRepeat(false); throw new Exception("Missing query deadline."); }
catch (TimeoutException) { }

string localId = new('a', 64);
var networkId = BrNodeInfoCodec.CreateOwnNodeInfo(localId).NetworkId;
if (BrNodeInfoCodec.CreateOwnNodeInfo(localId).NetworkId != networkId ||
    BrNodeInfoCodec.CreateOwnNodeInfo(new string('b', 64)).NetworkId == networkId)
    throw new Exception("Local network identity changed on reconnect or leaked between identities.");
var join = new PhoneJoin();
var waiting = join.WaitAsync(CancellationToken.None);
if (waiting.IsCompleted) throw new Exception("Sharing started before the phone confirmed its link.");
join.Confirm();
await waiting;
join.Confirm();
await join.WaitAsync(CancellationToken.None);
using (var cancel = new CancellationTokenSource())
{
    var pending = new PhoneJoin().WaitAsync(cancel.Token);
    cancel.Cancel();
    try { await pending; throw new Exception("Phone join ignored cancellation."); }
    catch (OperationCanceledException) { }
}

// Check the consistency of the peer identity exchange and its encrypted NodeInfo.
string peerId = new('d', 64);
string udidShort = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(peerId)).AsSpan(0, 8)).ToLowerInvariant();
long synthAccount = 898012345678L;
string synthAccountHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(synthAccount.ToString()))).ToLowerInvariant();
byte[] v3Node = JsonSerializer.SerializeToUtf8Bytes(new
{
    CODE = 5, DEVICE_UDID = peerId, NETWORK_ID = new string('e', 64),
    authVersion = 3, USERID = 100, ACCOUNT_ID = synthAccount
});
var validatedV3 = BrNodeInfoCodec.ValidatePeerNodeInfo(v3Node, peerId, 3, 100, false, udidShort, synthAccountHash);
if (!validatedV3.DeviceIdMatches || !validatedV3.NetworkIdPresent || validatedV3.AuthVersion != 3)
    throw new Exception("authVersion 3 NodeInfo validation failed.");
try
{
    BrNodeInfoCodec.ValidatePeerNodeInfo(v3Node, peerId, 3, 100, true, udidShort, synthAccountHash);
    throw new Exception("A local requirement for verified device attestation must fail closed.");
}
catch (NotSupportedException) { }

// Exercise the real TCP responder with synthetic local identities and no radio.
await Exchange("old", "current");
await Exchange("current", null);
await Exchange("old", null);
await Exchange("old", "old");
await Exchange("current", null, wrongKey: true);
Console.WriteLine("Paired link checks passed");

static async Task Exchange(string first, string? next, bool wrongKey = false)
{
    var own = new LocalIdentity(1, new string('A', 64), Guid.NewGuid().ToString(), DateTimeOffset.UtcNow);
    string peer = new('B', 64), uuid = new('c', 64);
    byte[] ownSeed = RandomNumberGenerator.GetBytes(32), peerSeed = RandomNumberGenerator.GetBytes(32);
    byte[] ownKey = new byte[32], peerKey = new byte[32];
    Ed25519.GeneratePublicKey(ownSeed, 0, ownKey, 0);
    Ed25519.GeneratePublicKey(peerSeed, 0, peerKey, 0);
    var binding = new IndependentBinding(1, IndependentBindingStore.EcSpekeProtocol, "current", "test", "owner",
        own.DeviceId, ownSeed, ownKey, Encoding.UTF8.GetBytes(peer), peerKey, 0, peer, DateTimeOffset.UtcNow);
    if (first == "current" && !wrongKey)
        await NodeInfoChecks.RunAsync(own, binding, peerSeed);
    using var time = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var client = new TcpClient();
    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, time.Token);
    using var server = await listener.AcceptTcpClientAsync(time.Token);
    bool continued = false;
    var result = P2pTcpAuthenticationServer.RunAsync(server.GetStream(), own, binding, uuid,
        BrNodeInfoCodec.CreateOwnNodeInfo(own.DeviceId).Payload, time.Token, continuation: async (context, token) =>
        {
            if (first == "current" && !wrongKey) await LinkReuseChecks.RunAsync(context, token);
            continued = true;
            return true;
        });
    var stream = client.GetStream();
    const long seq = 2;
    long outer = 0;
    Task Send(uint type, int module, byte[] bytes) => P2pTcpAuthenticationServer.WriteAsync(stream,
        new(14, outer += 2, 3, SoftBusFrames.EncodeAuthentication(new(type, module, seq, 0, bytes))), time.Token);
    async Task<AuthenticationFrame> Receive()
    {
        var read = P2pTcpAuthenticationServer.ReadAsync(stream, time.Token);
        if (await Task.WhenAny(read, result) == result && !read.IsCompleted)
            throw new Exception("Responder stopped: " + JsonSerializer.Serialize((await result).Events));
        return SoftBusFrames.DecodeAuthentication((await read).Payload);
    }
    JsonElement Decode(byte[] payload) => JsonSerializer.Deserialize<JsonElement>(payload.AsSpan(0, payload.Length - 1));
    async Task CheckDeclined(int form)
    {
        var reply = Decode((await Receive()).Payload);
        if (reply.GetProperty("groupErrorMsg").GetInt32() != 0x8080 || reply.GetProperty("authForm").GetInt32() != form)
            throw new Exception("Unexpected group response");
    }
    bool requestsCertificate = first == "current";
    await Send(AuthConversation.DeviceIdentityDataType, 1, requestsCertificate
        ? NodeInfoChecks.Identity(peer, uuid, true)
        : JsonSerializer.SerializeToUtf8Bytes(new { TECmd = "retAuthInfo", TEData = uuid, TEDeviceId = peer }));
    await Receive();
    await Send(AuthConversation.HiChainDataType, 3, JsonSerializer.SerializeToUtf8Bytes(new { authForm = 1, step = 0, alternative = first }));
    await CheckDeclined(1);
    if (first == "old")
    {
        using var stale = new HiChainPskEcV1Client(peerSeed, binding.OwnPublicKey, binding.PeerAuthId,
            Encoding.UTF8.GetBytes(own.DeviceId), "old");
        var request = Decode(stale.CreateAuthRequest());
        var fields = request.EnumerateObject().ToDictionary(x => x.Name, x => x.Value);
        if (next != null) fields["alternative"] = JsonSerializer.SerializeToElement(next);
        await Send(AuthConversation.HiChainDataType, 3, JsonSerializer.SerializeToUtf8Bytes(fields));
        if (next != "current")
        {
            if ((await result).Authenticated || continued) throw new Exception("Stale group accepted");
            return;
        }
        await CheckDeclined(0);
    }
    using var fresh = new HiChainPskEcV1Client(wrongKey ? RandomNumberGenerator.GetBytes(32) : peerSeed,
        binding.OwnPublicKey, binding.PeerAuthId, Encoding.UTF8.GetBytes(own.DeviceId), binding.GroupId, keyLength: 32);
    await Send(AuthConversation.HiChainDataType, 3, fresh.CreateAuthRequest());
    await Send(AuthConversation.HiChainDataType, 3, fresh.ProcessServerResponse(Decode((await Receive()).Payload)));
    if (wrongKey)
    {
        var failed = await result;
        if (!failed.ProofFailed || failed.Authenticated || continued) throw new Exception("Wrong peer key accepted");
        return;
    }
    byte[] key = fresh.VerifyServerConfirm(Decode((await Receive()).Payload));
    var node = await Receive();
    BrNodeInfoCodec.ValidatePeerNodeInfo(SoftBusSessionCipher.Decrypt(key, seq, node.Payload), own.DeviceId);
    byte[] peerNode = requestsCertificate ? NodeInfoChecks.Node(peer) : BrNodeInfoCodec.CreateOwnNodeInfo(peer).Payload;
    await Send(AuthConversation.DeviceInfoDataType, 5, SoftBusSessionCipher.Encrypt(key, seq, peerNode));
    await Receive();
    await Send(AuthConversation.CloseAckDataType, 0, [0]);
    await Send(WifiDirectNegotiation.ConnectionDataType, 15, SoftBusSessionCipher.Encrypt(key, seq,
        JsonSerializer.SerializeToUtf8Bytes(new { KEY_COMMAND_TYPE = 13, KEY_MAC = "02:00:00:00:00:02", KEY_IP = "192.0.2.2" })));
    CryptographicOperations.ZeroMemory(key);
    if (await result is not { Authenticated: true, LinkHandshakeReceived: true } || !continued)
        throw new Exception("Current binding did not complete authentication");
}
