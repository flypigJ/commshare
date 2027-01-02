using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HwCommShare.Independent.Protocol;

namespace HwCommShare.Independent;

public static class IndependentAuthentication
{
    public static async Task<Dictionary<string, object?>> RunAsync(IBrSessionTransport transport,
        LocalIdentity identity, IndependentBinding binding, CancellationToken cancellationToken, bool probeSession = false,
        bool negotiateCapability = false, string? captureRilDirectory = null, bool initializeRil = false,
        string? captureControlDirectory = null, bool setupNetwork = false, bool setupDataCall = false, bool probeP2pInterface = false, Func<AuthenticatedSessionContext, CancellationToken, Task<object>>? continuation = null, LocalP2pServiceProfile? p2pServices = null,
        Task<LocalP2pServiceProfile?>? preparingServices = null)
    {
        if (continuation is not null && (probeSession || probeP2pInterface || negotiateCapability || initializeRil || setupNetwork || setupDataCall))
            throw new ArgumentException("An authenticated continuation cannot share ownership with another probe.");
        if (binding.OwnDeviceId != identity.DeviceId) throw new InvalidDataException("Binding belongs to another local identity.");
        using var crypto = new HiChainPskEcV1Client(binding.OwnEd25519Seed, binding.PeerPublicKey,
            Encoding.UTF8.GetBytes(identity.DeviceId), binding.PeerAuthId, binding.GroupId, keyLength: 32,
            peerUserType: binding.PeerUserType);
        long authSequence = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & 0x7FFFFFFFFFFFFFFE;
        if (authSequence == 0) authSequence = 2;
        long connectionSequence = 0;
        var events = new List<object>();
        var report = new Dictionary<string, object?>
        {
            ["authenticated"] = false, ["hiChainVerified"] = false, ["nodeInfoVerified"] = false,
            ["closeAckReceived"] = false, ["events"] = events, ["outcome"] = "IdentityExchangePending"
        };
        string stage = "IdentityExchange";
        byte[] key = [];
        byte[] ownNodeInfoPayload = [];
        AuthenticationFrame? pendingNodeInfo = null;
        PeerNodeInfoClaims? claims = null;
        string? peerUuid = null, peerNetworkId = null;
        bool nodeInfoReceived = false, closeAckReceived = false;
        DateTimeOffset? successDrainUntil = null, referenceRetryAt = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var control = new BrControl();
        Task<ConnectionFrame>? read = null;
        long NextSequence() => connectionSequence += 2;
        async Task Write(ConnectionFrame frame) => await transport.WriteFrameAsync(frame, TimeSpan.FromSeconds(3), deadline.Token);
        async Task VerifyNodeInfo(AuthenticationFrame frame)
        {
            if (claims is null || nodeInfoReceived) throw new InvalidDataException("Unexpected peer NodeInfo.");
            if (frame.Flag != 0)
            {
                report["validationIssue"] = "unnegotiated-compression";
                throw new NotSupportedException("Compression was not mutually negotiated.");
            }
            byte[] plaintext = SoftBusSessionCipher.Decrypt(key, authSequence, frame.Payload);
            try
            {
                var validated = claims.Validate(plaintext, binding.PeerConnDeviceId);
                report["peerNodeInfoFieldNames"] = validated.FieldNames;
                report["peerNetworkIdPresent"] = validated.NetworkIdPresent;
                var jsonBytes = plaintext.AsMemory();
                if (jsonBytes.Span[^1] == 0) jsonBytes = jsonBytes[..^1];
                using (var nodeJson = JsonDocument.Parse(jsonBytes))
                    peerNetworkId = nodeJson.RootElement.TryGetProperty("NETWORK_ID", out var net) ? net.GetString() : null;
                nodeInfoReceived = true;
                report["nodeInfoVerified"] = true;
                await Write(AuthConversation.CreateCloseAck(authSequence, NextSequence()));
                report["closeAckSent"] = true;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        try
        {
            await Write(new ConnectionFrame(14, NextSequence(), 3, SoftBusFrames.EncodeAuthentication(
                new AuthenticationFrame(0xFFFF0003, 1, authSequence, 0, AuthConversation.CreateIdentityPayload(identity.DeviceId,identity.SoftBusUuid)))));
            while (events.Count < 64)
            {
                if (crypto.Authenticated && nodeInfoReceived && closeAckReceived)
                {
                    report["authenticated"] = true;
                    report["authenticatedAuthForm"] = 0;
                    report["outcome"] = "IndependentSoftBusAuthenticationCompleted";
                    if (continuation is not null)
                    {
                        if (peerUuid is null || peerNetworkId is null || ownNodeInfoPayload.Length == 0)
                            throw new InvalidDataException("Authenticated continuation context is incomplete.");
                        stage = "AuthenticatedContinuation";
                        report["continuation"] = await continuation(new AuthenticatedSessionContext(transport, identity,
                            binding.PeerConnDeviceId, peerUuid, peerNetworkId, authSequence, key, ownNodeInfoPayload,
                            control, referenceRetryAt), cancellationToken);
                        break;
                    }
                    if (probeP2pInterface)
                    {
                        stage = "P2pInterfaceProbe";
                        var probe = await WifiDirectInterfaceProbe.RunAsync(transport, key, authSequence, control,
                            referenceRetryAt, cancellationToken, captureControlDirectory);
                        report["p2pProbe"] = probe;
                        report["p2pProbeSucceeded"] = probe.Success;
                        break;
                    }
                    if (probeSession)
                    {
                        if (peerUuid is null || peerNetworkId is null) throw new InvalidDataException("Peer session identity is incomplete.");
                        // Authentication owns no outstanding reader here. The probe takes over this same authenticated connection.
                        stage = "SessionProbe";
                        var probe = await SessionProbe.RunAsync(transport, identity.DeviceId, identity.SoftBusUuid,
                            binding.PeerConnDeviceId, peerUuid, peerNetworkId, authSequence, key, cancellationToken, connectionControl: control, pendingReferenceRetryAt: referenceRetryAt,
                            negotiateCapability: negotiateCapability, captureRilDirectory: captureRilDirectory, initializeRil: initializeRil,
                            captureControlDirectory: captureControlDirectory, setupNetwork: setupNetwork, setupDataCall: setupDataCall);
                        report["sessionProbe"] = probe;
                        report["sessionProbeSucceeded"] = probe.Success;
                        break;
                    }
                    successDrainUntil ??= DateTimeOffset.UtcNow.AddMilliseconds(400);
                }
                read ??= transport.ReadFrameAsync(TimeSpan.FromSeconds(12), deadline.Token);
                if (successDrainUntil is not null || referenceRetryAt is not null)
                {
                    var tick = Task.Delay(100, deadline.Token);
                    var ready = await Task.WhenAny(read, tick);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (ready == tick)
                    {
                        if (successDrainUntil is not null && DateTimeOffset.UtcNow >= successDrainUntil) break;
                        if (referenceRetryAt is not null && DateTimeOffset.UtcNow >= referenceRetryAt)
                        {
                            await Write(control.CreateReferenceRetry());
                            referenceRetryAt = null;
                        }
                        continue;
                    }
                }
                var outer = await read; read = null;
                var entry = new Dictionary<string, object?> { ["module"] = outer.Module, ["bytes"] = outer.Payload.Length };
                events.Add(entry);
                if (outer.Module == BrControl.Module)
                {
                    var handled = control.Handle(outer);
                    entry["controlDisposition"] = handled.Disposition.ToString();
                    if (handled.Response is not null) await Write(handled.Response);
                    if (handled.Disposition == BrControlDisposition.ReferenceRetryRequired)
                        referenceRetryAt = DateTimeOffset.UtcNow + BrControl.ReferenceRetryDelay;
                    if (handled.Disposition is BrControlDisposition.Invalid or BrControlDisposition.Unsupported or BrControlDisposition.CloseRequested)
                    {
                        if (successDrainUntil is null) report["outcome"] = "BrControlStoppedAuthentication";
                        break;
                    }
                    continue;
                }
                if (outer.Module != 14) continue;
                var inner = SoftBusFrames.DecodeAuthentication(outer.Payload);
                entry["sequenceMatches"] = inner.Sequence == authSequence;
                if (inner.Sequence != authSequence) continue;
                var packet = AuthConversation.DecodeServerFrame(outer, authSequence);
                entry["kind"] = packet.Kind.ToString();
                entry["sha256"] = Program.Hash(inner.Payload);
                if (packet.Kind == AuthConversationKind.EncryptedDeviceInfo)
                {
                    if (key.Length == 0)
                    {
                        if (pendingNodeInfo is not null) throw new InvalidDataException("Multiple premature NodeInfo packets.");
                        pendingNodeInfo = inner;
                    }
                    else await VerifyNodeInfo(inner);
                    continue;
                }
                if (packet.Kind == AuthConversationKind.CloseAck)
                {
                    if (ownNodeInfoPayload.Length == 0 || closeAckReceived)
                        throw new InvalidDataException("Unexpected BR NodeInfo acknowledgement.");
                    closeAckReceived = true; report["closeAckReceived"] = true; continue;
                }
                if (packet.Kind is not (AuthConversationKind.DeviceIdentity or AuthConversationKind.HiChain))
                    throw new InvalidDataException("Unsupported authentication packet.");
                var content = inner.Payload.AsMemory();
                if (content.Length > 0 && content.Span[^1] == 0) content = content[..^1];
                using var document = packet.Kind == AuthConversationKind.DeviceIdentity
                    ? P2pAuthJson.Parse(inner.Payload) : JsonDocument.Parse(content);
                var root = document.RootElement;
                entry["jsonFieldNames"] = root.EnumerateObject().Select(property => property.Name).ToArray();
                if (root.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Object)
                {
                    entry["dataFieldNames"] = dataElement.EnumerateObject().Select(property => property.Name).ToArray();
                }
                if (packet.Kind == AuthConversationKind.DeviceIdentity)
                {
                    if (claims is not null || root.GetProperty("TECmd").GetString() != "retAuthInfo" ||
                        string.IsNullOrEmpty(root.GetProperty("TEData").GetString()))
                        throw new InvalidDataException("Invalid identity response.");
                    if (!string.Equals(root.GetProperty("TEDeviceId").GetString(), binding.PeerConnDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        report["outcome"] = "PeerIdentityMismatch";
                        break;
                    }
                    claims = new PeerNodeInfoClaims(root);
                    peerUuid = root.GetProperty("TEData").GetString();
                    report["peerAuthVersion"] = claims.AuthVersion;
                    // Retain the diagnostic field used by v1.0's short report.
                    report["peerRequiresCertificates"] = claims.RequestsLocalCertificate;
                    report["pairedPeerIdentityMatches"] = true;
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.CreateAuthRequest()));
                    stage = "HiChainServerChallenge";
                    report["outcome"] = "HiChainProofPending";
                    continue;
                }
                if (claims is null) throw new InvalidDataException("HiChain preceded identity exchange.");
                if (root.TryGetProperty("message", out var number)) entry["message"] = number.GetInt32();
                if (root.TryGetProperty("authForm", out var form)) entry["authForm"] = form.GetInt32();
                if (root.TryGetProperty("step", out var stepElem) && stepElem.ValueKind == JsonValueKind.Number && stepElem.TryGetInt32(out int stepVal))
                    entry["step"] = stepVal;
                var hasPayload = root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object;
                if ((hasPayload && payload.TryGetProperty("errorCode", out var error)) || root.TryGetProperty("errorCode", out error))
                {
                    report["peerErrorCode"] = error.GetInt32();
                    report["outcome"] = error.GetInt32() == 16387 ? "UnsupportedPeerValidationRequirement" : "PhoneRejectedReauthentication";
                    break;
                }
                if (hasPayload)
                {
                    entry["payloadFields"] = payload.EnumerateObject().Select(property => property.Name).ToArray();
                    if (payload.TryGetProperty("version", out var version)) entry["protocolVersion"] = version.Clone();
                }
                if (stage == "HiChainServerChallenge")
                {
                    await Write(AuthConversation.CreateHiChain(authSequence, NextSequence(), crypto.ProcessServerResponse(root)));
                    stage = "HiChainServerProof";
                }
                else if (stage == "HiChainServerProof")
                {
                    key = crypto.VerifyServerConfirm(root);
                    report["hiChainVerified"] = true;
                    report["sessionKeyLength"] = key.Length;
                    stage = "EncryptedNodeInfo";
                    ulong? localRadio = transport.LocalBluetoothAddress;
                    report["localRadioAddressAvailable"] = localRadio.HasValue;
                    // Only NodeInfo needs the actual listening endpoints. Do not
                    // serialize the identity/challenge round trips behind Wi-Fi.
                    if (preparingServices is not null)
                        p2pServices = await preparingServices.WaitAsync(deadline.Token);
                    var ownInfo = BrNodeInfoCodec.CreateOwnNodeInfo(identity.DeviceId, ownBluetoothAddress: localRadio, p2pServices: p2pServices);
                    ownNodeInfoPayload = ownInfo.Payload;
                    await Write(AuthConversation.CreateEncryptedDeviceInfo(authSequence, NextSequence(),
                        SoftBusSessionCipher.Encrypt(key, authSequence, ownInfo.Payload)));
                    report["ownNodeInfoSent"] = true;
                    if (pendingNodeInfo is not null)
                    {
                        await VerifyNodeInfo(pendingNodeInfo);
                        pendingNodeInfo = null;
                    }
                }
                else throw new InvalidDataException("Unexpected HiChain message.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { report["outcome"] = stage == "AuthenticatedContinuation" ? "ContinuationDeadline" : "AuthenticationDeadline"; }
        catch (TimeoutException) { report["outcome"] = stage == "AuthenticatedContinuation" ? "ContinuationDeadline" : "AuthenticationDeadline"; }
        catch (EndOfStreamException) { if (successDrainUntil is null) report["outcome"] = "PeerClosed"; }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException or JsonException or
            KeyNotFoundException or FormatException or InvalidOperationException or NotSupportedException)
        {
            report["outcome"] = stage == "AuthenticatedContinuation" ? "AuthenticatedContinuationFailed" : exception is NotSupportedException ? "UnsupportedPeerValidationRequirement" : "AuthenticationValidationFailed";
            if (exception is UnsupportedDeviceAttestationException) report["validationIssue"] = "peer-certificate-chain";
            report["errorType"] = exception.GetType().Name;
        }
        finally
        {
            deadline.Cancel();
            if (read is not null) { try { await read; } catch { } }
            CryptographicOperations.ZeroMemory(key);
        }
        if (nodeInfoReceived && !closeAckReceived && report["outcome"] is "PeerClosed" or "AuthenticationDeadline")
            report["validationIssue"] = "missing-peer-ack";
        report["lastStage"] = stage;
        return report;
    }
}
