using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MuseTablet.Muse;
using MuseTablet.Protocol;
using SkiaSharp;
using Xunit;

namespace MuseTablet.Tests;

public sealed class MuseProtocolAndClientTests
{
    // -------------------------------------------------------------------------
    // 1. X25519 (RFC 7748 Section 6.1 test vectors + low-order point rejection)
    // -------------------------------------------------------------------------

    [Fact]
    public void X25519_Rfc7748_Vector1_And_Vector2_MatchExactHex()
    {
        // RFC 7748 Section 6.1, test vector 1
        byte[] s1 = Convert.FromHexString("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4");
        byte[] u1 = Convert.FromHexString("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c");
        byte[] expected1 = Convert.FromHexString("c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552");

        Assert.Equal(expected1, X25519.ScalarMult(s1, u1));

        // RFC 7748 Section 6.1, test vector 2
        byte[] s2 = Convert.FromHexString("4b66e9d4d1b4673c5ad22691957d6af5c11b6421e0ea01d42ca4169e7918ba0d");
        byte[] u2 = Convert.FromHexString("e5210f12786811d3f4b7959d0538ae2c31dbe7106fc03c3efc4cd549c715a493");
        byte[] expected2 = Convert.FromHexString("95cbde9476e8907d7aade45cb4b873f88b595a68799fa152e6f8f7647aac7957");

        Assert.Equal(expected2, X25519.ScalarMult(s2, u2));
    }

    [Fact]
    public void X25519_DiffieHellman_Symmetric_And_RejectsAllZeroPoint()
    {
        var alice = X25519.GenerateKeyPair();
        var bob = X25519.GenerateKeyPair();

        byte[] sharedA = X25519.DiffieHellman(alice.PrivateKey, bob.PublicKey);
        byte[] sharedB = X25519.DiffieHellman(bob.PrivateKey, alice.PublicKey);

        Assert.Equal(32, sharedA.Length);
        Assert.Equal(sharedA, sharedB);

        byte[] lowOrderZero = new byte[32];
        Assert.Throws<NoiseProtocolException>(() => X25519.DiffieHellman(alice.PrivateKey, lowOrderZero));
    }

    // -------------------------------------------------------------------------
    // 2. Noise_XX_25519_AESGCM_SHA256 handshake & AEAD transport
    // -------------------------------------------------------------------------

    [Fact]
    public void NoiseXX_Handshake_And_BidirectionalAead_Succeeds_And_DetectsTampering()
    {
        byte[] serverPayload = Encoding.UTF8.GetBytes("muse-vm-hello");
        var initiator = new NoiseXXInitiator();
        var responder = new NoiseXXResponder(serverPayload);

        initiator.Initialize();
        responder.Initialize();

        byte[] msg1 = initiator.WriteMessage1();
        byte[] msg2 = responder.ReadMessage1AndWriteMessage2(msg1);
        byte[] receivedPayload = initiator.ReadMessage2(msg2);
        Assert.Equal(serverPayload, receivedPayload);

        byte[] msg3 = initiator.WriteMessage3();
        responder.ReadMessage3(msg3);

        Assert.Equal(initiator.HandshakeHash, responder.HandshakeHash);

        var (cSend, cRecv) = initiator.Split();
        var (sSend, sRecv) = responder.Split();
        using (cSend)
        using (cRecv)
        using (sSend)
        using (sRecv)
        {
            byte[] pt1 = Encoding.UTF8.GetBytes("bonjour muse");
            byte[] ct1 = cSend.EncryptWithAd(ReadOnlySpan<byte>.Empty, pt1);
            Assert.Equal(pt1, sRecv.DecryptWithAd(ReadOnlySpan<byte>.Empty, ct1));

            byte[] pt2 = Encoding.UTF8.GetBytes("salut depuis la VM");
            byte[] ct2 = sSend.EncryptWithAd(ReadOnlySpan<byte>.Empty, pt2);
            Assert.Equal(pt2, cRecv.DecryptWithAd(ReadOnlySpan<byte>.Empty, ct2));

            // Tampered ciphertext must throw NoiseProtocolException and poison cipher state
            byte[] ct3 = sSend.EncryptWithAd(ReadOnlySpan<byte>.Empty, pt2);
            ct3[0] ^= 0xFF;
            Assert.Throws<NoiseProtocolException>(() => cRecv.DecryptWithAd(ReadOnlySpan<byte>.Empty, ct3));
        }
    }

    // -------------------------------------------------------------------------
    // 3. NoiseProto & NoiseTransport fragmentation, multiplexing & round-trip
    // -------------------------------------------------------------------------

    [Fact]
    public void NoiseTransport_RoundTrips_LargeFragmentedRequest_StreamChunks_And_Response()
    {
        var initiator = new NoiseXXInitiator();
        var responder = new NoiseXXResponder();
        initiator.Initialize();
        responder.Initialize();
        byte[] m1 = initiator.WriteMessage1();
        byte[] m2 = responder.ReadMessage1AndWriteMessage2(m1);
        initiator.ReadMessage2(m2);
        byte[] m3 = initiator.WriteMessage3();
        responder.ReadMessage3(m3);

        var (cSend, cRecv) = initiator.Split();
        var (sSend, sRecv) = responder.Split();
        using var transport = new NoiseTransport(cSend, cRecv);
        using (sSend)
        using (sRecv)
        {
            // Payload > 65489 bytes forces multi-chunk NoiseTransportFrame fragmentation (2+ chunks)
            byte[] largeBody = new byte[NoiseProto.MaxChunkPayload + 4096];
            Random.Shared.NextBytes(largeBody);

            var (streamId, encFrames) = transport.EncryptHttpRequest(
                "POST",
                "/api/gadget/identity",
                largeBody,
                MuseServiceType.ServiceGadget,
                new[] { new MuseHeader("x-app-id", "musegadget") });

            Assert.Equal(1, streamId);
            Assert.True(encFrames.Count >= 2);

            var serverDecoder = new NoiseFrameDecoder();
            byte[]? assembled = null;
            foreach (byte[] ct in encFrames)
            {
                byte[] plain = sRecv.DecryptWithAd(ReadOnlySpan<byte>.Empty, ct);
                assembled = serverDecoder.Decode(plain);
            }
            Assert.NotNull(assembled);

            var (svc, svcPayload) = NoiseProto.DecodeServiceRequest(assembled!);
            Assert.Equal(MuseServiceType.ServiceGadget, svc);
            MuseServiceFrame decodedReq = NoiseProto.DecodeServiceFrame(svcPayload);
            Assert.Equal(MuseFrameKind.Request, decodedReq.Kind);
            Assert.Equal(streamId, decodedReq.StreamId);
            Assert.Equal("POST", decodedReq.Request!.Verb);
            Assert.Equal("/api/gadget/identity", decodedReq.Request.Path);
            Assert.True(decodedReq.Request.EndBody);
            Assert.Equal(largeBody, decodedReq.Request.Body);

            // Server sends fragmented ServiceResponse back to client
            byte[] respBody = Encoding.UTF8.GetBytes("{\"ok\":true}");
            var respFrame = new MuseServiceFrame(
                streamId,
                MuseFrameKind.Response,
                Response: new MuseApplicationResponse(200, new[] { new MuseHeader("content-type", "application/json") }, respBody, EndBody: true));
            byte[] respBytes = NoiseProto.EncodeServiceResponse(NoiseProto.EncodeServiceFrame(respFrame));
            List<byte[]> protoRespFrames = NoiseProto.EncodeNoiseFrames(respBytes);
            Assert.Single(protoRespFrames);

            byte[] encResp = sSend.EncryptWithAd(ReadOnlySpan<byte>.Empty, protoRespFrames[0]);
            MuseServiceFrame? clientFrame = transport.DecryptFrame(encResp);
            Assert.NotNull(clientFrame);
            Assert.Equal(MuseFrameKind.Response, clientFrame!.Kind);
            Assert.Equal(200, clientFrame.Response!.Status);
            Assert.Equal(respBody, clientFrame.Response.Body);

            // BodyChunk + Reset round-trip
            List<byte[]> chunkFrames = transport.EncryptBodyChunk(streamId, Encoding.UTF8.GetBytes("{\"a\":1}\n"), endBody: false);
            byte[] chunkPlain = sRecv.DecryptWithAd(ReadOnlySpan<byte>.Empty, chunkFrames[0]);
            byte[]? chunkAsm = serverDecoder.Decode(chunkPlain);
            var (_, chunkPayload) = NoiseProto.DecodeServiceRequest(chunkAsm!);
            MuseServiceFrame chunkDecoded = NoiseProto.DecodeServiceFrame(chunkPayload);
            Assert.Equal(MuseFrameKind.BodyChunk, chunkDecoded.Kind);
            Assert.Equal("{\"a\":1}\n", Encoding.UTF8.GetString(chunkDecoded.BodyChunk!.Data));

            List<byte[]> resetFrames = transport.EncryptReset(streamId, MuseServiceType.ServiceDaemon, "bye", MuseResetCode.Cancelled);
            byte[] resetPlain = sRecv.DecryptWithAd(ReadOnlySpan<byte>.Empty, resetFrames[0]);
            var (_, resetPayload) = NoiseProto.DecodeServiceRequest(serverDecoder.Decode(resetPlain)!);
            MuseServiceFrame resetDecoded = NoiseProto.DecodeServiceFrame(resetPayload);
            Assert.Equal(MuseFrameKind.Reset, resetDecoded.Kind);
            Assert.Equal(MuseResetCode.Cancelled, resetDecoded.Reset!.Code);
            Assert.Equal("bye", resetDecoded.Reset.Reason);
        }
    }

    // -------------------------------------------------------------------------
    // 4. MuseCredentialStore compatibility with musegadget JSON schema
    // -------------------------------------------------------------------------

    [Fact]
    public void CredentialStore_LoadsAndSaves_MuseGadgetSchema_And_ResolvesDeviceId()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            Assert.Null(store.LoadPairing());
            Assert.Null(store.LoadIdentity());

            store.SaveIdentity(new MuseIdentityRecord { Mac = "AA:BB:CC:DD:EE:FF" });
            store.SavePairing(new MusePairingRecord
            {
                AccessToken = "tok-access-1",
                RefreshToken = "hatch_refresh:tok-refresh-1",
                Username = "mathias",
                ApiUrlV2 = "https://api.muse.ai",
                NoiseHost = "hatch.metaaivm.com",
                NodeId = "node-123",
                PreferredVmId = "vm-42",
            });

            MuseIdentityRecord? loadedId = store.LoadIdentity();
            MusePairingRecord? loadedPairing = store.LoadPairing();

            Assert.NotNull(loadedId);
            Assert.Equal("hatch-link:aa:bb:cc:dd:ee:ff", store.ResolveDeviceId());
            Assert.NotNull(loadedPairing);
            Assert.Equal("mathias", loadedPairing!.Username);
            Assert.Equal("vm-42", loadedPairing.PreferredVmId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 5. MuseApiClient: fetch_vms, hatch_refresh deduplication & 401 auto-refresh
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MuseApiClient_AutoRefreshesOn401_DeduplicatesRefreshPrefix_And_PersistsTokens()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-api-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            store.SaveIdentity(new MuseIdentityRecord { Mac = "11:22:33:44:55:66" });
            store.SavePairing(new MusePairingRecord
            {
                AccessToken = "expired-access",
                RefreshToken = "hatch_refresh:my-raw-refresh",
                NodeId = "node-1",
                ApiUrlV2 = "https://api.muse.ai",
            });
            File.WriteAllText(store.SdkTokenPath, "mgst_fake_token");

            string? capturedRefreshAuth = null;
            string? capturedRefreshBody = null;
            int fetchCount = 0;

            var handler = new StubHttpHandler(async (req, ct) =>
            {
                if (req.RequestUri!.AbsolutePath == "/fetch_vms")
                {
                    fetchCount++;
                    string auth = req.Headers.Authorization?.ToString() ?? "";
                    if (auth == "Bearer expired-access")
                    {
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    }
                    Assert.Equal("Bearer fresh-access", auth);
                    string vmsJson = """
                        {
                          "vm_list": [
                            { "vm_id": "vm-1", "vm_name": "Primary", "vm_ws_url": "wss://hatch.metaaivm.com/v1/noise", "vm_auth_token": "vm-tok-1", "default": true }
                          ]
                        }
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(vmsJson, Encoding.UTF8, "application/json"),
                    };
                }

                if (req.RequestUri.AbsolutePath == "/device_token/refresh")
                {
                    capturedRefreshAuth = req.Headers.Authorization?.ToString();
                    capturedRefreshBody = await req.Content!.ReadAsStringAsync(ct);
                    string refreshJson = """
                        { "payload": { "access_token": "fresh-access", "refresh_token": "fresh-refresh" } }
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(refreshJson, Encoding.UTF8, "application/json"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var api = new MuseApiClient(new HttpClient(handler));
            MuseVmInfo vm = await api.ResolveActiveVmAsync(store);

            Assert.Equal("vm-1", vm.VmId);
            Assert.Equal("vm-tok-1", vm.VmAuthToken);
            Assert.Equal(2, fetchCount);
            // Prefix must NOT be doubled as hatch_refresh:hatch_refresh:...
            Assert.Equal("Bearer hatch_refresh:my-raw-refresh", capturedRefreshAuth);
            // Must send node_id (e.g. gadget-xxxxxx / node-1) like musegadget/service.py, not hatch-link:<mac>
            Assert.Contains("\"device_id\":\"node-1\"", capturedRefreshBody);
            Assert.Contains("mgst_fake_token", capturedRefreshBody);

            MusePairingRecord? persisted = store.LoadPairing();
            Assert.Equal("fresh-access", persisted!.AccessToken);
            Assert.Equal("fresh-refresh", persisted.RefreshToken);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 6. MuseAvatarSync: /api/gadget/identity parsing, rendition sizing & cache
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MuseAvatarSync_SelectsRendition_DownloadsOnce_And_SkipsUnchangedRevision()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-avatar-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            byte[] fakeWebp = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x10, 0x00, 0x00, 0x00 };
            int downloadCalls = 0;
            string? requestedImageUrl = null;

            var handler = new StubHttpHandler((req, _) =>
            {
                downloadCalls++;
                requestedImageUrl = req.RequestUri!.ToString();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(fakeWebp),
                });
            });

            string identityJson = """
                {
                  "result": {
                    "name": "Nova",
                    "updated_ms": 1740000001234,
                    "avatar": {
                      "image": {
                        "light": "https://cdn.muse.ai/avatar/123?sig=abc",
                        "dark": "https://cdn.muse.ai/avatar/123-dark?sig=abc"
                      },
                      "still_renditions": [128, 256, 512, 1024]
                    }
                  }
                }
                """;

            var fakeSession = new FakeMuseNoiseSession(identityJson);
            var sync = new MuseAvatarSync(store, new HttpClient(handler));

            var first = await sync.SyncAsync(fakeSession, targetSize: 400);
            Assert.True(first.Updated);
            Assert.Equal("Nova", first.MuseName);
            Assert.Equal(fakeWebp, first.ImageBytes);
            Assert.Equal("https://cdn.muse.ai/avatar/123-dark?sig=abc&size=512&format=webp", requestedImageUrl);
            Assert.Equal(1, downloadCalls);
            Assert.Equal(MuseServiceType.ServiceGadget, fakeSession.LastRequestService);

            // Second sync with identical updated_ms must hit local cache without HTTP download
            var second = await sync.SyncAsync(fakeSession, targetSize: 400);
            Assert.False(second.Updated);
            Assert.Equal("Nova", second.MuseName);
            Assert.Equal(fakeWebp, second.ImageBytes);
            Assert.Equal(1, downloadCalls);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 7. MuseVoiceCall: full NDJSON voice lifecycle, barge-in & end-call cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MuseVoiceCall_RunsRealtimeLifecycle_BargeIn_And_SendsEndCall()
    {
        var fakeStream = new FakeMuseStream(status: 200);
        var fakeSession = new FakeMuseNoiseSession("{}", fakeStream);
        var sink = new RecordingAudioSink();

        var call = new MuseVoiceCall(fakeSession, "hatch-link:aa:bb:cc:dd:ee:ff", halfDuplex: false, micThreshold: 100);
        var states = new List<MuseCallState>();
        var transcripts = new List<(string Text, bool Final)>();
        double maxRms = 0;

        call.StateChanged += s => states.Add(s);
        call.TranscriptReceived += (t, f) => transcripts.Add((t, f));
        call.SpeechRms += r => maxRms = Math.Max(maxRms, r);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<string> runTask = call.RunAsync(sink, cts.Token);

        // Wait until admission + capability offer are sent by client
        await fakeStream.WaitSentCountAsync(2, cts.Token);
        Assert.Contains("hatch.voice.call.start", fakeStream.SentLines[0]);
        Assert.Contains("hatch.voice.capability.offer", fakeStream.SentLines[1]);

        // Server signals session ready
        fakeStream.PushServerEvent("""{"type":"hatch.voice.session","session_id":"sess-99","thread_id":"thr-7"}""");
        await WaitUntilAsync(() => call.SessionId == "sess-99", cts.Token);
        Assert.Equal("thr-7", call.ThreadId);

        // Push loud mic PCM frame (24 kHz, 40 ms) and verify input_audio_buffer.append is transmitted
        byte[] loudMic = CreateTonePcm16(samples: MuseVoiceCall.FrameSamples, amplitude: 4000);
        call.PushMicPcm24k(loudMic);
        await fakeStream.WaitSentCountAsync(3, cts.Token);
        Assert.Contains("input_audio_buffer.append", fakeStream.SentLines[2]);

        // Server starts a response with audio delta + live transcript
        fakeStream.PushServerEvent("""{"type":"response.created","response":{"id":"resp-42"}}""");
        byte[] speakerPcm = CreateTonePcm16(samples: 480, amplitude: 3000);
        string audioB64 = Convert.ToBase64String(speakerPcm);
        fakeStream.PushServerEvent($"{{\"type\":\"continuous_audio_video.delta\",\"audio_delta\":{{\"audio_frames\":\"{audioB64}\"}}}}");
        fakeStream.PushServerEvent("""{"type":"response.output_audio_transcript.delta","delta":"Bonjour "}""");
        fakeStream.PushServerEvent("""{"type":"response.output_audio_transcript.done","transcript":"Bonjour Mathias !"}""");

        await WaitUntilAsync(() => sink.TotalBytes >= speakerPcm.Length && transcripts.Any(t => t.Final), cts.Token);
        Assert.True(maxRms > 0.1);
        Assert.Contains(states, s => s == MuseCallState.Speaking);
        Assert.Contains(transcripts, t => t.Final && t.Text == "Bonjour Mathias !");

        // Trigger barge-in -> must flush speaker sink and send response.cancel for resp-42
        int beforeBargeCount = fakeStream.SentLines.Count;
        await call.BargeInAsync(sink, cts.Token);
        Assert.True(sink.FlushCount >= 1);
        await WaitUntilAsync(() => fakeStream.SentLines.Skip(beforeBargeCount).Any(l => l.Contains("response.cancel") && l.Contains("resp-42")), cts.Token);

        // Server sends session_control stop -> clean end + POST /voice/end-call
        fakeStream.PushServerEvent("""{"type":"conversation.item.added","item":{"type":"session_control","name":"stop"}}""");
        string reason = await runTask;

        Assert.Equal("remote_stop", reason);
        Assert.True(call.EndCallAcknowledged);
        Assert.Contains(fakeSession.Requests, r => r.Method == "POST" && r.Path == "/voice/end-call");
    }

    // -------------------------------------------------------------------------
    // 8. MuseAvatarSync over ServiceGadget relative path (real Muse API shape)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MuseAvatarSync_DownloadsRelativeAvatarOverServiceGadget()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-avatar-rel-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            byte[] fakePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            string identityJson = """
                {
                  "ok": true,
                  "result": {
                    "name": "Bob",
                    "updated_ms": 1794455976300,
                    "avatar": {
                      "image": {
                        "light": "/api/gadget/identity/avatar?variant=base&media=image&appearance=light",
                        "dark": "/api/gadget/identity/avatar?variant=base&media=image&appearance=dark"
                      }
                    }
                  }
                }
                """;

            var fakeSession = new FakeMuseNoiseSession(identityJson, customHandler: (method, path, service) =>
            {
                if (path == "/api/gadget/identity/avatar?variant=base&media=image&appearance=dark"
                    && service == MuseServiceType.ServiceGadget)
                {
                    return new MuseHttpReply(200, Array.Empty<MuseHeader>(), fakePng);
                }
                return null;
            });

            var sync = new MuseAvatarSync(store);
            var res = await sync.SyncAsync(fakeSession);

            Assert.True(res.Updated);
            Assert.Equal("Bob", res.MuseName);
            Assert.Equal(fakePng, res.ImageBytes);
            Assert.Contains(fakeSession.Requests, r =>
                r.Method == "GET"
                && r.Path == "/api/gadget/identity/avatar?variant=base&media=image&appearance=dark"
                && r.Service == MuseServiceType.ServiceGadget);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 9. MuseVoiceNoteClient: WAV encoding + /chat/subscribe + /chat/stream + TTS
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MuseVoiceNoteClient_SendsWav_StreamsReply_And_FetchesTtsFallback()
    {
        byte[] pcm = CreateTonePcm16(samples: 960, amplitude: 2000);
        byte[] wav = MuseVoiceNoteClient.BuildWavPcm16Mono(pcm, 24000);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(44 + pcm.Length, wav.Length);

        var subStream = new FakeMuseStream(status: 200);
        byte[] fakeMp3 = new byte[] { 0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00 };

        var fakeSession = new FakeMuseNoiseSession("{}", subStream, customHandler: (method, path, _) =>
        {
            if (method == "POST" && path == "/chat/stream")
            {
                subStream.PushServerEvent("""{"type":"event","event":"delta.text_append","payload":{"session_id":"s1","message_id":"msg-asst-1","reply_to_message_id":"msg-user-1","text":"Salut "}}""");
                subStream.PushServerEvent("""{"type":"event","event":"delta.message_done","payload":{"session_id":"s1","message_id":"msg-asst-1","reply_to_message_id":"msg-user-1","display_text":"Salut Mathias !"}}""");
                subStream.PushServerEvent("""{"type":"event","event":"task.status","payload":{"session_id":"s1","reply_to_message_id":"msg-user-1","status":"completed"}}""");
                return new MuseHttpReply(200, Array.Empty<MuseHeader>(), Encoding.UTF8.GetBytes("""{"ok":true,"result":{"message_id":"msg-user-1","session_id":"s1"}}"""));
            }
            if (method == "GET" && path == "/api/voice/tts-stream?message_id=msg-asst-1")
            {
                return new MuseHttpReply(404, Array.Empty<MuseHeader>(), Array.Empty<byte>());
            }
            if (method == "GET" && path == "/voice/tts-stream?message_id=msg-asst-1")
            {
                return new MuseHttpReply(200, Array.Empty<MuseHeader>(), fakeMp3);
            }
            return null;
        });

        var client = new MuseVoiceNoteClient();
        var seen = new List<(string Text, bool Final)>();
        client.TranscriptReceived += (t, f) => seen.Add((t, f));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MuseVoiceNoteReply reply = await client.SendVoiceAndWaitReplyAsync(fakeSession, "gadget-540d1e", wav, ct: cts.Token);

        Assert.Equal("msg-asst-1", reply.MessageId);
        Assert.Equal("Salut Mathias !", reply.Text);
        Assert.Equal(fakeMp3, reply.Mp3Audio);
        Assert.Contains(seen, x => x.Final && x.Text == "Salut Mathias !");
        Assert.Contains(fakeSession.Requests, r => r.Method == "POST" && r.Path == "/chat/subscribe");
        Assert.Contains(fakeSession.Requests, r => r.Method == "POST" && r.Path == "/chat/stream");
        Assert.Contains(fakeSession.Requests, r => r.Method == "GET" && r.Path == "/voice/tts-stream?message_id=msg-asst-1");
    }

    // -------------------------------------------------------------------------
    // 10. MuseLiveLink: link.register, length-prefixed framing & multi-message side chat
    // -------------------------------------------------------------------------

    [Fact]
    public void MuseLiveLink_EncodesRegisterWithFaceExpression_And_DecodesFragmentedFrames()
    {
        var reg = MuseLiveLink.BuildRegisterMessage("req-1", "gadget-540d1e", "MuseTablet");
        byte[] framed = MuseLiveLink.EncodeLengthPrefixedJson(reg);

        // Split across 3 arbitrary chunks to verify reassembly
        var decoder = new MuseLiveLink.LengthPrefixedDecoder();
        Assert.Empty(decoder.Feed(framed[..2]));
        Assert.Empty(decoder.Feed(framed[2..15]));
        List<string> msgs = decoder.Feed(framed[15..]);

        Assert.Single(msgs);
        Assert.Contains("\"link.register\"", msgs[0]);
        Assert.Contains("\"device.guide\"", msgs[0]);
        Assert.Contains("\"face.set_expression\"", msgs[0]);
        Assert.Contains("\"gadget-540d1e\"", msgs[0]);
    }

    [Fact]
    public void MuseLiveLink_DeviceGuide_CreatesDefault_ReloadsCustom_And_CapsAt4096Bytes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-guide-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            using var api = new MuseApiClient();
            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store));

            using JsonDocument invokeDoc = JsonDocument.Parse("""{"method":"link.invoke","id":"inv-1","command":"device.guide","params":{}}""");
            var res1 = link.ExecuteCommand("device.guide", invokeDoc.RootElement);
            Assert.Equal(true, res1["ok"]);
            Assert.True(File.Exists(store.GuidePath));

            var payload1 = Assert.IsType<Dictionary<string, object?>>(res1["payload"]);
            Assert.Equal("markdown", payload1["format"]);
            Assert.Contains("Patate", (string)payload1["guide"]!);
            Assert.Contains("face.set_expression", (string)payload1["guide"]!);

            // Custom oversized guide with multi-byte UTF-8 characters must be truncated safely <= 4096 bytes
            string custom = "# Ma personnalité\n" + new string('é', 3000);
            File.WriteAllText(store.GuidePath, custom, new UTF8Encoding(false));

            var res2 = link.ExecuteCommand("device.guide", invokeDoc.RootElement);
            var payload2 = Assert.IsType<Dictionary<string, object?>>(res2["payload"]);
            string loaded = (string)payload2["guide"]!;
            Assert.StartsWith("# Ma personnalité", loaded);
            Assert.True(Encoding.UTF8.GetByteCount(loaded) <= MuseCredentialStore.MaxGuideUtf8Bytes);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MuseVoiceNoteClient_PitchShift_PreservesLength_And_ProducesHigherFrequencyTone()
    {
        // 0.25 s tone at 440 Hz, 24 kHz mono PCM16LE
        int samples = 6000;
        byte[] pcm = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 24000.0) * 12000.0);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }

        byte[] shifted = MuseVoiceNoteClient.ApplyPitchShiftPcm16(pcm, 24000, 1.26f);
        Assert.Equal(pcm.Length, shifted.Length);

        // Count zero-crossings in the second half (past STFT startup) -> higher pitch means more zero-crossings
        static int CountZeroCrossings(byte[] buf, int startSample)
        {
            int zc = 0;
            short prev = 0;
            for (int i = startSample; i < buf.Length / 2; i++)
            {
                short cur = (short)(buf[i * 2] | (buf[i * 2 + 1] << 8));
                if (i > startSample && ((prev < 0 && cur >= 0) || (prev >= 0 && cur < 0))) zc++;
                prev = cur;
            }
            return zc;
        }

        int origZc = CountZeroCrossings(pcm, 2500);
        int shiftedZc = CountZeroCrossings(shifted, 2500);
        Assert.True(shiftedZc > origZc * 1.15, $"Expected higher pitch zero-crossings ({shiftedZc} vs {origZc})");
    }

    [Fact]
    public void MuseLiveLink_FiltersSideChat_And_EmitsMultiMessageRepliesInOrder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(dir);
            using var api = new MuseApiClient();
            string sideUuid = MuseLiveLink.NormalizeSideChatUuid("muse-tablet", "gadget-540d1e");
            Assert.True(Guid.TryParse(sideUuid, out _));
            Assert.Equal(sideUuid, MuseLiveLink.NormalizeSideChatUuid("muse-tablet", "gadget-540d1e"));

            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store), sideChatSessionId: sideUuid);

            var completed = new List<MuseAssistantReply>();
            link.AssistantReplyCompleted += r => completed.Add(r);

            var buffers = new System.Collections.Concurrent.ConcurrentDictionary<string, StringBuilder>();

            // Event from main chat (different session_id) must be ignored
            link.ProcessChatEventLine(
                """{"type":"event","event":"delta.message_done","payload":{"session_id":"00000000-0000-0000-0000-000000000001","message_id":"m-other","display_text":"Ignoré"}}""",
                buffers);

            // Message 1 of Bob's multi-step turn in muse-tablet side chat
            link.ProcessChatEventLine(
                $"{{\"type\":\"event\",\"event\":\"delta.message_done\",\"payload\":{{\"session_id\":\"{sideUuid}\",\"message_id\":\"m-1\",\"display_text\":\"Bonne question, je regarde.\"}}}}",
                buffers);

            // Duplicate delivery of Message 1 must be deduplicated
            link.ProcessChatEventLine(
                $"{{\"type\":\"event\",\"event\":\"message.assistant\",\"payload\":{{\"session_id\":\"{sideUuid}\",\"message_id\":\"m-1\",\"display_text\":\"Bonne question, je regarde.\"}}}}",
                buffers);

            // Message 2 arriving later after Bob's background tool call
            link.ProcessChatEventLine(
                $"{{\"type\":\"event\",\"event\":\"delta.message_done\",\"payload\":{{\"session_id\":\"{sideUuid}\",\"message_id\":\"m-2\",\"display_text\":\"Oui, tu peux changer ma voix !\"}}}}",
                buffers);

            Assert.Equal(2, completed.Count);
            Assert.Equal("m-1", completed[0].MessageId);
            Assert.Equal("Bonne question, je regarde.", completed[0].Text);
            Assert.Equal("m-2", completed[1].MessageId);
            Assert.Equal("Oui, tu peux changer ma voix !", completed[1].Text);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 15. OpenWakeWordEngine: loads embedded ONNX models, rejects silence & pure tone
    // -------------------------------------------------------------------------

    [Fact]
    public void OpenWakeWordEngine_LoadsEmbeddedModels_And_RejectsSilenceAndTone()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-oww-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var engine = OpenWakeWordEngine.CreateDefault(dir, threshold: 0.55f, patience: 2);
            Assert.Equal("hey_patate", engine.ModelName);

            // 3 seconds of silence must never trigger
            byte[] silence = new byte[OpenWakeWordEngine.SampleRate * 2 * 3];
            var (silDetected, silScore) = engine.FeedPcm16Bytes(silence);
            Assert.False(silDetected);
            Assert.InRange(silScore, 0.0f, 0.25f);

            // 3 seconds of 440 Hz tone must never trigger
            engine.Reset();
            byte[] tone = CreateTonePcm16(OpenWakeWordEngine.SampleRate * 3, amplitude: 8000);
            var (toneDetected, toneScore) = engine.FeedPcm16Bytes(tone);
            Assert.False(toneDetected);
            Assert.InRange(toneScore, 0.0f, 0.35f);

            // Wake chime helper produces valid non-empty PCM16 24kHz audio
            byte[] chime = MuseWakeWordListener.BuildWakeChimePcm24k();
            Assert.True(chime.Length > 4000);
            Assert.Equal(0, chime.Length % 2);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MuseTabletForm_LooksLikeQuestion_DetectsFrenchQuestions()
    {
        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeQuestion("Tu veux que je lance un minuteur ?"));
        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeQuestion("Alors, tu la voudrais comment ? »"));
        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeQuestion("Super ! Et sinon, tu as besoin d'autre chose ? 🙂"));
        Assert.False(MuseTablet.UI.MuseTabletForm.LooksLikeQuestion("C'est noté, bonne soirée !"));
        Assert.False(MuseTablet.UI.MuseTabletForm.LooksLikeQuestion(""));

        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeFarewell("Bye bye ! À tout à l'heure !"));
        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeFarewell("Bonne nuit, fais de beaux rêves !"));
        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeFarewell("Au revoir !"));
        Assert.False(MuseTablet.UI.MuseTabletForm.LooksLikeFarewell("À plus tard, tu veux un dernier jeu ?"));
        Assert.False(MuseTablet.UI.MuseTabletForm.LooksLikeFarewell("Super, on joue au Uno !"));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsNoiseOnlyReply("..."));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsNoiseOnlyReply("[SILENCE]"));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsNoiseOnlyReply(" [silence] "));
        Assert.False(MuseTablet.UI.MuseTabletForm.IsNoiseOnlyReply("Coucou !"));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsNoiseOnlyReply("Thank you."));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsNoiseOnlyReply("Merci."));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsContextLeakReply("[Outils MuseTablet : camera.capture pour voir. Ne mentionne jamais cette note.] Merci."));
        Assert.False(MuseTablet.UI.MuseTabletForm.IsContextLeakReply("Coucou ! On joue au Uno ?"));
    }

    [Fact]
    public void MuseVoiceNoteClient_RobotTimbre_ProducesAudibleModulation_And_PreservesLength()
    {
        Assert.Equal(1.28f, MuseVoiceNoteClient.DefaultPitchFactor);
        Assert.Equal(0.0f, MuseVoiceNoteClient.DefaultRobotMix);

        byte[] tone = CreateTonePcm16(24000 / 2, amplitude: 12000);
        byte[] robotic = MuseVoiceNoteClient.ApplySubtleRobotTimbrePcm16(tone, 24000, 0.45f);
        Assert.Equal(tone.Length, robotic.Length);

        // Compute normalized RMS difference vs dry signal -> must be clearly audible (> 0.20)
        double diffSq = 0, refSq = 0;
        for (int i = 0; i < tone.Length; i += 2)
        {
            short a = (short)(tone[i] | (tone[i + 1] << 8));
            short b = (short)(robotic[i] | (robotic[i + 1] << 8));
            double d = a - b;
            diffSq += d * d;
            refSq += (double)a * a;
        }
        double relDiff = Math.Sqrt(diffSq / refSq);
        Assert.InRange(relDiff, 0.20, 0.95);
    }

    [Fact]
    public async Task MuseDeviceTools_ExecutesTimeLocationWeather_And_FullUnoLifecycleWithAtlasRender()
    {
        // Guide fits comfortably under Muse's 4096-byte UTF-8 cap
        int guideBytes = Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown);
        Assert.True(guideBytes <= MuseCredentialStore.MaxGuideUtf8Bytes, $"DefaultGuideMarkdown is {guideBytes} bytes (> 4096)");
        Assert.Contains("device.weather", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("uno.play_turn", MuseCredentialStore.DefaultGuideMarkdown);

        // Register message advertises all local & UNO commands
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r1", "gadget-test", "Patate"));
        foreach (string cmd in new[] { "device.time", "device.location", "device.weather", "uno.new_game", "uno.set_players", "uno.play_turn", "uno.undo_turn", "uno.end_game" })
        {
            Assert.Contains($"\"{cmd}\"", regJson);
        }

        var fakeLoc = new StubLocationService(new TabletApp.AI.DeviceLocation(45.50, -73.56, 50, "WiFi", "Montréal", "Québec", "Canada"));
        var fakeWeather = new StubWeatherService("Montréal : 12°C, manteau léger.");
        var tools = new MuseDeviceTools(fakeLoc, fakeWeather, new Random(42));

        var tables = new List<TabletApp.UI.UnoTableState?>();
        tools.UnoTableChanged += t => tables.Add(t);

        // 1. Time / Location / Weather
        using JsonDocument emptyDoc = JsonDocument.Parse("{}");
        var timeRes = await tools.TryExecuteAsync("device.time", emptyDoc.RootElement, CancellationToken.None);
        Assert.NotNull(timeRes);
        Assert.Equal(true, timeRes!["ok"]);

        var locRes = await tools.TryExecuteAsync("device.location", emptyDoc.RootElement, CancellationToken.None);
        var locPayload = Assert.IsType<Dictionary<string, object?>>(locRes!["payload"]);
        Assert.Contains("Montréal", (string)locPayload["location"]!);

        using JsonDocument weatherParams = JsonDocument.Parse("""{"day":"demain"}""");
        var weatherRes = await tools.TryExecuteAsync("device.weather", weatherParams.RootElement, CancellationToken.None);
        var weatherPayload = Assert.IsType<Dictionary<string, object?>>(weatherRes!["payload"]);
        Assert.Contains("Montréal : 12°C", (string)weatherPayload["weather"]!);

        // 2. Full UNO game lifecycle + SkiaSharp atlas rendering
        using JsonDocument newGameParams = JsonDocument.Parse("""{"players":2}""");
        var ngRes = await tools.TryExecuteAsync("uno.new_game", newGameParams.RootElement, CancellationToken.None);
        Assert.Equal(true, ngRes!["ok"]);
        Assert.True(tools.IsUnoTableVisible);
        Assert.NotNull(tables[^1]);
        Assert.Equal(8, tables[^1]!.HandCount);

        using JsonDocument turnParams = JsonDocument.Parse("""{"top":"5 rouge"}""");
        var turnRes = await tools.TryExecuteAsync("uno.play_turn", turnParams.RootElement, CancellationToken.None);
        Assert.Equal(true, turnRes!["ok"]);
        Assert.NotNull(tables[^1]);

        // Render the UNO table using the embedded atlas.png + atlas.json on SkiaSharp
        using (var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(800, 550)))
        {
            TabletApp.UI.UnoTablePainter.DrawTable(surface.Canvas, 800, 550, tables[^1]!);
        }

        // Undo last move
        using JsonDocument undoParams = JsonDocument.Parse("""{"players":3,"retry":false}""");
        var undoRes = await tools.TryExecuteAsync("uno.undo_turn", undoParams.RootElement, CancellationToken.None);
        Assert.Equal(true, undoRes!["ok"]);
        Assert.Equal(8, tables[^1]!.HandCount);

        // End game -> hides table
        var endRes = await tools.TryExecuteAsync("uno.end_game", emptyDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, endRes!["ok"]);
        Assert.False(tools.IsUnoTableVisible);
        Assert.Null(tables[^1]);
    }

    [Fact]
    public async Task MuseDeviceTools_WebAppCommands_ShowSaveListOpenClose_And_SanitizeSlugs()
    {
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r2", "gadget-test", "Patate"));
        foreach (string cmd in new[] { "ui.show_html", "ui.save_app", "ui.open_app", "ui.list_apps", "ui.close" })
        {
            Assert.Contains($"\"{cmd}\"", regJson);
        }

        Assert.Equal("memory-pokemon", MuseDeviceTools.SanitizeAppSlug("  Mémory Pokémon!! / .. "));
        Assert.Contains("<!doctype html>", MuseTablet.UI.MuseWebAppOverlay.WrapIfFragment("<h1>Coucou</h1>"));

        // Verify sandbox:// and *.metaaivm.com/media/raw/ rewriting + musefs path extraction for webapps (e.g. Bingo Demon Slayer)
        string bingoSnippet = """<img src="sandbox://workspace/user/media_library/image/back.jpeg"><script>var BASE="sandbox://workspace/user/media_library/image/"; var u="https://74e34254.metaaivm.com/media/raw/workspace/a.png";</script>""";
        string rewritten = MuseTablet.UI.MuseWebAppOverlay.RewriteMuseAssetUrls(bingoSnippet);
        Assert.DoesNotContain("sandbox://", rewritten);
        Assert.Contains("https://musefs.musetablet.local/workspace/user/media_library/image/back.jpeg", rewritten);
        Assert.Contains("var BASE=\"https://musefs.musetablet.local/workspace/user/media_library/image/\";", rewritten);
        Assert.Contains("https://musefs.musetablet.local/workspace/a.png", rewritten);

        Assert.Equal("/fs/raw/workspace/user/media_library/image/back.jpeg",
            MuseTablet.UI.MuseWebAppOverlay.TryExtractMuseFsPath("https://musefs.musetablet.local/workspace/user/media_library/image/back.jpeg"));
        Assert.Equal("/fs/raw/workspace/a.png",
            MuseTablet.UI.MuseWebAppOverlay.TryExtractMuseFsPath("https://74e34254.metaaivm.com/media/raw/workspace/a.png"));
        Assert.Null(MuseTablet.UI.MuseWebAppOverlay.TryExtractMuseFsPath("https://evil.example/a.png"));
        Assert.Equal("image/jpeg", MuseTablet.UI.MuseWebAppOverlay.GuessMimeType("/fs/raw/workspace/back.jpeg"));
        Assert.Equal("image/png", MuseTablet.UI.MuseWebAppOverlay.GuessMimeType("/fs/raw/workspace/a.png"));

        // Verify automatic prefetch list extraction (direct URL + JS BASE + relative filenames)
        string prefetchHtml = MuseTablet.UI.MuseWebAppOverlay.RewriteMuseAssetUrls(
            """<img src="sandbox://workspace/user/media_library/image/back.jpeg"><script>var BASE="sandbox://workspace/user/media_library/image/"; var c=[{file:"tanjiro.jpg"},{file:"nezuko.jpeg"}];</script>""");
        var prefetchList = MuseTablet.UI.MuseWebAppOverlay.ExtractPrefetchMuseFsPaths(prefetchHtml);
        Assert.Contains("/fs/raw/workspace/user/media_library/image/back.jpeg", prefetchList);
        Assert.Contains("/fs/raw/workspace/user/media_library/image/tanjiro.jpg", prefetchList);
        Assert.Contains("/fs/raw/workspace/user/media_library/image/nezuko.jpeg", prefetchList);

        string appsDir = Path.Combine(Path.GetTempPath(), "musetablet-apps-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tools = new MuseDeviceTools(appsDirectory: appsDir);
            MuseTablet.UI.MuseWebAppRequest? lastReq = null;
            int closeCount = 0;
            tools.WebAppRequested += r => lastReq = r;
            tools.WebAppCloseRequested += () => closeCount++;

            using JsonDocument showParams = JsonDocument.Parse("""{"title":"Piano Rigolo","html":"<h1>Piano</h1>","save_as":"Piano Rigolo !"}""");
            var showRes = await tools.TryExecuteAsync("ui.show_html", showParams.RootElement, CancellationToken.None);
            Assert.Equal(true, showRes!["ok"]);
            Assert.NotNull(lastReq);
            Assert.Equal("Piano Rigolo", lastReq!.Title);

            using JsonDocument emptyDoc = JsonDocument.Parse("{}");
            var listRes = await tools.TryExecuteAsync("ui.list_apps", emptyDoc.RootElement, CancellationToken.None);
            var listPayload = Assert.IsType<Dictionary<string, object?>>(listRes!["payload"]);
            var apps = Assert.IsType<List<string>>(listPayload["apps"]);
            Assert.Contains("piano-rigolo", apps);

            lastReq = null;
            using JsonDocument openParams = JsonDocument.Parse("""{"name":"piano-rigolo"}""");
            var openRes = await tools.TryExecuteAsync("ui.open_app", openParams.RootElement, CancellationToken.None);
            Assert.Equal(true, openRes!["ok"]);
            Assert.NotNull(lastReq);
            Assert.Equal("<h1>Piano</h1>", lastReq!.Html);

            var closeRes = await tools.TryExecuteAsync("ui.close", emptyDoc.RootElement, CancellationToken.None);
            Assert.Equal(true, closeRes!["ok"]);
            Assert.Equal(1, closeCount);
        }
        finally
        {
            if (Directory.Exists(appsDir)) Directory.Delete(appsDir, recursive: true);
        }
    }

    [Fact]
    public async Task MuseDeviceTools_ShowGames_OnlyPatatePrefixedApps_AndMenuOpensGames()
    {
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r2g", "gadget-test", "Patate"));
        Assert.Contains("\"ui.show_games\"", regJson);

        Assert.True(MuseDeviceTools.TryParseGameSlug("patate-runner", out string slug1));
        Assert.Equal("patate-runner", slug1);
        Assert.False(MuseDeviceTools.TryParseGameSlug("runner", out _));
        Assert.False(MuseDeviceTools.TryParseGameSlug("../magic-recipe", out _));
        Assert.False(MuseDeviceTools.TryParseGameSlug("patate-", out _));

        string appsDir = Path.Combine(Path.GetTempPath(), "musetablet-games-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(appsDir);
            File.WriteAllText(Path.Combine(appsDir, "patate-magic-recipe.html"), "<html><head><title>Recette Magique</title></head><body>jeu</body></html>");
            File.WriteAllText(Path.Combine(appsDir, "patate-runner.html"), "<html><body>sans titre</body></html>");
            File.WriteAllText(Path.Combine(appsDir, "magic-recipe.html"), "<html><head><title>Sans préfixe</title></head><body>x</body></html>");
            File.WriteAllText(Path.Combine(appsDir, "angry-birds.html"), "<html><body>x</body></html>");

            Assert.True(MuseDeviceTools.TryLoadGameApp(appsDir, "patate-runner", out string loadedSlug, out string loadedTitle, out string loadedHtml));
            Assert.Equal("patate-runner", loadedSlug);
            Assert.Equal("Runner", loadedTitle);
            Assert.Contains("sans titre", loadedHtml);
            Assert.False(MuseDeviceTools.TryLoadGameApp(appsDir, "magic-recipe", out _, out _, out _));

            var tools = new MuseDeviceTools(appsDirectory: appsDir);
            MuseTablet.UI.MuseWebAppRequest? lastReq = null;
            tools.WebAppRequested += r => lastReq = r;

            using JsonDocument emptyDoc = JsonDocument.Parse("{}");
            var res = await tools.TryExecuteAsync("ui.show_games", emptyDoc.RootElement, CancellationToken.None);
            Assert.Equal(true, res!["ok"]);
            var payload = Assert.IsType<Dictionary<string, object?>>(res!["payload"]);
            var games = Assert.IsType<List<string>>(payload["games"]);
            Assert.Equal(new[] { "patate-magic-recipe", "patate-runner" }, games);
            Assert.Equal(2, payload["count"]);

            Assert.NotNull(lastReq);
            Assert.Equal("Jeux de Patate", lastReq!.Title);
            Assert.Contains("patate-magic-recipe", lastReq.Html);
            Assert.Contains("Recette Magique", lastReq.Html);
            Assert.Contains("Runner", lastReq.Html);
            Assert.Contains("open_game", lastReq.Html);
            Assert.DoesNotContain("angry-birds", lastReq.Html);
            Assert.DoesNotContain("Sans préfixe", lastReq.Html);

            // Cartes du menu : vignettes photo intégrées (data URI) à la place des emojis.
            Assert.Contains("data:image/jpeg;base64,", lastReq.Html);
            Assert.Contains("min-height:100vh", lastReq.Html);
            Assert.DoesNotContain("🍳", lastReq.Html);
            Assert.DoesNotContain("🏃", lastReq.Html);
            Assert.Contains("data:image/jpeg;base64,", MuseDeviceTools.GameMenuImageForSlug("patate-angry-birds"));
            Assert.Contains("data:image/jpeg;base64,", MuseDeviceTools.GameMenuImageForSlug("patate-runner"));
        }
        finally
        {
            if (Directory.Exists(appsDir)) Directory.Delete(appsDir, recursive: true);
        }
    }

    [Fact]
    public async Task MuseDeviceTools_DeleteApp_RemovesFileAndFolder_Idempotent_ClosesOpenApp_AndValidatesName()
    {
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r2d", "gadget-test", "Patate"));
        Assert.Contains("\"ui.delete_app\"", regJson);
        Assert.True(MuseDeviceTools.IsValidAppNameForDelete("patate-runner-pixel", out string validSlug));
        Assert.Equal("patate-runner-pixel", validSlug);
        Assert.False(MuseDeviceTools.IsValidAppNameForDelete("../patate-runner", out _));
        Assert.False(MuseDeviceTools.IsValidAppNameForDelete("a/b", out _));
        Assert.False(MuseDeviceTools.IsValidAppNameForDelete("bad name", out _));
        Assert.False(MuseDeviceTools.IsValidAppNameForDelete("UPPER", out _));
        Assert.False(MuseDeviceTools.IsValidAppNameForDelete("-patate", out _));

        string appsDir = Path.Combine(Path.GetTempPath(), "musetablet-delete-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(appsDir);
            File.WriteAllText(Path.Combine(appsDir, "patate-runner.html"), "<html><head><title>Patate Runner</title></head><body>runner</body></html>");
            File.WriteAllText(Path.Combine(appsDir, "patate-runner-pixel.html"), "<html><head><title>Patate Runner Pixel</title></head><body>pixel</body></html>");
            string folderApp = Path.Combine(appsDir, "patate-folder");
            Directory.CreateDirectory(folderApp);
            File.WriteAllText(Path.Combine(folderApp, "index.html"), "<html>folder</html>");

            var tools = new MuseDeviceTools(appsDirectory: appsDir);
            MuseTablet.UI.MuseWebAppRequest? lastReq = null;
            int closeCount = 0;
            tools.WebAppRequested += r => lastReq = r;
            tools.WebAppCloseRequested += () => closeCount++;

            // Ouverture de patate-runner (appli courante), puis suppression de patate-runner-pixel.
            using JsonDocument openParams = JsonDocument.Parse("""{"name":"patate-runner"}""");
            var openRes = await tools.TryExecuteAsync("ui.open_app", openParams.RootElement, CancellationToken.None);
            Assert.Equal(true, openRes!["ok"]);
            Assert.Equal("patate-runner", tools.CurrentAppSlug);

            using JsonDocument delPixel = JsonDocument.Parse("""{"name":"patate-runner-pixel"}""");
            var delRes = await tools.TryExecuteAsync("ui.delete_app", delPixel.RootElement, CancellationToken.None);
            Assert.Equal(true, delRes!["ok"]);
            var delPayload = Assert.IsType<Dictionary<string, object?>>(delRes!["payload"]);
            Assert.Equal("Mini-app « patate-runner-pixel » supprimée.", delPayload["message"]);
            Assert.Equal(true, delPayload["deleted"]);
            Assert.Equal(0, delPayload["error_count"]);
            Assert.False(File.Exists(Path.Combine(appsDir, "patate-runner-pixel.html")));
            Assert.Equal(0, closeCount); // patate-runner est ouverte, pas pixel : aucune fermeture

            // Idempotent : deuxième suppression = ok:true, déjà absente.
            var delAgain = await tools.TryExecuteAsync("ui.delete_app", delPixel.RootElement, CancellationToken.None);
            Assert.Equal(true, delAgain!["ok"]);
            var againPayload = Assert.IsType<Dictionary<string, object?>>(delAgain!["payload"]);
            Assert.Equal(false, againPayload["deleted"]);
            Assert.Contains("déjà absente", (string)againPayload["message"]!);

            // list_apps ne contient plus pixel, patate-runner reste ouvrable.
            using JsonDocument emptyDoc = JsonDocument.Parse("{}");
            var listRes = await tools.TryExecuteAsync("ui.list_apps", emptyDoc.RootElement, CancellationToken.None);
            var apps = Assert.IsType<List<string>>(Assert.IsType<Dictionary<string, object?>>(listRes!["payload"])["apps"]);
            Assert.DoesNotContain("patate-runner-pixel", apps);
            Assert.Contains("patate-runner", apps);
            lastReq = null;
            var reopenRes = await tools.TryExecuteAsync("ui.open_app", openParams.RootElement, CancellationToken.None);
            Assert.Equal(true, reopenRes!["ok"]);
            Assert.Contains("runner", lastReq!.Html);

            // Le menu Jeux ne montre plus l'appli supprimée.
            var menuGames = tools.ShowGamesMenu();
            Assert.DoesNotContain("patate-runner-pixel", menuGames);
            Assert.Contains("patate-runner", menuGames);
            Assert.DoesNotContain("patate-runner-pixel", lastReq!.Html);

            // Suppression d'un dossier d'appli (forme dossier + index.html).
            Assert.True(Directory.Exists(folderApp));
            using JsonDocument delFolder = JsonDocument.Parse("""{"name":"patate-folder"}""");
            var delFolderRes = await tools.TryExecuteAsync("ui.delete_app", delFolder.RootElement, CancellationToken.None);
            Assert.Equal(true, delFolderRes!["ok"]);
            Assert.False(Directory.Exists(folderApp));

            // Appli actuellement ouverte : fermée d'abord (WebAppCloseRequested), puis supprimée.
            _ = await tools.TryExecuteAsync("ui.open_app", openParams.RootElement, CancellationToken.None);
            Assert.Equal("patate-runner", tools.CurrentAppSlug);
            int closesBefore = closeCount;
            using JsonDocument delRunner = JsonDocument.Parse("""{"name":"patate-runner"}""");
            var delRunnerRes = await tools.TryExecuteAsync("ui.delete_app", delRunner.RootElement, CancellationToken.None);
            Assert.Equal(true, delRunnerRes!["ok"]);
            Assert.Equal(closesBefore + 1, closeCount);
            Assert.Null(tools.CurrentAppSlug);
            Assert.False(File.Exists(Path.Combine(appsDir, "patate-runner.html")));

            // Noms invalides refusés, paramètres manquants refusés.
            foreach (string badJson in new[]
            {
                """{"name":"../patate-runner"}""",
                """{"name":"a/b"}""",
                """{"name":"bad name"}""",
                """{"name":"UPPER"}""",
                """{}""",
            })
            {
                using JsonDocument badDoc = JsonDocument.Parse(badJson);
                var badRes = await tools.TryExecuteAsync("ui.delete_app", badDoc.RootElement, CancellationToken.None);
                Assert.Equal(false, badRes!["ok"]);
            }
        }
        finally
        {
            if (Directory.Exists(appsDir)) Directory.Delete(appsDir, recursive: true);
        }
    }

    [Fact]
    public async Task MuseDeviceTools_ShowImage_RendersFullHeightOnBlack_And_AutoClosesAfterDuration()
    {
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r3", "gadget-test", "Patate"));
        Assert.Contains("\"ui.show_image\"", regJson);

        // Generate a real tiny PNG (64x64 red square) via SkiaSharp
        byte[] pngBytes;
        using (var bmp = new SkiaSharp.SKBitmap(64, 64))
        using (var c = new SkiaSharp.SKCanvas(bmp))
        {
            c.Clear(SkiaSharp.SKColors.Red);
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
            pngBytes = data.ToArray();
        }

        var tools = new MuseDeviceTools(imageFetcher: (_, _) => Task.FromResult<byte[]?>(pngBytes));
        MuseImageDisplayRequest? shown = null;
        tools.ImageRequested += req => shown = req;

        string b64 = Convert.ToBase64String(pngBytes);
        using JsonDocument b64Params = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            image_base64 = "data:image/png;base64," + b64,
            caption = "Pikachu en skate",
            duration_seconds = 5,
        }));
        var res = await tools.TryExecuteAsync("ui.show_image", b64Params.RootElement, CancellationToken.None);
        Assert.Equal(true, res!["ok"]);
        Assert.NotNull(shown);
        Assert.Equal(5.0, shown!.DurationSeconds);

        using var renderer = new MuseTablet.UI.MuseCanvasRenderer { IsPaired = true };
        Assert.True(renderer.SetOverlayImage(shown.ImageBytes, shown.Caption, TimeSpan.FromSeconds(10), shown.DurationSeconds));
        Assert.True(renderer.HasOverlayImage);

        using (var surf = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(800, 500)))
        {
            // At t=11s (inside 5s window): left black pillar, center red image
            renderer.Draw(surf.Canvas, 800, 500, 11.0, 0.016);
            using var snap = surf.Snapshot();
            using var peek = SkiaSharp.SKBitmap.FromImage(snap);
            Assert.Equal(SkiaSharp.SKColors.Black, peek.GetPixel(10, 250));
            Assert.Equal(SkiaSharp.SKColors.Red, peek.GetPixel(400, 250));
            Assert.True(renderer.HasOverlayImage);

            // At t=16s (past 10+5=15s): auto-closed back to EVE face
            renderer.Draw(surf.Canvas, 800, 500, 16.0, 0.016);
            Assert.False(renderer.HasOverlayImage);
        }

        // Verify Muse VM URL / sandbox:// / /media/raw/ normalization to /fs/raw/...
        Assert.Equal("/fs/raw/workspace/user/files/nezuko.png",
            MuseLiveLink.TryNormalizeMuseFsRawPath("workspace/user/files/nezuko.png"));
        Assert.Equal("/fs/raw/workspace/user/files/nezuko.png",
            MuseLiveLink.TryNormalizeMuseFsRawPath("sandbox://workspace/user/files/nezuko.png"));
        Assert.Equal("/fs/raw/workspace/user/files/nezuko.png",
            MuseLiveLink.TryNormalizeMuseFsRawPath("https://74e34254-db15-4793-a0ec-536bc28cbbea.metaaivm.com/media/raw/workspace/user/files/nezuko.png"));

        // Verify real Muse delta.presentation image event triggers ImageRequested automatically
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-pres-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(tmpDir);
            using var api = new MuseApiClient();
            string? fetchedUrl = null;
            var presTools = new MuseDeviceTools(imageFetcher: (u, _) =>
            {
                fetchedUrl = u;
                return Task.FromResult<byte[]?>(pngBytes);
            });
            var gotImg = new TaskCompletionSource<MuseImageDisplayRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            presTools.ImageRequested += req => gotImg.TrySetResult(req);

            string sideUuid = MuseLiveLink.NormalizeSideChatUuid("muse-tablet", "gadget-540d1e");
            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store), sideChatSessionId: sideUuid, deviceTools: presTools);
            var buffers = new System.Collections.Concurrent.ConcurrentDictionary<string, StringBuilder>();

            string presEvent = $$"""
                {
                  "type": "event",
                  "event": "delta.presentation",
                  "payload": {
                    "session_id": "{{sideUuid}}",
                    "message_id": "pres-nezuko-1",
                    "kind": "image",
                    "display_text": "Nezuko Kamado",
                    "image_path": "workspace/user/files/nezuko.png",
                    "data": {
                      "images": [
                        {
                          "label": "Nezuko Kamado",
                          "path": "sandbox://workspace/user/files/nezuko.png",
                          "variants": { "original": "https://74e34254-db15-4793-a0ec-536bc28cbbea.metaaivm.com/media/raw/workspace/user/files/nezuko.png" }
                        }
                      ]
                    }
                  }
                }
                """;
            link.ProcessChatEventLine(presEvent, buffers);

            MuseImageDisplayRequest delivered = await gotImg.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("workspace/user/files/nezuko.png", fetchedUrl);
            Assert.Equal("Nezuko Kamado", delivered.Caption);
            Assert.Equal(pngBytes, delivered.ImageBytes);

            // Verify native Muse Space delta.presentation (kind="space_build_completed") fetches /fs/raw/workspace/ts-spaces/{slug}/index.html
            var spaceTools = new MuseDeviceTools(
                appsDirectory: Path.Combine(tmpDir, "apps"),
                imageFetcher: (u, _) => Task.FromResult<byte[]?>(
                    u == "/fs/raw/workspace/ts-spaces/horloge-tablette/index.html"
                        ? Encoding.UTF8.GetBytes("<!doctype html><html><body>12:34</body></html>")
                        : null));
            var gotSpace = new TaskCompletionSource<MuseTablet.UI.MuseWebAppRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            spaceTools.WebAppRequested += req => gotSpace.TrySetResult(req);

            using var openSpaceParams = JsonDocument.Parse("""{"name":"horloge-tablette","title":"Horloge tablette"}""");
            var openSpaceRes = await spaceTools.TryExecuteAsync("ui.open_app", openSpaceParams.RootElement, CancellationToken.None);
            Assert.Equal(true, openSpaceRes!["ok"]);
            MuseTablet.UI.MuseWebAppRequest spaceReq = await gotSpace.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("Horloge tablette", spaceReq.Title);
            Assert.Contains("12:34", spaceReq.Html);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task MuseDeviceTools_ShowVideo_And_PresentationVideoEvent_DownloadOverFsRaw()
    {
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r4", "gadget-test", "Patate"));
        Assert.Contains("\"ui.show_video\"", regJson);
        Assert.Contains("ui.show_video", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("Postures de tête", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("repos actif", MuseCredentialStore.DefaultGuideMarkdown);

        string sandboxMp4 = "sandbox://workspace/imagine_media/media-generation-nezuko-tanjiro-0-939d78ea-a3a6-4fda-9fbe-4a58d805a52d.mp4";
        Assert.Equal(
            "/fs/raw/workspace/imagine_media/media-generation-nezuko-tanjiro-0-939d78ea-a3a6-4fda-9fbe-4a58d805a52d.mp4",
            MuseLiveLink.TryNormalizeMuseFsRawPath(sandboxMp4));

        string playerHtml = MuseTablet.UI.MuseWebAppOverlay.BuildVideoPlayerHtml("clip_123.mp4", autoCloseOnEnd: true);
        Assert.Contains("src=\"clip_123.mp4\"", playerHtml);
        Assert.Contains("window.patate.close()", playerHtml);

        byte[] fakeMp4 = new byte[] { 0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m' };
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-vid-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(tmpDir);
            using var api = new MuseApiClient();
            string? fetchedUrl = null;
            var tools = new MuseDeviceTools(imageFetcher: (u, _) =>
            {
                fetchedUrl = u;
                return Task.FromResult<byte[]?>(fakeMp4);
            });
            var gotVideo = new TaskCompletionSource<MuseVideoDisplayRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            tools.VideoRequested += req => gotVideo.TrySetResult(req);

            string sideUuid = MuseLiveLink.NormalizeSideChatUuid("muse-tablet", "gadget-540d1e");
            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store), sideChatSessionId: sideUuid, deviceTools: tools);
            var buffers = new System.Collections.Concurrent.ConcurrentDictionary<string, StringBuilder>();

            string presVideoEvent = $$"""
                {
                  "type": "event",
                  "event": "delta.presentation",
                  "payload": {
                    "session_id": "{{sideUuid}}",
                    "message_id": "01a25e8b-7889-79fa-8699-3306e7599c20",
                    "kind": "video",
                    "display_text": "Vidéo Nezuko et Tanjiro",
                    "data": {
                      "videos": [
                        {
                          "byte_len": 3278472,
                          "duration_ms": 10000,
                          "height": 720,
                          "width": 1280,
                          "label": "Vidéo Nezuko et Tanjiro",
                          "mime": "video/mp4",
                          "path": "{{sandboxMp4}}",
                          "variants": {
                            "original": "https://74e34254-db15-4793-a0ec-536bc28cbbea.metaaivm.com/media/raw/workspace/imagine_media/media-generation-nezuko-tanjiro-0-939d78ea-a3a6-4fda-9fbe-4a58d805a52d.mp4"
                          }
                        }
                      ]
                    }
                  }
                }
                """;
            link.ProcessChatEventLine(presVideoEvent, buffers);

            MuseVideoDisplayRequest delivered = await gotVideo.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(sandboxMp4, fetchedUrl);
            Assert.Equal("Vidéo Nezuko et Tanjiro", delivered.Title);
            Assert.Equal("video/mp4", delivered.MimeType);
            Assert.True(delivered.AutoCloseOnEnd);
            Assert.Equal(fakeMp4, delivered.VideoBytes);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task MuseDeviceTools_SoundPlay_EmbedsFiveRealProutWavs_And_PlaysRandomlyWithoutBackToBackRepeat()
    {
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r5", "gadget-test", "Patate"));
        Assert.Contains("\"sound.play\"", regJson);
        Assert.Contains("sound.play", MuseCredentialStore.DefaultGuideMarkdown);

        // Verify all 5 real prout-*.wav samples are embedded inside MuseTablet
        Assert.Equal(5, MuseDeviceTools.EmbeddedProutCount);

        var tools = new MuseDeviceTools(rng: new Random(123));
        var played = new List<MuseSoundEffectRequest>();
        var emotions = new List<string>();
        tools.SoundRequested += req => played.Add(req);
        tools.EmotionSuggested += emo => emotions.Add(emo);

        // Trigger "prout" and aliases ("proute", "fart") — never repeats the exact same sample back-to-back
        using JsonDocument p1 = JsonDocument.Parse("""{"sound":"prout"}""");
        using JsonDocument p2 = JsonDocument.Parse("""{"sound":"fart"}""");
        using JsonDocument p3 = JsonDocument.Parse("""{}""");
        using JsonDocument p4 = JsonDocument.Parse("""{"sound":"giggle"}""");

        var r1 = await tools.TryExecuteAsync("sound.play", p1.RootElement, CancellationToken.None);
        var r2 = await tools.TryExecuteAsync("sound.play", p2.RootElement, CancellationToken.None);
        var r3 = await tools.TryExecuteAsync("sound.play", p3.RootElement, CancellationToken.None);
        var r4 = await tools.TryExecuteAsync("sound.play", p4.RootElement, CancellationToken.None);

        Assert.Equal(true, r1!["ok"]);
        Assert.Equal(true, r2!["ok"]);
        Assert.Equal(true, r3!["ok"]);
        Assert.Equal(true, r4!["ok"]);
        Assert.Equal(4, played.Count);
        Assert.All(played.Take(3), x =>
        {
            Assert.Equal("prout", x.SoundName);
            Assert.True(x.Pcm24k.Length > 4000);
        });
        Assert.False(played[0].Pcm24k.AsSpan().SequenceEqual(played[1].Pcm24k));
        Assert.False(played[1].Pcm24k.AsSpan().SequenceEqual(played[2].Pcm24k));
        Assert.Equal("giggle", played[3].SoundName);
        Assert.Contains("laugh", emotions);

        // Verify conversation.stop tool is registered, documented in guide, and fires event
        Assert.Contains("\"conversation.stop\"", regJson);
        Assert.Contains("\"camera.capture\"", regJson);
        Assert.Contains("\"head.gesture\"", regJson);
        Assert.Contains("\"head.move\"", regJson);
        Assert.Contains("\"head.look_at_face\"", regJson);
        Assert.Contains("camera.capture", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("head.gesture", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("uno.new_game", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("JAMAIS de webapp", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.Contains("conversation.stop", MuseCredentialStore.DefaultGuideMarkdown);
        Assert.True(Encoding.UTF8.GetByteCount(MuseCredentialStore.DefaultGuideMarkdown) <= MuseCredentialStore.MaxGuideUtf8Bytes);
        int stopCount = 0;
        tools.StopConversationRequested += _ => stopCount++;
        var stopRes = await tools.TryExecuteAsync("conversation.stop", p3.RootElement, CancellationToken.None);
        Assert.Equal(true, stopRes!["ok"]);
        Assert.Equal(1, stopCount);
    }

    [Fact]
    public async Task MuseDeviceTools_CameraCapture_ReturnsOfficialJpegBase64Payload_And_TriggersPreviewAndShutter()
    {
        byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
        var requestedFacings = new List<string>();
        var tools = new MuseDeviceTools(cameraCapturer: (facing, _) =>
        {
            requestedFacings.Add(facing);
            return Task.FromResult(new MuseCameraCaptureResult(fakeJpeg, facing, $"FakeCam-{facing}"));
        });

        var sounds = new List<MuseSoundEffectRequest>();
        var previews = new List<MuseImageDisplayRequest>();
        var capturedEvents = new List<MuseCameraCaptureResult>();
        tools.SoundRequested += s => sounds.Add(s);
        tools.ImageRequested += img => previews.Add(img);
        tools.CameraPhotoCaptured += p => capturedEvents.Add(p);

        // 1. Default (front) with preview
        using JsonDocument p1 = JsonDocument.Parse("{}");
        var r1 = await tools.TryExecuteAsync("camera.capture", p1.RootElement, CancellationToken.None);
        Assert.Equal(true, r1!["ok"]);
        var payload1 = Assert.IsType<Dictionary<string, object?>>(r1["payload"]);
        Assert.Equal("jpeg-base64", payload1["format"]);
        Assert.Equal("front", payload1["facing"]);
        byte[] returnedJpeg = Convert.FromBase64String(Assert.IsType<string>(payload1["data_base64"]));
        Assert.Equal(returnedJpeg.Length, payload1["bytes"]);
        Assert.True(returnedJpeg.Length >= MuseDeviceTools.MinMuseSpilloverJpegBytes);
        Assert.Equal(fakeJpeg.Length, payload1["raw_bytes"]);
        Assert.Equal(0xFF, returnedJpeg[0]);
        Assert.Equal(0xD8, returnedJpeg[1]);
        Assert.Equal(0xFF, returnedJpeg[^2]);
        Assert.Equal(0xD9, returnedJpeg[^1]);
        Assert.False(string.IsNullOrWhiteSpace(payload1["capture_id"] as string));
        Assert.False(string.IsNullOrWhiteSpace(payload1["captured_at_utc"] as string));
        Assert.Single(previews);
        Assert.Single(sounds);
        Assert.Equal("shutter", sounds[0].SoundName);
        Assert.True(sounds[0].Pcm24k.Length > 2000);

        // 2. French synonym ("arrière") with show_preview=false
        using JsonDocument p2 = JsonDocument.Parse("""{"facing":"arrière","show_preview":false}""");
        var r2 = await tools.TryExecuteAsync("camera.capture", p2.RootElement, CancellationToken.None);
        Assert.Equal(true, r2!["ok"]);
        var payload2 = Assert.IsType<Dictionary<string, object?>>(r2["payload"]);
        Assert.Equal("back", payload2["facing"]);
        Assert.Equal(new[] { "front", "back" }, requestedFacings);
        Assert.Single(previews); // No second preview because show_preview=false
        Assert.Equal(2, capturedEvents.Count);
    }

    [Fact]
    public async Task MuseDeviceTools_HeadGestureAndMove_LoadsEmbeddedGestures_And_SendsTcpJsonLines()
    {
        Assert.True(MuseHeadController.AvailableGestureNames.Count >= 6);
        Assert.True(MuseHeadController.TryGetGesture("nod_yes", out _));
        Assert.True(MuseHeadController.TryGetGesture("oui", out var nodAlias));
        Assert.Equal("nod_yes", nodAlias.Name);
        Assert.True(MuseHeadController.TryGetGesture("sleep", out var sleepGesture));
        Assert.Equal("sleep", sleepGesture.Name);
        Assert.True(MuseHeadController.TryGetGesture("wake_up", out var wakeGesture));
        Assert.Equal("wake_up", wakeGesture.Name);

        var sentLines = new List<string>();
        var head = new MuseHeadController(
            tcpSender: (_, _, line, _) => { sentLines.Add(line); return Task.FromResult("{\"ok\":true}"); },
            endpointResolver: () => ("192.168.0.99", 9080));
        var tools = new MuseDeviceTools(headController: head);

        var emotions = new List<string>();
        tools.EmotionSuggested += e => emotions.Add(e);

        using JsonDocument gParams = JsonDocument.Parse("""{"gesture":"excited_wiggle"}""");
        var gRes = await tools.TryExecuteAsync("head.gesture", gParams.RootElement, CancellationToken.None);
        Assert.Equal(true, gRes!["ok"]);
        var gPayload = Assert.IsType<Dictionary<string, object?>>(gRes["payload"]);
        Assert.Equal(true, gPayload["head_connected"]);
        Assert.Contains("laugh", emotions);
        Assert.Single(sentLines);
        Assert.StartsWith("{\"moves\":[", sentLines[0]);
        Assert.EndsWith("\n", sentLines[0]);

        using JsonDocument mParams = JsonDocument.Parse("""{"yaw":-15,"pitch":10}""");
        var mRes = await tools.TryExecuteAsync("head.move", mParams.RootElement, CancellationToken.None);
        Assert.Equal(true, mRes!["ok"]);
        Assert.Equal(2, sentLines.Count);
        Assert.Contains("\"yaw\":-15", sentLines[1]);
        // head.move pitch=10 est un décalage depuis le repos actif +45 -> envoyé +55.
        Assert.Contains("\"pitch\":55", sentLines[1]);

        // Gestes : pitch et yaw relatifs à la dernière pose (ici yaw=-15, pitch=-35 après head.move).
        static double[] SentPitches(string line)
        {
            using JsonDocument sent = JsonDocument.Parse(line);
            return sent.RootElement.GetProperty("moves").EnumerateArray()
                .Select(k => k.GetProperty("pitch").GetDouble()).ToArray();
        }
        static double[] SentYaws(string line)
        {
            using JsonDocument sent = JsonDocument.Parse(line);
            return sent.RootElement.GetProperty("moves").EnumerateArray()
                .Select(k => k.GetProperty("yaw").GetDouble()).ToArray();
        }

        using JsonDocument nParams = JsonDocument.Parse("""{"gesture":"nod_yes"}""");
        var nRes = await tools.TryExecuteAsync("head.gesture", nParams.RootElement, CancellationToken.None);
        Assert.Equal(true, nRes!["ok"]);
        Assert.Equal(new[] { 55.0, 46.0, 55.0, 46.0, 55.0 }, SentPitches(sentLines[^1]));
        Assert.Equal(new[] { -15.0, -15.0, -15.0, -15.0, -15.0 }, SentYaws(sentLines[^1]));

        // head.move avec yaw seul ne doit pas inclure "pitch" (préserve le Tilt courant).
        using JsonDocument yawOnlyParams = JsonDocument.Parse("""{"yaw":-25}""");
        var yawOnlyRes = await tools.TryExecuteAsync("head.move", yawOnlyParams.RootElement, CancellationToken.None);
        Assert.Equal(true, yawOnlyRes!["ok"]);
        Assert.Contains("\"yaw\":-25", sentLines[^1]);
        Assert.DoesNotContain("\"pitch\"", sentLines[^1]);

        // sleep envoie {"sleep":true} (descente douce -66° puis FULL_OFF), wake_up envoie {"sleep":false} (repos actif -45°).
        using JsonDocument sParams = JsonDocument.Parse("""{"gesture":"sleep"}""");
        var sRes = await tools.TryExecuteAsync("head.gesture", sParams.RootElement, CancellationToken.None);
        Assert.Equal(true, sRes!["ok"]);
        Assert.Equal("{\"sleep\":true}\n", sentLines[^1]);

        using JsonDocument wParams = JsonDocument.Parse("""{"gesture":"wake_up"}""");
        var wRes = await tools.TryExecuteAsync("head.gesture", wParams.RootElement, CancellationToken.None);
        Assert.Equal(true, wRes!["ok"]);
        Assert.Equal("{\"sleep\":false}\n", sentLines[^1]);

        // Vérifie aussi que les pistes sleep / wake_up embarquées ciblent bien +24° et +45° (jamais 0°).
        await head.SendMovesAsync(sleepGesture.MovesJson, applyAnchorYaw: false, gestureName: sleepGesture.Name);
        Assert.Equal(24.0, SentPitches(sentLines[^1])[^1]);
        await head.SendMovesAsync(wakeGesture.MovesJson, applyAnchorYaw: false, gestureName: wakeGesture.Name);
        Assert.Equal(45.0, SentPitches(sentLines[^1])[^1]);

        // Webapp interactive ouverte : la tête ne doit pas bouger (garde-fou tools).
        int sentBeforeWebApp = sentLines.Count;
        using JsonDocument showParams = JsonDocument.Parse("""{"title":"Jeu test","html":"<h1>Jeu</h1>"}""");
        var showRes = await tools.TryExecuteAsync("ui.show_html", showParams.RootElement, CancellationToken.None);
        Assert.Equal(true, showRes!["ok"]);

        using JsonDocument blockedParams = JsonDocument.Parse("""{"gesture":"nod_yes"}""");
        var blockedRes = await tools.TryExecuteAsync("head.gesture", blockedParams.RootElement, CancellationToken.None);
        Assert.Equal(false, blockedRes!["ok"]);
        Assert.Contains("Webapp interactive ouverte", blockedRes["error"]?.ToString() ?? "");
        Assert.Equal(sentBeforeWebApp, sentLines.Count); // rien n'a été envoyé à la tête

        using JsonDocument closeParams = JsonDocument.Parse("""{}""");
        var closeRes2 = await tools.TryExecuteAsync("ui.close", closeParams.RootElement, CancellationToken.None);
        Assert.Equal(true, closeRes2!["ok"]);

        var afterCloseRes = await tools.TryExecuteAsync("head.gesture", blockedParams.RootElement, CancellationToken.None);
        Assert.Equal(true, afterCloseRes!["ok"]);
        Assert.Equal(sentBeforeWebApp + 1, sentLines.Count);

        // Réglages ouverts : même garde, rien n'est envoyé à la tête.
        using JsonDocument settingsParams = JsonDocument.Parse("""{"tab":"audio"}""");
        var settingsRes = await tools.TryExecuteAsync("ui.show_settings", settingsParams.RootElement, CancellationToken.None);
        Assert.Equal(true, settingsRes!["ok"]);
        int sentBeforeSettings = sentLines.Count;
        var blockedSettingsRes = await tools.TryExecuteAsync("head.gesture", blockedParams.RootElement, CancellationToken.None);
        Assert.Equal(false, blockedSettingsRes!["ok"]);
        Assert.Contains("Réglages ouverts", blockedSettingsRes["error"]?.ToString() ?? "");
        Assert.Equal(sentBeforeSettings, sentLines.Count);

        // Mode sommeil du cou : commandes {"sleep":true/false} au serveur Go.
        var sleepOnRes = await head.SendSleepModeAsync(true, CancellationToken.None);
        Assert.True(sleepOnRes.Connected);
        Assert.Contains("\"sleep\":true", sentLines[^1]);
        var sleepOffRes = await head.SendSleepModeAsync(false, CancellationToken.None);
        Assert.True(sleepOffRes.Connected);
        Assert.Contains("\"sleep\":false", sentLines[^1]);
    }

    [Fact]
    public void IdleController_TiredShown_TransitionsWithActivity()
    {
        // Le repos tête pitch 0 se déclenche dès le stade fatigué (45 min),
        // et revient au repos actif dès la première activité.
        var idle = new TabletApp.UI.IdleController(TimeSpan.FromMinutes(45), TimeSpan.FromMinutes(60));
        Assert.False(idle.IsTiredShown);
        Assert.False(idle.PollTired(TimeSpan.FromMinutes(44)));
        Assert.False(idle.IsTiredShown);
        Assert.True(idle.PollTired(TimeSpan.FromMinutes(45)));
        Assert.True(idle.IsTiredShown);
        idle.NotifyActivity(TimeSpan.FromMinutes(46));
        Assert.False(idle.IsTiredShown);
    }

    [Fact]
    public async Task MuseDeviceTools_GamePlayRobloxAndSwitch_OrchestratesImacMoonlightAndFrameInput()
    {
        // Payloads/URL Samsung Tizen + parsing d'entrée HDMI + mapping d'app ADB.
        Assert.Contains("KEY_HDMI2", MuseSamsungTvClient.BuildRemoteKeyPayload("KEY_HDMI2"));
        Assert.Contains("ms.remote.control", MuseSamsungTvClient.BuildRemoteKeyPayload("KEY_HDMI2"));
        Assert.Contains("token=abc123", MuseSamsungTvClient.BuildConnectUri("192.168.0.66", "abc123").ToString());
        Assert.DoesNotContain("token=", MuseSamsungTvClient.BuildConnectUri("192.168.0.66", null).ToString());
        // Canal local Frame : KEY_HDMIn est ignoré sur les Frame récentes, on
        // lance l'entrée par launch.extsource (vérifié sur la TV du salon).
        string bffPayload = MuseSamsungTvClient.BuildMobileBffEmitPayload("launch.extsource", "3", "s/source.layer.hdmi@HDMI2");
        Assert.Contains("ms.channel.emit", bffPayload);
        Assert.Contains("/sec/tv/appdata/mobilebff", bffPayload);
        Assert.Contains("launch.extsource", bffPayload);
        Assert.Contains("s/source.layer.hdmi@HDMI2", bffPayload);
        Assert.Contains("com.samsung.tv.mobilebff", MuseSamsungTvClient.BuildMobileBffConnectUri("192.168.0.66").ToString());
        using JsonDocument sourcesDoc = JsonDocument.Parse("[{\"sourceId\":\"s/source.layer.tv@TV\",\"title\":\"TV\"},{\"sourceId\":\"s/source.layer.hdmi@HDMI1\",\"title\":\"Google TV\"},{\"sourceId\":\"s/source.layer.hdmi@HDMI2\",\"title\":\"iMac\"}]");
        Assert.Equal("s/source.layer.hdmi@HDMI2", MuseSamsungTvClient.FindMobileBffInputId(sourcesDoc.RootElement, 2, tiles: false));
        using JsonDocument tilesDoc = JsonDocument.Parse("[{\"appId\":\"s/source.layer.hdmi@HDMI1/1\",\"title\":\"Google TV\"}]");
        Assert.Equal("s/source.layer.hdmi@HDMI1/1", MuseSamsungTvClient.FindMobileBffInputId(tilesDoc.RootElement, 1, tiles: true));
        string bffRaw = JsonSerializer.Serialize(new { @event = "/sec/tv/appdata/mobilebff", data = "{\"id\":\"launch.extsource\",\"seqId\":\"3\",\"statusCode\":\"100\",\"response\":{\"status\":\"ok\"}}" });
        Assert.True(MuseSamsungTvClient.TryParseMobileBffMessage(bffRaw, out string? bffOuter, out JsonElement bffInner));
        Assert.Equal("/sec/tv/appdata/mobilebff", bffOuter);
        Assert.True(MuseSamsungTvClient.IsMobileBffOk(bffInner));
        Assert.True(MuseDeviceTools.TryParseHdmiInput("hdmi2", out int hdmi2));
        Assert.Equal(2, hdmi2);
        Assert.False(MuseDeviceTools.TryParseHdmiInput("hdmi9", out _));
        Assert.Equal("com.limelight", MuseAndroidTvAdbClient.ResolveTvAppPackage("Moonlight"));

        var devices = new List<MuseCastDevice>
        {
            new("65\" The Frame", "192.168.0.66", 8009, "Samsung Frame"),
            new("Télé du bas", "192.168.0.22", 8009, "Google TV Streamer"),
        };
        var cast = new MuseChromecastClient(
            discoverOverride: _ => Task.FromResult<IReadOnlyList<MuseCastDevice>>(devices));
        var adbCommands = new List<string>();
        var adb = new MuseAndroidTvAdbClient(shellOverride: (ip, cmd, ct) =>
        {
            adbCommands.Add(cmd);
            return Task.FromResult(cmd.StartsWith("pm list packages", StringComparison.Ordinal)
                ? "package:com.limelight\n"
                : "Events injected: 1\n");
        });
        var samsungInputs = new List<int>();
        var samsung = new MuseSamsungTvClient(
            stateDirectory: Path.GetTempPath(),
            switchOverride: (ip, hdmi, ct) =>
            {
                samsungInputs.Add(hdmi);
                return Task.FromResult(new MuseSamsungSwitchResult(true, $"HDMI{hdmi} OK", ip, hdmi));
            });
        var imacCommands = new List<string>();
        var imac = new MuseImacClient(
            stateDirectory: Path.GetTempPath(),
            runOverride: (cmd, ct) =>
            {
                imacCommands.Add(cmd);
                return Task.FromResult("RUNNING");
            });
        var tools = new MuseDeviceTools(
            chromecastClient: cast,
            androidTvAdbClient: adb,
            samsungTvClient: samsung,
            imacClient: imac);

        using JsonDocument empty = JsonDocument.Parse("{}");

        // Roblox : iMac prêt, puis Frame -> HDMI2 (iMac).
        var robloxRes = await tools.TryExecuteAsync("game.play_roblox", empty.RootElement, CancellationToken.None);
        Assert.Equal(true, robloxRes!["ok"]);
        Assert.Equal(new[] { 2 }, samsungInputs);

        // Switch : source iMac (Sunshine), Moonlight sur la Télé du bas, Frame -> HDMI1.
        var switchRes = await tools.TryExecuteAsync("game.play_switch", empty.RootElement, CancellationToken.None);
        Assert.Equal(true, switchRes!["ok"]);
        Assert.Equal(new[] { 2, 1 }, samsungInputs);
        Assert.Contains(adbCommands, c => c.Contains("monkey -p com.limelight", StringComparison.Ordinal));
        Assert.Contains(imacCommands, c => c.Contains("Sunshine", StringComparison.Ordinal));
    }

    [Fact]
    public void MuseSamsungTvClient_MacWolAndPowerStateHelpers_ParseAndBuildCorrectly()
    {
        Assert.True(MuseSamsungTvClient.TryParseMacAddress("AA:BB:CC:DD:EE:FF", out byte[] mac1));
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }, mac1);
        Assert.True(MuseSamsungTvClient.TryParseMacAddress("aa-bb-cc-dd-ee-ff", out byte[] mac2));
        Assert.Equal(mac1, mac2);
        Assert.True(MuseSamsungTvClient.TryParseMacAddress("aabb.ccdd.eeff", out byte[] mac3));
        Assert.Equal(mac1, mac3);
        Assert.False(MuseSamsungTvClient.TryParseMacAddress("", out _));
        Assert.False(MuseSamsungTvClient.TryParseMacAddress("00:00:00:00:00:00", out _));
        Assert.False(MuseSamsungTvClient.TryParseMacAddress("FF:FF:FF:FF:FF:FF", out _));
        Assert.False(MuseSamsungTvClient.TryParseMacAddress("ZZ:BB:CC:DD:EE:FF", out _));
        Assert.False(MuseSamsungTvClient.TryParseMacAddress("AA:BB:CC:DD:EE", out _));

        byte[] packet = MuseSamsungTvClient.BuildMagicPacket(mac1);
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        for (int rep = 0; rep < 16; rep++)
        {
            Assert.Equal(mac1, packet[(6 + rep * 6)..(6 + (rep + 1) * 6)]);
        }

        IReadOnlyList<System.Net.IPAddress> targets = MuseSamsungTvClient.BuildWolBroadcastAddresses("192.168.0.66");
        Assert.Contains(System.Net.IPAddress.Broadcast, targets);
        Assert.Contains(System.Net.IPAddress.Parse("192.168.0.255"), targets);

        Assert.Equal(new Uri("http://192.168.0.66:8001/api/v2/"), MuseSamsungTvClient.BuildDeviceInfoUri("192.168.0.66"));
        Assert.Equal(MuseSamsungPowerState.On, MuseSamsungTvClient.ParsePowerStateFromDeviceInfo("{\"device\":{\"PowerState\":\"on\"}}"));
        Assert.Equal(MuseSamsungPowerState.Standby, MuseSamsungTvClient.ParsePowerStateFromDeviceInfo("{\"device\":{\"powerState\":\"standby\"}}"));
        Assert.Equal(MuseSamsungPowerState.Standby, MuseSamsungTvClient.ParsePowerStateFromDeviceInfo("{\"device\":{\"PowerState\":\"off\"}}"));
        Assert.Equal(MuseSamsungPowerState.Unknown, MuseSamsungTvClient.ParsePowerStateFromDeviceInfo("{\"device\":{\"name\":\"Frame\"}}"));
        Assert.Equal(MuseSamsungPowerState.Unknown, MuseSamsungTvClient.ParsePowerStateFromDeviceInfo("not-json"));
    }

    [Fact]
    public async Task MuseSamsungTvClient_AutoPowerOn_HandlesAlreadyOnStandbyDeepSleepAndFallbacks()
    {
        static string NewTempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "muse-samsung-pwr-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        string d1 = NewTempDir();
        string d2 = NewTempDir();
        string d3 = NewTempDir();
        string d4 = NewTempDir();
        string d5 = NewTempDir();
        string d6 = NewTempDir();
        string d7 = NewTempDir();
        string d8 = NewTempDir();
        try
        {
            // 1. Déjà allumée : aucun WoL, aucun KEY_POWER, aucun délai, pas de double bascule, message inchangé.
            {
                int wol = 0, pwr = 0, delays = 0, bff = 0, remote = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d1,
                    probePowerStateOverride: (_, _) => Task.FromResult(MuseSamsungPowerState.On),
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => { delays++; return Task.CompletedTask; },
                    mobileBffOverride: (ip, hdmi, _) => { bff++; return Task.FromResult(new MuseSamsungSwitchResult(true, "BFF OK", ip, hdmi)); },
                    remoteSwitchOverride: (ip, hdmi, _) => { remote++; return Task.FromResult(new MuseSamsungSwitchResult(true, "REMOTE OK", ip, hdmi)); });
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal("BFF OK", res.Message);
                Assert.Equal(0, wol);
                Assert.Equal(0, pwr);
                Assert.Equal(0, delays);
                Assert.Equal(1, bff);
                Assert.Equal(0, remote);
            }

            // 2. Veille profonde (injoignable) + MAC configurée : WoL -> poll -> On -> MobileBFF échoue -> repli télécommande.
            {
                File.WriteAllText(Path.Combine(d2, "samsung-frame.json"), "{\"mac\":\"AA:BB:CC:DD:EE:FF\",\"wolPort\":9,\"wakeTimeoutSeconds\":6}");
                int probes = 0, wol = 0, pwr = 0, bff = 0, remote = 0;
                var events = new List<string>();
                var client = new MuseSamsungTvClient(
                    stateDirectory: d2,
                    probePowerStateOverride: (_, _) =>
                    {
                        probes++;
                        return Task.FromResult(probes < 3 ? MuseSamsungPowerState.Unreachable : MuseSamsungPowerState.On);
                    },
                    sendWolOverride: (mac, ip, port, _) =>
                    {
                        wol++;
                        events.Add("wol");
                        Assert.Equal(9, port);
                        Assert.Equal("192.168.0.66", ip);
                        return Task.CompletedTask;
                    },
                    sendPowerKeyOverride: (_, _) => { pwr++; events.Add("key_power"); return Task.FromResult(true); },
                    delayOverride: (_, _) => Task.CompletedTask,
                    mobileBffOverride: (ip, hdmi, _) =>
                    {
                        bff++;
                        events.Add("bff");
                        return Task.FromResult(new MuseSamsungSwitchResult(false, "BFF fail", ip, hdmi));
                    },
                    remoteSwitchOverride: (ip, hdmi, _) =>
                    {
                        remote++;
                        events.Add("remote");
                        return Task.FromResult(new MuseSamsungSwitchResult(true, "REMOTE OK", ip, hdmi));
                    });
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal(1, wol);
                Assert.Equal(0, pwr);
                Assert.Equal(1, bff);
                Assert.Equal(1, remote);
                Assert.Equal(new[] { "wol", "bff", "remote" }, events);
                Assert.Contains("Wake-on-LAN", res.Message);
            }

            // 3. Mode Art / standby sans MAC mais avec token enregistré : KEY_POWER une fois, puis MobileBFF.
            {
                File.WriteAllText(Path.Combine(d3, "samsung-frame-token.txt"), "saved-token");
                int probes = 0, wol = 0, pwr = 0, bff = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d3,
                    probePowerStateOverride: (_, _) =>
                    {
                        probes++;
                        return Task.FromResult(probes == 1 ? MuseSamsungPowerState.Standby : MuseSamsungPowerState.On);
                    },
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => Task.CompletedTask,
                    mobileBffOverride: (ip, hdmi, _) => { bff++; return Task.FromResult(new MuseSamsungSwitchResult(true, "BFF OK", ip, hdmi)); },
                    remoteSwitchOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(true, "REMOTE OK", ip, hdmi)));
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal(0, wol);
                Assert.Equal(1, pwr);
                Assert.Equal(1, bff);
                Assert.Contains("KEY_POWER", res.Message);
            }

            // 4. Mode Art / standby + MAC : WoL suffit à passer à On -> pas de KEY_POWER.
            {
                File.WriteAllText(Path.Combine(d4, "samsung-frame.json"), "{\"mac\":\"11:22:33:44:55:66\"}");
                File.WriteAllText(Path.Combine(d4, "samsung-frame-token.txt"), "saved-token");
                int probes = 0, wol = 0, pwr = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d4,
                    probePowerStateOverride: (_, _) =>
                    {
                        probes++;
                        return Task.FromResult(probes == 1 ? MuseSamsungPowerState.Standby : MuseSamsungPowerState.On);
                    },
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => Task.CompletedTask,
                    mobileBffOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(true, "BFF OK", ip, hdmi)));
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal(1, wol);
                Assert.Equal(0, pwr);
            }

            // 5. Standby sans MAC et sans token : aucun KEY_POWER (pas de popup de pairing), rappel samsung-frame.json en cas d'échec.
            {
                int wol = 0, pwr = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d5,
                    probePowerStateOverride: (_, _) => Task.FromResult(MuseSamsungPowerState.Standby),
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => Task.CompletedTask,
                    mobileBffOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(false, "BFF fail", ip, hdmi)),
                    remoteSwitchOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(false, "Remote fail", ip, hdmi)));
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.False(res.Ok);
                Assert.Equal(0, wol);
                Assert.Equal(0, pwr);
                Assert.Contains("samsung-frame.json", res.Message);
            }

            // 6. Veille profonde + MAC : se réveille en Standby, puis KEY_POWER grâce au token enregistré.
            {
                File.WriteAllText(Path.Combine(d6, "samsung-frame.json"), "{\"mac\":\"AA:BB:CC:DD:EE:FF\",\"wakeTimeoutSeconds\":6}");
                File.WriteAllText(Path.Combine(d6, "samsung-frame-token.txt"), "saved-token");
                int probes = 0, wol = 0, pwr = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d6,
                    probePowerStateOverride: (_, _) =>
                    {
                        probes++;
                        return Task.FromResult(probes switch
                        {
                            1 => MuseSamsungPowerState.Unreachable,
                            2 => MuseSamsungPowerState.Standby,
                            _ => MuseSamsungPowerState.On,
                        });
                    },
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => Task.CompletedTask,
                    mobileBffOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(true, "BFF OK", ip, hdmi)));
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal(1, wol);
                Assert.Equal(1, pwr);
                Assert.Contains("Wake-on-LAN et KEY_POWER", res.Message);
            }

            // 7. Etat Unknown (HTTP 8001 sans PowerState) : aucun WoL, aucun KEY_POWER, aucun délai.
            {
                File.WriteAllText(Path.Combine(d7, "samsung-frame.json"), "{\"mac\":\"AA:BB:CC:DD:EE:FF\"}");
                File.WriteAllText(Path.Combine(d7, "samsung-frame-token.txt"), "saved-token");
                int wol = 0, pwr = 0, delays = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d7,
                    probePowerStateOverride: (_, _) => Task.FromResult(MuseSamsungPowerState.Unknown),
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => { delays++; return Task.CompletedTask; },
                    mobileBffOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(true, "BFF OK", ip, hdmi)));
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal(0, wol);
                Assert.Equal(0, pwr);
                Assert.Equal(0, delays);
            }

            // 8. autoPowerOn=false : aucune sonde d'alimentation, aucun WoL, aucun KEY_POWER.
            {
                File.WriteAllText(Path.Combine(d7, "samsung-frame.json"), "{\"mac\":\"AA:BB:CC:DD:EE:FF\",\"autoPowerOn\":false}");
                int wol = 0, pwr = 0, probes = 0;
                var client = new MuseSamsungTvClient(
                    stateDirectory: d7,
                    probePowerStateOverride: (_, _) => { probes++; return Task.FromResult(MuseSamsungPowerState.Standby); },
                    sendWolOverride: (_, _, _, _) => { wol++; return Task.CompletedTask; },
                    sendPowerKeyOverride: (_, _) => { pwr++; return Task.FromResult(true); },
                    delayOverride: (_, _) => Task.CompletedTask,
                    mobileBffOverride: (ip, hdmi, _) => Task.FromResult(new MuseSamsungSwitchResult(true, "BFF OK", ip, hdmi)));
                MuseSamsungSwitchResult res = await client.SwitchInputAsync("192.168.0.66", 2);
                Assert.True(res.Ok);
                Assert.Equal(0, probes);
                Assert.Equal(0, wol);
                Assert.Equal(0, pwr);
            }

            // 9. Repli IP de samsung-frame.json dans game.play_roblox quand Cast mDNS ne voit pas la TV éteinte.
            {
                File.WriteAllText(Path.Combine(d8, "samsung-frame.json"), "{\"ip\":\"192.168.0.66\",\"mac\":\"AA:BB:CC:DD:EE:FF\"}");
                var cast = new MuseChromecastClient(discoverOverride: _ => Task.FromResult<IReadOnlyList<MuseCastDevice>>(Array.Empty<MuseCastDevice>()));
                var switchedIps = new List<(string Ip, int Hdmi)>();
                var samsung = new MuseSamsungTvClient(
                    stateDirectory: d8,
                    switchOverride: (ip, hdmi, _) =>
                    {
                        switchedIps.Add((ip, hdmi));
                        return Task.FromResult(new MuseSamsungSwitchResult(true, "HDMI2 OK", ip, hdmi));
                    });
                var imac = new MuseImacClient(stateDirectory: d8, runOverride: (_, _) => Task.FromResult("RUNNING"));
                var tools = new MuseDeviceTools(chromecastClient: cast, samsungTvClient: samsung, imacClient: imac);
                using JsonDocument empty = JsonDocument.Parse("{}");
                var res = await tools.TryExecuteAsync("game.play_roblox", empty.RootElement, CancellationToken.None);
                Assert.Equal(true, res!["ok"]);
                Assert.Single(switchedIps);
                Assert.Equal(("192.168.0.66", 2), switchedIps[0]);
            }
        }
        finally
        {
            foreach (string d in new[] { d1, d2, d3, d4, d5, d6, d7, d8 })
            {
                try { Directory.Delete(d, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task MuseTvDeviceStore_DiscoveryMigrationArpAndGenericTools_WorkEndToEnd()
    {
        string dirLegacy = Path.Combine(Path.GetTempPath(), "muse-tv-leg-" + Guid.NewGuid().ToString("N"));
        string dirMain = Path.Combine(Path.GetTempPath(), "muse-tv-main-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirLegacy);
        Directory.CreateDirectory(dirMain);
        try
        {
            // 1. Migration transparente depuis samsung-frame.json + token existant.
            File.WriteAllText(Path.Combine(dirLegacy, "samsung-frame.json"),
                "{\"ip\":\"192.168.0.66\",\"mac\":\"aa-bb-cc-dd-ee-ff\",\"autoPowerOn\":true,\"wolPort\":9,\"wakeTimeoutSeconds\":12}");
            File.WriteAllText(Path.Combine(dirLegacy, "samsung-frame-token.txt"), "legacy-token");
            var legacyStore = new MuseTvDeviceStore(dirLegacy);
            MuseTvDevice? migrated = legacyStore.Resolve(null, MuseTvDevice.TypeSamsung);
            Assert.NotNull(migrated);
            Assert.Equal("192.168.0.66", migrated!.Ip);
            Assert.Equal("AA:BB:CC:DD:EE:FF", migrated.Mac);
            Assert.Equal("samsung-frame-token.txt", migrated.TokenFile);
            Assert.True(migrated.Paired);

            // 2. Parsing ARP + ParseDeviceInfo (wifiMac)
            string arp = """
                Interface: 192.168.0.52 --- 0x5
                  Internet Address      Physical Address      Type
                  192.168.0.66          aa-bb-cc-dd-ee-ff     dynamic
                  192.168.0.22          11-22-33-44-55-66     dynamic
                """;
            Assert.Equal("AA:BB:CC:DD:EE:FF", MuseTvDeviceStore.ParseMacFromArpOutput(arp, "192.168.0.66"));
            Assert.Equal("11:22:33:44:55:66", MuseTvDeviceStore.ParseMacFromArpOutput(arp, "192.168.0.22"));
            Assert.Null(MuseTvDeviceStore.ParseMacFromArpOutput(arp, "192.168.0.99"));

            MuseSamsungDeviceInfo? info = MuseSamsungTvClient.ParseDeviceInfo(
                "{\"name\":\"65\\\" The Frame\",\"device\":{\"modelName\":\"QN65LS03C\",\"PowerState\":\"on\",\"wifiMac\":\"70:11:22:33:44:55\"}}");
            Assert.NotNull(info);
            Assert.Equal("65\" The Frame", info!.Name);
            Assert.Equal("QN65LS03C", info.ModelName);
            Assert.Equal(MuseSamsungPowerState.On, info.PowerState);
            Assert.Equal("70:11:22:33:44:55", info.WifiMac);

            // 3. Upsert, MAJ IP par MAC (DHCP), Rename, Discovery matching & Delete.
            var store = new MuseTvDeviceStore(
                dirMain,
                discoverOverride: _ => Task.FromResult<IReadOnlyList<MuseTvDiscoveryEntry>>(new[]
                {
                    new MuseTvDiscoveryEntry("The Frame", MuseTvDevice.TypeSamsung, "192.168.0.77", "AA:BB:CC:DD:EE:FF", "QN65LS03C", MuseSamsungPowerState.On),
                    new MuseTvDiscoveryEntry("Télé du bas", MuseTvDevice.TypeGoogleTv, "192.168.0.22", "11:22:33:44:55:66", "Google TV", MuseSamsungPowerState.On),
                }));

            MuseTvDevice sam = store.Upsert(new MuseTvDevice
            {
                Name = "TV Salon",
                Type = MuseTvDevice.TypeSamsung,
                Ip = "192.168.0.66",
                Mac = "aa:bb:cc:dd:ee:ff",
            });
            Assert.Equal("AA:BB:CC:DD:EE:FF", sam.Mac);
            Assert.Equal($"samsung-{sam.Id}-token.txt", sam.TokenFile);

            // MAJ IP par MAC (même appareil, nouvelle IP DHCP)
            MuseTvDevice samUpdated = store.Upsert(new MuseTvDevice
            {
                Name = "TV Salon",
                Type = MuseTvDevice.TypeSamsung,
                Ip = "192.168.0.77",
                Mac = "AA:BB:CC:DD:EE:FF",
            });
            Assert.Equal(sam.Id, samUpdated.Id);
            Assert.Equal("192.168.0.77", samUpdated.Ip);
            Assert.Single(store.List());

            MuseTvDevice gtv = store.Upsert(new MuseTvDevice
            {
                Name = "Télé du bas",
                Type = MuseTvDevice.TypeGoogleTv,
                Ip = "192.168.0.22",
                Mac = "11:22:33:44:55:66",
            });
            Assert.NotNull(store.Rename(gtv.Id, "Google Salon"));
            Assert.Equal("Google Salon", store.Resolve("google salon", MuseTvDevice.TypeGoogleTv)?.Name);

            IReadOnlyList<MuseTvDiscoveryEntry> disc = await store.DiscoverLanTvsAsync();
            Assert.Equal(2, disc.Count);
            Assert.All(disc, d => Assert.NotNull(d.AlreadySavedId));
            Assert.Contains("TV Salon (samsung)", store.BuildContextSummary());
            Assert.Contains("Google Salon (google_tv)", store.BuildContextSummary());

            // 4. Outils génériques tv.list_devices, tv.switch_input(device, power_on=false), tv.launch_app.
            int probes = 0, bff = 0;
            var samsung = new MuseSamsungTvClient(
                stateDirectory: dirMain,
                probePowerStateOverride: (_, _) => { probes++; return Task.FromResult(MuseSamsungPowerState.Standby); },
                mobileBffOverride: (ip, hdmi, _) =>
                {
                    bff++;
                    Assert.Equal("192.168.0.77", ip);
                    Assert.Equal(1, hdmi);
                    return Task.FromResult(new MuseSamsungSwitchResult(true, "HDMI1 OK", ip, hdmi));
                });
            var adbCalls = new List<(string Ip, string Cmd)>();
            var adb = new MuseAndroidTvAdbClient(shellOverride: (ip, cmd, _) =>
            {
                adbCalls.Add((ip, cmd));
                return Task.FromResult(cmd.StartsWith("pm list packages", StringComparison.Ordinal)
                    ? "package:com.crunchyroll.crunchyroid\n"
                    : "Events injected: 1\n");
            });
            var cast = new MuseChromecastClient(discoverOverride: _ => Task.FromResult<IReadOnlyList<MuseCastDevice>>(Array.Empty<MuseCastDevice>()));
            var routines = new MuseRoutineStore(dirMain);
            var tools = new MuseDeviceTools(
                appsDirectory: Path.Combine(dirMain, "apps"),
                routineStore: routines,
                chromecastClient: cast,
                androidTvAdbClient: adb,
                samsungTvClient: samsung,
                tvDeviceStore: store);

            using JsonDocument empty = JsonDocument.Parse("{}");
            var listRes = await tools.TryExecuteAsync("tv.list_devices", empty.RootElement, CancellationToken.None);
            Assert.Equal(true, listRes!["ok"]);
            Assert.Equal(2, ((Dictionary<string, object?>)listRes["payload"]!)["count"]);

            using JsonDocument swJson = JsonDocument.Parse("{\"device\":\"TV Salon\",\"input\":\"hdmi1\",\"power_on\":false}");
            var swRes = await tools.TryExecuteAsync("tv.switch_input", swJson.RootElement, CancellationToken.None);
            Assert.Equal(true, swRes!["ok"]);
            Assert.Equal(0, probes); // power_on=false saute la sonde d'allumage
            Assert.Equal(1, bff);

            using JsonDocument appJson = JsonDocument.Parse("{\"device\":\"Google Salon\",\"app\":\"crunchyroll\"}");
            var appRes = await tools.TryExecuteAsync("tv.launch_app", appJson.RootElement, CancellationToken.None);
            Assert.Equal(true, appRes!["ok"]);
            Assert.Contains(adbCalls, c => c.Ip == "192.168.0.22");

            // 5. Automation à la demande (trigger="command") : pas de time requis, jamais tirée par FindNextDue, index compact.
            using JsonDocument cmdJson = JsonDocument.Parse(
                "{\"id\":\"demarrer-roblox\",\"label\":\"Démarrer Roblox\",\"trigger\":\"command\",\"triggers\":\"démarrer roblox, jouer à roblox\",\"prompt\":\"Allume TV Salon sur HDMI1 puis lance Roblox.\"}");
            var cmdRes = await tools.TryExecuteAsync("routine.set", cmdJson.RootElement, CancellationToken.None);
            Assert.Equal(true, cmdRes!["ok"]);
            Assert.Null(routines.FindNextDue(DateTime.Now, isAmbientDark: false));
            string? idx = routines.BuildCommandIndex();
            Assert.NotNull(idx);
            Assert.Contains("demarrer-roblox", idx);
            Assert.Contains("démarrer roblox", idx);

            var rList = await tools.TryExecuteAsync("routine.list", empty.RootElement, CancellationToken.None);
            Assert.Equal(true, rList!["ok"]);

            // 6. Onglet TV dans MuseSettingsPanel (pas de chevauchement d'onglets à 1024 px + hit testing).
            var tabs = new[]
            {
                MuseTablet.UI.SettingsTab.Head,
                MuseTablet.UI.SettingsTab.Audio,
                MuseTablet.UI.SettingsTab.Stt,
                MuseTablet.UI.SettingsTab.Tv,
                MuseTablet.UI.SettingsTab.Routines,
                MuseTablet.UI.SettingsTab.Spotify,
            };
            for (int i = 0; i < tabs.Length; i++)
            {
                SkiaSharp.SKRect r1 = MuseTablet.UI.MuseSettingsPanel.TabRect(1024, tabs[i]);
                for (int j = i + 1; j < tabs.Length; j++)
                {
                    SkiaSharp.SKRect r2 = MuseTablet.UI.MuseSettingsPanel.TabRect(1024, tabs[j]);
                    Assert.False(r1.IntersectsWith(r2), $"Tabs {tabs[i]} and {tabs[j]} overlap!");
                }
            }
            using var panel = new MuseTablet.UI.MuseSettingsPanel();
            panel.ActiveTab = MuseTablet.UI.SettingsTab.Tv;
            panel.SyncTvState(store);
            panel.SetDetectedTvs(new[]
            {
                new MuseTvDiscoveryEntry("TV Chambre", MuseTvDevice.TypeGoogleTv, "192.168.0.88", "22:33:44:55:66:77", "Google TV", MuseSamsungPowerState.On),
            });
            SkiaSharp.SKRect detectRect = MuseTablet.UI.MuseSettingsPanel.TvDetectButtonRect(1024);
            Assert.Equal(MuseTablet.UI.SettingsHitKind.TvDetect, panel.HitTest(detectRect.MidX, detectRect.MidY, 1024, 600).Kind);
            SkiaSharp.SKRect savedRow = panel.TvRowRect(0, 1024, 600);
            SkiaSharp.SKRect pairBtn = MuseTablet.UI.MuseSettingsPanel.TvSavedActionRect(savedRow, 0);
            Assert.Equal(MuseTablet.UI.SettingsHitKind.TvSavedPairOrTest, panel.HitTest(pairBtn.MidX, pairBtn.MidY, 1024, 600).Kind);
            SkiaSharp.SKRect detRow = panel.TvRowRect(2, 1024, 600);
            SkiaSharp.SKRect addBtn = MuseTablet.UI.MuseSettingsPanel.TvDetectedAddRect(detRow);
            Assert.Equal(MuseTablet.UI.SettingsHitKind.TvDetectedAdd, panel.HitTest(addBtn.MidX, addBtn.MidY, 1024, 600).Kind);

            // 7. Filtre Outils / Routines dans l'onglet Routines.
            routines.Upsert("briefing-test", "07:15", new[] { "mon" }, "Météo.", trigger: "schedule");
            IReadOnlyList<MuseRoutine> allRoutines = routines.List();
            int expectedTools = allRoutines.Count(r => r.IsCommandTrigger);
            int expectedScheduled = allRoutines.Count(r => !r.IsCommandTrigger);
            panel.ActiveTab = MuseTablet.UI.SettingsTab.Routines;
            panel.SetRoutines(allRoutines, null);
            Assert.Equal(allRoutines.Count, panel.FilteredRoutines.Count);
            SkiaSharp.SKRect filterCmd = MuseTablet.UI.MuseSettingsPanel.RoutinesFilterRect(1024, 2, hasPending: false);
            Assert.Equal(MuseTablet.UI.SettingsHitKind.RoutinesFilterCommands, panel.HitTest(filterCmd.MidX, filterCmd.MidY, 1024, 600).Kind);
            panel.RoutinesFilter = MuseTablet.UI.RoutinesFilterKind.Commands;
            Assert.Equal(expectedTools, panel.FilteredRoutines.Count);
            Assert.All(panel.FilteredRoutines, r => Assert.True(r.IsCommandTrigger));
            panel.RoutinesFilter = MuseTablet.UI.RoutinesFilterKind.Routines;
            Assert.Equal(expectedScheduled, panel.FilteredRoutines.Count);
            Assert.All(panel.FilteredRoutines, r => Assert.False(r.IsCommandTrigger));
        }
        finally
        {
            try { Directory.Delete(dirLegacy, recursive: true); } catch { }
            try { Directory.Delete(dirMain, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MuseImacClient_WindowsPlatform_UsesEncodedPowerShellCommands()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muse-imac-win-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "imac.json"),
                "{\"host\":\"192.168.0.44\",\"user\":\"mathias.kluba@gmail.com\",\"port\":22,\"platform\":\"windows\",\"switchMode\":\"sunshine\"}");
            var commands = new List<string>();
            var client = new MuseImacClient(
                stateDirectory: dir,
                runOverride: (cmd, ct) =>
                {
                    commands.Add(cmd);
                    string script = DecodePs(cmd);
                    return Task.FromResult(script.Contains("Sunshine.exe", StringComparison.Ordinal) ? "LAUNCHED_SUNSHINE" : "RUNNING");
                });

            var roblox = await client.EnsureRobloxAsync(CancellationToken.None);
            Assert.True(roblox.Ok);
            Assert.StartsWith("powershell -NoProfile -EncodedCommand ", commands[0]);
            Assert.Contains("RobloxPlayerLauncher.exe", DecodePs(commands[0]));

            var sw = await client.EnsureSwitchSourceAsync(CancellationToken.None);
            Assert.True(sw.Ok);
            Assert.Contains("Sunshine.exe", DecodePs(commands[1]));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static string DecodePs(string cmd)
        {
            string b64 = cmd.Split(' ').Last();
            return Encoding.Unicode.GetString(Convert.FromBase64String(b64));
        }
    }

    [Fact]
    public void MuseLiveLink_DeduplicatesIdenticalAssistantReplyTextAcrossDifferentMessageIds()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-dedup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(tmpDir);
            using var api = new MuseApiClient();
            string sideUuid = MuseLiveLink.NormalizeSideChatUuid("muse-tablet", "gadget-540d1e");
            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store), sideChatSessionId: sideUuid);
            var replies = new List<MuseAssistantReply>();
            link.AssistantReplyCompleted += r => replies.Add(r);

            var buffers = new System.Collections.Concurrent.ConcurrentDictionary<string, StringBuilder>();
            string ev1 = JsonSerializer.Serialize(new { type = "event", @event = "delta.message_done", payload = new { session_id = sideUuid, message_id = "m1", display_text = "Coucou ! On joue ensemble ?" } });
            string ev2 = JsonSerializer.Serialize(new { type = "event", @event = "message.assistant", payload = new { session_id = sideUuid, message_id = "m2", display_text = "  Coucou ! On joue ensemble ?  " } });
            string ev3 = JsonSerializer.Serialize(new { type = "event", @event = "delta.message_done", payload = new { session_id = sideUuid, message_id = "m3", display_text = "Trop stylé !" } });

            link.ProcessChatEventLine(ev1, buffers);
            link.ProcessChatEventLine(ev2, buffers);
            link.ProcessChatEventLine(ev3, buffers);

            Assert.Equal(2, replies.Count);
            Assert.Equal("m1", replies[0].MessageId);
            Assert.Equal("m3", replies[1].MessageId);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void MuseTabletSensors_LightHysteresis_EntersDarkAfterHold_And_ExitsOnBrightLight()
    {
        using var sensors = new MuseTablet.UI.MuseTabletSensors();
        var events = new List<(bool Dark, float Lux)>();
        sensors.AmbientDarkChanged += (dark, lux) => events.Add((dark, lux));

        // Brief dip (5 s) must be ignored
        Assert.False(sensors.FeedLightLux(2.0f, TimeSpan.FromSeconds(10)));
        Assert.False(sensors.FeedLightLux(2.0f, TimeSpan.FromSeconds(15)));
        Assert.False(sensors.FeedLightLux(50.0f, TimeSpan.FromSeconds(16)));
        Assert.Empty(events);

        // Sustained dark >= 12 s enters Sleep dark mode
        Assert.False(sensors.FeedLightLux(1.5f, TimeSpan.FromSeconds(20)));
        Assert.False(sensors.FeedLightLux(3.0f, TimeSpan.FromSeconds(30)));
        Assert.True(sensors.FeedLightLux(2.5f, TimeSpan.FromSeconds(32.5)));
        Assert.True(sensors.IsAmbientDark);
        Assert.Single(events);
        Assert.True(events[0].Dark);

        // Hysteresis band (5..15 lux) keeps dark mode
        Assert.False(sensors.FeedLightLux(10.0f, TimeSpan.FromSeconds(40)));
        Assert.True(sensors.IsAmbientDark);

        // Bright light (>= 15 lux) wakes immediately
        Assert.True(sensors.FeedLightLux(25.0f, TimeSpan.FromSeconds(41)));
        Assert.False(sensors.IsAmbientDark);
        Assert.Equal(2, events.Count);
        Assert.False(events[1].Dark);

        // Flat-signal detector used by Intel SST / Realtek silent-freeze watchdog (rejects 0 and ±1..±3 1-bit dither)
        byte[] allZeros = new byte[2560];
        Assert.False(MuseWakeWordListener.HasLiveAnalogSample(allZeros, allZeros.Length));
        allZeros[1024] = 1; // 1-bit dither from frozen Realtek I2S codec -> still dead
        Assert.False(MuseWakeWordListener.HasLiveAnalogSample(allZeros, allZeros.Length));
        allZeros[1024] = 12; // real quiet-room analog floor -> live
        Assert.True(MuseWakeWordListener.HasLiveAnalogSample(allZeros, allZeros.Length));
    }

    [Fact]
    public async Task MuseLiveLink_LetterSpace404_AutomaticallyRequestsUiShowHtmlFallbackOnce()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-letter-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(tmpDir);
            using var api = new MuseApiClient();
            var sentPrompts = new List<string>();
            var firstPrompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            string sideUuid = MuseLiveLink.NormalizeSideChatUuid("muse-tablet", "gadget-540d1e");
            var link = new MuseLiveLink(
                store,
                api,
                new MuseAvatarSync(store),
                sideChatSessionId: sideUuid,
                textSenderOverride: (text, _) =>
                {
                    sentPrompts.Add(text);
                    firstPrompt.TrySetResult(text);
                    return Task.CompletedTask;
                });

            var buffers = new System.Collections.Concurrent.ConcurrentDictionary<string, StringBuilder>();
            string MakeLetterEvent(string msgId) => $$"""
                {
                  "type": "event",
                  "event": "delta.presentation",
                  "payload": {
                    "session_id": "{{sideUuid}}",
                    "message_id": "{{msgId}}",
                    "kind": "space_build_completed",
                    "display_text": "La Semaine DuckDB is ready",
                    "data": {
                      "display_name": "La Semaine DuckDB",
                      "slug": "letter-fcd8f651eee2",
                      "space_path": "/space/letter-fcd8f651eee2"
                    }
                  }
                }
                """;

            // First presentation: /fs/raw fetch returns null -> auto-fallback requests ui.show_html
            link.ProcessChatEventLine(MakeLetterEvent("pres-duck-1"), buffers);
            string prompt = await firstPrompt.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Contains("La Semaine DuckDB", prompt);
            Assert.Contains("letter-fcd8f651eee2", prompt);
            Assert.Contains("ui.show_html", prompt);

            // Second presentation for same slug within 60s must be deduplicated
            link.ProcessChatEventLine(MakeLetterEvent("pres-duck-2"), buffers);
            await Task.Delay(150);
            Assert.Single(sentPrompts);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task MuseLiveLink_BuildVoiceContextNote_IncludesMandatoryUnoTurnReminderWhileTableVisible()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "musetablet-unohint-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MuseCredentialStore(tmpDir);
            using var api = new MuseApiClient();
            var tools = new MuseDeviceTools(rng: new Random(7));
            var link = new MuseLiveLink(store, api, new MuseAvatarSync(store), deviceTools: tools);

            Assert.DoesNotContain("uno.play_turn", link.BuildVoiceContextNote());
            Assert.Contains("head.move", link.BuildVoiceContextNote());
            Assert.Contains("head.gesture", link.BuildVoiceContextNote());
            Assert.Contains("[SILENCE]", link.BuildVoiceContextNote());

            using JsonDocument ngParams = JsonDocument.Parse("""{"players":2}""");
            await tools.TryExecuteAsync("uno.new_game", ngParams.RootElement, CancellationToken.None);

            string note = link.BuildVoiceContextNote();
            Assert.Contains("uno.play_turn", note);
            Assert.Contains("OBLIGATOIRE", note);

            using JsonDocument emptyDoc = JsonDocument.Parse("{}");
            await tools.TryExecuteAsync("uno.end_game", emptyDoc.RootElement, CancellationToken.None);
            Assert.DoesNotContain("uno.play_turn", link.BuildVoiceContextNote());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AudioNormalization_SoftGain_And_UnsupportedLanguageFilter_WorkCorrectly()
    {
        // Unsupported language filter catches Meta's Icelandic guardrail, leaves French untouched
        Assert.True(MuseTablet.UI.MuseTabletForm.IsUnsupportedLanguageReply(
            "Sorry, I can't chat in Icelandic yet, but I can help in English, French, or several others."));
        Assert.True(MuseTablet.UI.MuseTabletForm.IsUnsupportedLanguageReply(
            "Sorry, I can't chat in Icelandic yet, but I can help in English or French if you'd like."));
        Assert.False(MuseTablet.UI.MuseTabletForm.IsUnsupportedLanguageReply("Coucou ! On joue au Uno ?"));

        // Quiet 440 Hz tone (amplitude 2500) gets normalized cleanly up near 20000 peak
        byte[] quietTone = CreateTonePcm16(4000, amplitude: 2500);
        byte[] normalized = MuseVoiceNoteClient.NormalizeVoicePcm16(quietTone, OpenWakeWordEngine.SampleRate);
        Assert.Equal(quietTone.Length, normalized.Length);
        short maxNorm = 0;
        for (int i = 0; i < normalized.Length; i += 2)
        {
            short s = (short)(normalized[i] | (normalized[i + 1] << 8));
            if (Math.Abs(s) > maxNorm) maxNorm = Math.Abs(s);
        }
        Assert.InRange(maxNorm, (short)12000, (short)22000);

        // Near-silence (amplitude 20) must NOT be amplified into noise
        byte[] quietNoise = CreateTonePcm16(1600, amplitude: 20);
        byte[] normNoise = MuseVoiceNoteClient.NormalizeVoicePcm16(quietNoise, OpenWakeWordEngine.SampleRate);
        short maxNoise = 0;
        for (int i = 0; i < normNoise.Length; i += 2)
        {
            short s = (short)(normNoise[i] | (normNoise[i + 1] << 8));
            if (Math.Abs(s) > maxNoise) maxNoise = Math.Abs(s);
        }
        Assert.True(maxNoise < 100);

        // Wake word soft gain amplifies quiet mic without overflow
        byte[] wakeChunk = CreateTonePcm16(1280, amplitude: 3000);
        MuseWakeWordListener.ApplySoftGainInPlace(wakeChunk, 2.4f);
        short maxWake = 0;
        for (int i = 0; i < wakeChunk.Length; i += 2)
        {
            short s = (short)(wakeChunk[i] | (wakeChunk[i + 1] << 8));
            if (Math.Abs(s) > maxWake) maxWake = Math.Abs(s);
        }
        Assert.InRange(maxWake, (short)6000, (short)10000);

        // Fallback expression & roleplayed prout detection + French expression aliases
        Assert.Equal("tired", MuseTablet.UI.MuseTabletForm.TryInferFallbackExpression("D'accord, je change pour une tête bien fatiguée !"));
        Assert.Equal("dizzy", MuseTablet.UI.MuseTabletForm.TryInferFallbackExpression("Oui ! Regarde, je fais ma plus belle grimace !"));
        Assert.True(MuseTablet.UI.MuseTabletForm.LooksLikeRoleplayedProut("Prrrrout ! Trop fort, non ?"));
        Assert.False(MuseTablet.UI.MuseTabletForm.LooksLikeRoleplayedProut("Super, on joue au Uno !"));
        Assert.True(MuseTablet.UI.MuseCanvasRenderer.TryResolveExpression("fâché", out var meanExpr));
        Assert.Equal(TabletApp.UI.RobotExpression.Mean, meanExpr);
        Assert.True(MuseTablet.UI.MuseCanvasRenderer.TryResolveExpression("triste", out var tiredExpr));
        Assert.Equal(TabletApp.UI.RobotExpression.Tired, tiredExpr);
        Assert.True(MuseTablet.UI.MuseCanvasRenderer.TryResolveExpression("kawaii", out var kawaiiExpr));
        Assert.Equal(TabletApp.UI.RobotExpression.Kawaii, kawaiiExpr);
        Assert.True(TabletApp.UI.FacePainter.Blinks(TabletApp.UI.RobotExpression.Kawaii));
        Assert.True(MuseTablet.UI.MuseCanvasRenderer.TryResolveExpression("père noël", out var santaExpr));
        Assert.Equal(TabletApp.UI.RobotExpression.Santa, santaExpr);
        Assert.True(TabletApp.UI.FacePainter.Blinks(TabletApp.UI.RobotExpression.Santa));
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, TabletApp.UI.ExpressionController.DefaultFor(new DateTime(2026, 12, 23)));
        Assert.Equal(TabletApp.UI.RobotExpression.Santa, TabletApp.UI.ExpressionController.DefaultFor(new DateTime(2026, 12, 24)));
        Assert.Equal(TabletApp.UI.RobotExpression.Santa, TabletApp.UI.ExpressionController.DefaultFor(new DateTime(2026, 12, 25)));
        Assert.Equal(TabletApp.UI.RobotExpression.Neutral, TabletApp.UI.ExpressionController.DefaultFor(new DateTime(2026, 12, 26)));

        var santaLayers = TabletApp.UI.SvgFaceLoader.For(TabletApp.UI.RobotExpression.Santa);
        Assert.NotNull(santaLayers.Hat);
        Assert.NotNull(santaLayers.Beard);
        Assert.NotNull(santaLayers.DarkMouthSpeaking);
        using (var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(800, 550)))
        {
            TabletApp.UI.FacePainter.DrawFace(surface.Canvas, 800, 550, 1.0, 0.0, 0.0, 0.0, 0.0,
                TabletApp.UI.RobotExpression.Santa, TabletApp.UI.RobotExpression.Santa, 1.0, enableGlow: false);
            TabletApp.UI.FacePainter.DrawFace(surface.Canvas, 800, 550, 1.0, 0.0, 0.0, 0.0, 0.0,
                TabletApp.UI.RobotExpression.Santa, TabletApp.UI.RobotExpression.Santa, 1.0,
                new TabletApp.UI.MouthOverride(TabletApp.UI.RobotExpression.Laugh, 0.9), enableGlow: false);
        }
    }

    [Fact]
    public void MuseWakeWordListener_DebugRingBuffer_CapsLength_SavesValidWav_And_PrunesOldFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-wakedbg-" + Guid.NewGuid().ToString("N"));
        string stateDir = Path.Combine(dir, "state");
        string debugDir = Path.Combine(dir, "wake-debug");
        Directory.CreateDirectory(stateDir);
        try
        {
            using var engine = OpenWakeWordEngine.CreateDefault(stateDir, threshold: 0.52f, patience: 2);
            Assert.Equal(0.52f, engine.Threshold);
            Assert.Equal(2, engine.Patience);

            using var listener = new MuseWakeWordListener(engine, debugDir);
            byte[] chunk = CreateTonePcm16(OpenWakeWordEngine.ChunkSamples, amplitude: 2500);
            // Push 40 chunks (3.2 s) -> ring buffer must cap at 32 chunks (2.56 s = 81920 bytes PCM)
            for (int i = 0; i < 40; i++)
            {
                listener.AppendDebugRing(chunk);
            }

            string? saved = listener.TrySaveDebugWakeWav(0.876f);
            Assert.NotNull(saved);
            Assert.True(File.Exists(saved));
            Assert.Contains("_876.wav", Path.GetFileName(saved));

            byte[] wav = File.ReadAllBytes(saved!);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
            Assert.Equal(44 + 32 * OpenWakeWordEngine.ChunkSamples * 2, wav.Length);

            // Create 12 older dummy files + save one more -> rolling cap must leave at most 10 files
            for (int i = 0; i < 12; i++)
            {
                File.WriteAllBytes(Path.Combine(debugDir, $"wake_20250101_0000{i:D2}_500.wav"), new byte[44]);
            }
            string? saved2 = listener.TrySaveDebugWakeWav(0.912f);
            Assert.NotNull(saved2);
            string[] files = Directory.GetFiles(debugDir, "wake_*.wav");
            Assert.Equal(10, files.Length);

            // Dead Intel SST / Realtek codec 1-bit dither (±1..±2) must NOT be treated as live analog signal
            byte[] pureZeros = new byte[2560];
            Assert.False(MuseWakeWordListener.HasLiveAnalogSample(pureZeros, pureZeros.Length));
            byte[] dither1Bit = CreateTonePcm16(1280, amplitude: 1);
            Assert.False(MuseWakeWordListener.HasLiveAnalogSample(dither1Bit, dither1Bit.Length));
            byte[] quietRoomLive = CreateTonePcm16(1280, amplitude: 15);
            Assert.True(MuseWakeWordListener.HasLiveAnalogSample(quietRoomLive, quietRoomLive.Length));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MuseWakeWordListener_MissHistoryRing_WrapsAt60s_CoalescesPeaks_AndPrunesMissWavs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "musetablet-wakemiss-" + Guid.NewGuid().ToString("N"));
        string stateDir = Path.Combine(dir, "state");
        string debugDir = Path.Combine(stateDir, "wake-debug");
        Directory.CreateDirectory(stateDir);
        try
        {
            using var engine = OpenWakeWordEngine.CreateDefault(stateDir, threshold: 0.70f, patience: 2);
            using var listener = new MuseWakeWordListener(engine, debugDir);
            byte[] chunk = CreateTonePcm16(OpenWakeWordEngine.ChunkSamples, amplitude: 2200);

            // Crée 1 wake_*.wav pour vérifier que le nettoyage des miss_*.wav ne le supprime jamais
            listener.AppendDebugRing(chunk);
            string? wakeWav = listener.TrySaveDebugWakeWav(0.901f);
            Assert.NotNull(wakeWav);

            long t0 = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc).Ticks;
            long stepTicks = TimeSpan.FromMilliseconds(80).Ticks;
            for (int i = 0; i < 800; i++) // 64 s > capacité 60 s
            {
                listener.AppendHistoryPcm(chunk);
                float score = i switch
                {
                    550 => 0.31f,
                    675 => 0.44f,
                    676 => 0.39f, // même cluster que 675 (+80 ms) -> doit être fusionné
                    760 => 0.27f,
                    _ => 0.01f,
                };
                listener.RecordHistoryScore(t0 + i * stepTicks, score, maxAbs: 2200, rms: 1550.0);
            }

            WakeMissDumpResult? miss = listener.TrySaveManualTapMissWav("tap");
            Assert.NotNull(miss);
            Assert.NotNull(miss!.WavPath);
            Assert.True(File.Exists(miss.WavPath));
            string name = Path.GetFileName(miss.WavPath!);
            Assert.StartsWith("miss_", name, StringComparison.Ordinal);
            Assert.EndsWith("_440.wav", name, StringComparison.Ordinal);
            Assert.Equal(44 + MuseWakeWordListener.HistoryRingBytes, new FileInfo(miss.WavPath!).Length);
            Assert.InRange(miss.DurationSeconds, 59.9, 60.1);
            Assert.InRange(miss.MaxScore, 0.439f, 0.441f);
            Assert.Contains("0.31", miss.TopPeaksSummary, StringComparison.Ordinal);
            Assert.Contains("0.44", miss.TopPeaksSummary, StringComparison.Ordinal);
            Assert.Contains("0.27", miss.TopPeaksSummary, StringComparison.Ordinal);
            Assert.DoesNotContain("0.39", miss.TopPeaksSummary, StringComparison.Ordinal);

            // 6 autres dumps courts (2 s) -> 5 miss_*.wav conservés max, 1 wake_*.wav intact
            for (int k = 0; k < 6; k++)
            {
                Thread.Sleep(20);
                for (int c = 0; c < 25; c++)
                {
                    listener.AppendHistoryPcm(chunk);
                    listener.RecordHistoryScore(t0 + (1000 + k * 50 + c) * stepTicks, 0.12f, maxAbs: 1000, rms: 700.0);
                }
                Assert.NotNull(listener.TrySaveManualTapMissWav("tap"));
            }

            Assert.Equal(5, Directory.GetFiles(debugDir, "miss_*.wav").Length);
            Assert.Single(Directory.GetFiles(debugDir, "wake_*.wav"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task HeadGetPose_ParsesCurrentAnglesLimitsAndOfflineState()
    {
        var head = new MuseHeadController(
            tcpSender: (_, _, line, _) =>
            {
                Assert.Contains("\"ping\":1", line);
                return Task.FromResult("""{"ok": true, "pong": true, "relaxed": false, "state": {"yaw": -12.5, "pitch": 58.0, "roll": 0.0}, "limits": {"pitch_min": 24.0, "pitch_max": 90.0}}""");
            },
            endpointResolver: () => ("127.0.0.1", 9080));
        var tools = new MuseDeviceTools(headController: head);

        using JsonDocument emptyDoc = JsonDocument.Parse("{}");
        var res = await tools.TryExecuteAsync("head.get_pose", emptyDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, res!["ok"]);
        var payload = Assert.IsType<Dictionary<string, object?>>(res["payload"]);
        Assert.Equal(true, payload["head_connected"]);
        Assert.Equal(-12.5, payload["yaw"]);
        Assert.Equal(58.0, payload["pitch"]);
        Assert.Equal(13.0, payload["pitch_offset_from_rest"]);
        Assert.Equal(0.0, payload["roll"]);
        Assert.Equal(false, payload["relaxed"]);
        var limits = Assert.IsType<Dictionary<string, object?>>(payload["limits"]);
        Assert.Equal(24.0, limits["pitch_min"]);
        Assert.Equal(90.0, limits["pitch_max"]);
        Assert.Contains("58.0°", payload["message"]!.ToString());

        // Hors ligne -> ok=false propre
        var offlineHead = new MuseHeadController(
            tcpSender: (_, _, _, _) => throw new System.Net.Sockets.SocketException(10061),
            endpointResolver: () => ("127.0.0.1", 9080));
        var offlineTools = new MuseDeviceTools(headController: offlineHead);
        var offRes = await offlineTools.TryExecuteAsync("head.get_pose", emptyDoc.RootElement, CancellationToken.None);
        Assert.Equal(false, offRes!["ok"]);
        Assert.Equal(false, offRes["head_connected"]);

        // Déclaré dans commands_v2 + hint d'intention
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r-pose", "gadget-test", "Patate"));
        Assert.Contains("\"head.get_pose\"", regJson);
        var store = new MuseCredentialStore(Path.Combine(Path.GetTempPath(), "muse-pose-test-" + Guid.NewGuid().ToString("N")));
        var link = new MuseLiveLink(store, new MuseApiClient(new HttpClient()), new MuseAvatarSync(store), deviceTools: tools);
        string hint = link.BuildVoiceContextNote(userTranscript: "Quelle est la position actuelle du moteur pan et pitch ?");
        Assert.Contains("head.get_pose", hint);
    }

    [Fact]
    public async Task DeviceBattery_ReportsPercentChargingLowAndNoBatteryStates()
    {
        using JsonDocument emptyDoc = JsonDocument.Parse("{}");

        // 1. Sur secteur, en charge (78 %)
        var chargingTools = new MuseDeviceTools(batteryProvider: () => new DeviceBatterySnapshot(true, 78, true, true, false));
        var chargingRes = await chargingTools.TryExecuteAsync("device.battery", emptyDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, chargingRes!["ok"]);
        var cp = Assert.IsType<Dictionary<string, object?>>(chargingRes["payload"]);
        Assert.Equal(true, cp["has_battery"]);
        Assert.Equal(78, cp["percent"]);
        Assert.Equal(true, cp["plugged_in"]);
        Assert.Equal(true, cp["charging"]);
        Assert.Equal(false, cp["is_low"]);
        Assert.Contains("78 %", cp["message"]!.ToString());
        Assert.Contains("en charge", cp["message"]!.ToString());

        // 2. Débranchée avec autonomie estimée (42 %, 95 min)
        var discTools = new MuseDeviceTools(batteryProvider: () => new DeviceBatterySnapshot(true, 42, false, false, false, 95));
        var discRes = await discTools.TryExecuteAsync("device.battery", emptyDoc.RootElement, CancellationToken.None);
        var dp = Assert.IsType<Dictionary<string, object?>>(discRes!["payload"]);
        Assert.Equal(95, dp["remaining_minutes"]);
        Assert.Contains("1 h 35", dp["message"]!.ToString());

        // 3. Batterie faible (12 %)
        var lowTools = new MuseDeviceTools(batteryProvider: () => new DeviceBatterySnapshot(true, 12, false, false, true, 18));
        var lowRes = await lowTools.TryExecuteAsync("device.battery", emptyDoc.RootElement, CancellationToken.None);
        var lp = Assert.IsType<Dictionary<string, object?>>(lowRes!["payload"]);
        Assert.Equal(true, lp["is_low"]);
        Assert.Contains("Batterie faible", lp["message"]!.ToString());
        Assert.Contains("18 min", lp["message"]!.ToString());

        // 4. Aucune batterie détectée (secteur)
        var noneTools = new MuseDeviceTools(batteryProvider: () => new DeviceBatterySnapshot(false, null, true, null, false));
        var noneRes = await noneTools.TryExecuteAsync("device.battery", emptyDoc.RootElement, CancellationToken.None);
        var np = Assert.IsType<Dictionary<string, object?>>(noneRes!["payload"]);
        Assert.Equal(false, np["has_battery"]);
        Assert.Contains("Aucune batterie", np["message"]!.ToString());

        // 5. Enregistré dans commands_v2 et routé par BuildVoiceContextNote
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r-bat", "gadget-test", "Patate"));
        Assert.Contains("\"device.battery\"", regJson);
        var store = new MuseCredentialStore(Path.Combine(Path.GetTempPath(), "muse-bat-test-" + Guid.NewGuid().ToString("N")));
        var link = new MuseLiveLink(store, new MuseApiClient(new HttpClient()), new MuseAvatarSync(store), deviceTools: chargingTools);
        string hint = link.BuildVoiceContextNote(userTranscript: "C'est quoi ton niveau de batterie ?");
        Assert.Contains("device.battery", hint);

        // 6. Règle d'alerte proactive à Muse à <= 10 % (hors secteur, non occupé, non déjà notifié)
        Assert.True(MuseTablet.UI.MuseTabletForm.ShouldSendLowBatteryMuseAlert(true, System.Windows.Forms.PowerLineStatus.Offline, 0.10f, false, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldSendLowBatteryMuseAlert(true, System.Windows.Forms.PowerLineStatus.Offline, 0.11f, false, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldSendLowBatteryMuseAlert(true, System.Windows.Forms.PowerLineStatus.Online, 0.05f, false, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldSendLowBatteryMuseAlert(true, System.Windows.Forms.PowerLineStatus.Offline, 0.08f, true, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldSendLowBatteryMuseAlert(true, System.Windows.Forms.PowerLineStatus.Offline, 0.08f, false, true));
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldSendLowBatteryMuseAlert(false, System.Windows.Forms.PowerLineStatus.Offline, 0.05f, false, false));

        // 7. Wake word mis en pause pendant le sommeil (économie batterie)
        Assert.True(MuseTablet.UI.MuseTabletForm.CanResumeWakeWord(false, false, false, false, false, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.CanResumeWakeWord(false, true, false, false, false, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.CanResumeWakeWord(true, false, false, false, false, false));
        Assert.False(MuseTablet.UI.MuseTabletForm.CanResumeWakeWord(false, false, false, false, false, true));
    }

    [Fact]
    public async Task MuseDockDetector_EvaluatesGravityProjectedPanAndGuardsTransitions()
    {
        // Tablette inclinée ~51° (comme la Dell réelle : aX=-0.78, aZ=-0.62)
        static List<MuseMotionSample> BuildSamples(double wPlus, double wMinus, double wReturn, double baseNoise = 0.2)
        {
            var list = new List<MuseMotionSample>();
            double t = 0.0;
            const double dt = 0.02;
            const double gxH = -0.78;
            const double gzH = -0.62;
            void AddPhase(int phase, int count, Func<int, double> wFn)
            {
                for (int i = 0; i < count; i++)
                {
                    double w = wFn(i);
                    list.Add(new MuseMotionSample(t, phase, w * gxH, 0.1, w * gzH, gxH, 0.01, gzH));
                    t += dt;
                }
            }
            AddPhase(0, 15, i => (i % 2 == 0 ? baseNoise : -baseNoise));
            AddPhase(1, 25, i => i < 10 ? 0.0 : (i < 22 ? wPlus : 0.0));
            // Phase 2 avec petit rebond d'inertie qui s'annule en intégrale !
            AddPhase(2, 30, i => i < 8 ? 0.0 : (i < 20 ? wMinus : (i < 24 ? -wMinus * 0.4 : (i < 28 ? wMinus * 0.4 : 0.0))));
            AddPhase(3, 25, i => i < 10 ? 0.0 : (i < 22 ? wReturn : 0.0));
            return list;
        }

        // 1. Synchrone (+, -, +) avec rebond d'inertie -> Docked=true
        MuseDockProbeResult ok = MuseDockDetector.EvaluatePanCorrelation(BuildSamples(+18, -32, +18));
        Assert.True(ok.Docked, ok.Reason);
        Assert.Equal(MuseDockState.DockedUnknown, ok.State);

        // 2. Polarité inversée (-, +, -) -> aussi acceptée (indépendant orientation pince)
        MuseDockProbeResult okInv = MuseDockDetector.EvaluatePanCorrelation(BuildSamples(-18, +32, -18));
        Assert.True(okInv.Docked, okInv.Reason);

        // 3. Tablette immobile (branchée sur un autre chargeur) -> Docked=false
        MuseDockProbeResult still = MuseDockDetector.EvaluatePanCorrelation(BuildSamples(0.3, -0.3, 0.2));
        Assert.False(still.Docked);

        // 4. Tablette secouée pendant la référence -> rejet propre
        MuseDockProbeResult noisy = MuseDockDetector.EvaluatePanCorrelation(BuildSamples(18, -32, 18, baseNoise: 12.0));
        Assert.False(noisy.Docked);

        // 5. Transitions auto-probe + garde de calme 45s (sans réinitialisation par le poll 5s)
        var detector = new MuseDockDetector();
        DateTime t0 = new(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        detector.NotifyPowerState(pluggedIn: true, t0);
        Assert.True(detector.HasPendingAutoProbe);
        Assert.False(detector.ShouldRunAutoProbe(true, false, false, false, false, false, t0.AddSeconds(20), t0));
        for (int s = 5; s <= 40; s += 5)
        {
            detector.NotifyPowerState(pluggedIn: true, t0.AddSeconds(s));
        }
        Assert.False(detector.ShouldRunAutoProbe(true, false, false, false, false, false, t0.AddSeconds(40), t0));
        detector.NotifyPowerState(pluggedIn: true, t0.AddSeconds(45));
        Assert.True(detector.ShouldRunAutoProbe(true, false, false, false, false, false, t0.AddSeconds(45), t0));
        Assert.True(detector.ShouldRunAutoProbe(true, false, false, false, false, false, t0.AddSeconds(50), t0));
        Assert.False(detector.ShouldRunAutoProbe(true, true, false, false, false, false, t0.AddSeconds(50), t0)); // sombre
        Assert.False(detector.ShouldRunAutoProbe(true, false, false, false, true, false, t0.AddSeconds(50), t0)); // occupé

        // 5b. Après un probe négatif (autre chargeur), rester branché ne ré-arme pas en boucle
        var stillHead = new MuseHeadController(
            tcpSender: (_, _, line, _) => line.Contains("\"ping\":1")
                ? Task.FromResult("""{"ok": true, "pong": true, "state": {"yaw": 0.0, "pitch": 45.0, "roll": 0.0}}""")
                : Task.FromResult("""{"ok": true}"""),
            endpointResolver: () => ("127.0.0.1", 9080));
        var stillSamples = BuildSamples(0.2, -0.2, 0.1);
        int stillIdx = 0;
        double stillTime = 0.0;
        var failRes = await detector.ProbeAsync(
            stillHead,
            () => true,
            () =>
            {
                var s = stillSamples[Math.Min(stillIdx++, stillSamples.Count - 1)];
                stillTime = s.TimeSeconds;
                return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
            },
            CancellationToken.None,
            delayMs: (_, _) => Task.CompletedTask,
            elapsedSeconds: () => stillTime);
        Assert.False(failRes.Docked);
        Assert.False(detector.HasPendingAutoProbe);
        detector.NotifyPowerState(pluggedIn: true, t0.AddSeconds(60));
        detector.NotifyPowerState(pluggedIn: true, t0.AddSeconds(120));
        Assert.False(detector.HasPendingAutoProbe);

        // 5b-bis. UnstableBaseline ré-arme automatiquement jusqu'à MaxUnstableRetries fois (délai 15 s)
        var unstableDetector = new MuseDockDetector();
        unstableDetector.NotifyPowerState(pluggedIn: true, t0);
        var unstableSamples = BuildSamples(18, -32, 18, baseNoise: 14.0);
        int uIdx = 0; double uTime = 0.0;
        var uRes1 = await unstableDetector.ProbeAsync(
            stillHead, () => true, () =>
            {
                var s = unstableSamples[Math.Min(uIdx++, unstableSamples.Count - 1)];
                uTime = s.TimeSeconds;
                return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
            }, CancellationToken.None, delayMs: (_, _) => Task.CompletedTask, elapsedSeconds: () => uTime);
        Assert.False(uRes1.Docked);
        Assert.True(uRes1.UnstableBaseline);
        Assert.True(unstableDetector.HasPendingAutoProbe); // retry 1 armé

        uIdx = 0; uTime = 0.0;
        var uRes2 = await unstableDetector.ProbeAsync(
            stillHead, () => true, () =>
            {
                var s = unstableSamples[Math.Min(uIdx++, unstableSamples.Count - 1)];
                uTime = s.TimeSeconds;
                return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
            }, CancellationToken.None, delayMs: (_, _) => Task.CompletedTask, elapsedSeconds: () => uTime);
        Assert.True(uRes2.UnstableBaseline);
        Assert.True(unstableDetector.HasPendingAutoProbe); // retry 2 armé

        uIdx = 0; uTime = 0.0;
        var uRes3 = await unstableDetector.ProbeAsync(
            stillHead, () => true, () =>
            {
                var s = unstableSamples[Math.Min(uIdx++, unstableSamples.Count - 1)];
                uTime = s.TimeSeconds;
                return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
            }, CancellationToken.None, delayMs: (_, _) => Task.CompletedTask, elapsedSeconds: () => uTime);
        Assert.True(uRes3.UnstableBaseline);
        Assert.False(unstableDetector.HasPendingAutoProbe); // max retries atteint -> stop

        // 5c. Après un probe tête injoignable (état Unknown), rester branché ne ré-arme pas en boucle
        var unreachableDetector = new MuseDockDetector();
        unreachableDetector.NotifyPowerState(pluggedIn: true, t0);
        var unreachableHead = new MuseHeadController(
            tcpSender: (_, _, _, _) => throw new IOException("offline"),
            endpointResolver: () => ("127.0.0.1", 9080));
        var unreachableRes = await unreachableDetector.ProbeAsync(
            unreachableHead,
            () => true,
            () => null,
            CancellationToken.None,
            delayMs: (_, _) => Task.CompletedTask);
        Assert.False(unreachableRes.Docked);
        Assert.Equal(MuseDockState.Unknown, unreachableDetector.State);
        Assert.False(unreachableDetector.HasPendingAutoProbe);
        unreachableDetector.NotifyPowerState(pluggedIn: true, t0.AddSeconds(60));
        Assert.False(unreachableDetector.HasPendingAutoProbe);

        // 5d. Débrancher puis rebrancher ré-arme bien la vérification
        detector.NotifyPowerState(pluggedIn: false, t0.AddSeconds(130));
        Assert.Equal(MuseDockState.Detached, detector.State);
        Assert.False(detector.HasPendingAutoProbe);
        detector.NotifyPowerState(pluggedIn: true, t0.AddSeconds(135));
        Assert.True(detector.HasPendingAutoProbe);
        Assert.False(detector.ShouldRunAutoProbe(true, false, false, false, false, false, t0.AddSeconds(175), t0));
        Assert.True(detector.ShouldRunAutoProbe(true, false, false, false, false, false, t0.AddSeconds(180), t0));

        // 6. ProbeAsync + tool head.check_dock + dock_state dans head.get_pose
        var sentYaws = new List<double>();
        var head = new MuseHeadController(
            tcpSender: (_, _, line, _) =>
            {
                if (line.Contains("\"ping\":1"))
                {
                    return Task.FromResult("""{"ok": true, "pong": true, "relaxed": false, "state": {"yaw": 0.0, "pitch": 45.0, "roll": 0.0}, "limits": {"pitch_min": 24.0, "pitch_max": 90.0}}""");
                }
                using JsonDocument d = JsonDocument.Parse(line);
                if (d.RootElement.TryGetProperty("yaw", out JsonElement yEl)) sentYaws.Add(yEl.GetDouble());
                return Task.FromResult("""{"ok": true}""");
            },
            endpointResolver: () => ("127.0.0.1", 9080));

        var synthetic = BuildSamples(+18, -32, +18);
        int idx = 0;
        double curTime = 0.0;
        var tools = new MuseDeviceTools(
            headController: head,
            batteryProvider: () => new DeviceBatterySnapshot(true, 100, true, false, false));
        tools.SetDockIntegration(detector, () =>
        {
            var s = synthetic[Math.Min(idx++, synthetic.Count - 1)];
            return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
        });

        MuseDockProbeResult pRes = await detector.ProbeAsync(
            head,
            () => true,
            () =>
            {
                var s = synthetic[Math.Min(idx++, synthetic.Count - 1)];
                curTime = s.TimeSeconds;
                return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
            },
            CancellationToken.None,
            delayMs: (_, _) => Task.CompletedTask,
            elapsedSeconds: () => curTime);
        Assert.Equal(new[] { 4.0, -4.0, 0.0 }, sentYaws);
        Assert.True(pRes.Docked, pRes.Reason);
        Assert.Equal(MuseDockState.DockedUnknown, detector.State);

        using JsonDocument emptyDoc = JsonDocument.Parse("{}");
        var poseRes = await tools.TryExecuteAsync("head.get_pose", emptyDoc.RootElement, CancellationToken.None);
        var posePayload = Assert.IsType<Dictionary<string, object?>>(poseRes!["payload"]);
        Assert.Equal("docked_unknown", posePayload["dock_state"]);

        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r-dock", "gadget-test", "Patate"));
        Assert.Contains("\"head.check_dock\"", regJson);
        var store = new MuseCredentialStore(Path.Combine(Path.GetTempPath(), "muse-dock-test-" + Guid.NewGuid().ToString("N")));
        var link = new MuseLiveLink(store, new MuseApiClient(new HttpClient()), new MuseAvatarSync(store), deviceTools: tools);
        Assert.Contains("head.check_dock", link.BuildVoiceContextNote(userTranscript: "Est-ce que tu es sur ton support ?"));
    }

    [Fact]
    public async Task MuseRoomMapStore_AndRoomScanTools_PersistMosaicAndFilterLocally()
    {
        static byte[] MakeSolidJpeg(byte r, byte g, byte b, int w = 640, int h = 480)
        {
            using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var c = new SKCanvas(bmp))
            {
                c.Clear(new SKColor(r, g, b));
                using var stripe = new SKPaint { Color = new SKColor((byte)(255 - r), (byte)(g / 2), b) };
                c.DrawRect(0, h / 2f, w, h / 2f, stripe);
            }
            using SKData data = bmp.Encode(SKEncodedImageFormat.Jpeg, 75);
            return data.ToArray();
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "muse-room-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] kitchenRef = MakeSolidJpeg(220, 180, 120);
            byte[] livingRef = MakeSolidJpeg(30, 60, 140);
            byte[]? kThumb = MuseRoomMapStore.ComputeThumbnail32x24(kitchenRef);
            byte[]? lThumb = MuseRoomMapStore.ComputeThumbnail32x24(livingRef);
            Assert.NotNull(kThumb);
            Assert.NotNull(lThumb);
            Assert.Equal(MuseRoomMapStore.ThumbByteCount, kThumb!.Length);
            Assert.Equal(0.0, MuseRoomMapStore.ComputeThumbnailMeanAbsDiff(kThumb, kThumb));
            Assert.True(MuseRoomMapStore.ComputeThumbnailMeanAbsDiff(kThumb, lThumb!) > 40.0);

            var roomStore = new MuseRoomMapStore(tempDir);
            var (savedK, existedK) = roomStore.SaveRoom(
                "Cuisine",
                new[] { new MuseRoomLandmark { Label = "Frigo", Camera = "front", Yaw = 0, Pitch = 45, Description = "Grand frigo gris" } },
                kThumb);
            Assert.False(existedK);
            Assert.Equal("Cuisine", savedK.Name);
            Assert.True(File.Exists(roomStore.FilePath));

            // Rechargement depuis le disque
            var reloaded = new MuseRoomMapStore(tempDir);
            var match = reloaded.FindMatchingRoom(kThumb);
            Assert.NotNull(match);
            Assert.Equal("Cuisine", match!.Room.Name);
            Assert.Null(reloaded.FindMatchingRoom(lThumb));

            // Test de la mosaïque 3x2 étiquetée sous 135 Ko
            var tiles = new List<MuseRoomScanTile>
            {
                new("front", -60, 45, "AVANT -60°", MakeSolidJpeg(200, 60, 60)),
                new("front", 0, 45, "AVANT 0°", kitchenRef),
                new("front", 60, 45, "AVANT +60°", MakeSolidJpeg(60, 200, 60)),
                new("back", -60, 45, "ARRIÈRE -60°", MakeSolidJpeg(60, 60, 200)),
                new("back", 0, 45, "ARRIÈRE 0°", livingRef),
                new("back", 60, 45, "ARRIÈRE +60°", null), // tuile indisponible -> placeholder propre
            };
            byte[] mosaic = MuseRoomMapStore.BuildMosaic3x2Jpeg(tiles);
            Assert.InRange(mosaic.Length, 1_000, MuseRoomMapStore.MosaicTargetMaxBytes);
            using (SKBitmap? decodedMosaic = SKBitmap.Decode(mosaic))
            {
                Assert.NotNull(decodedMosaic);
                Assert.True(decodedMosaic!.Width > decodedMosaic.Height);
            }

            // Test complet Niveau 2 (local) + Niveau 3 (room.scan + room.save_map + room.list)
            var sentPoses = new List<(double Yaw, double Pitch)>();
            var head = new MuseHeadController(
                tcpSender: (_, _, line, _) =>
                {
                    if (line.Contains("\"ping\":1"))
                    {
                        return Task.FromResult("""{"ok": true, "pong": true, "state": {"yaw": 12.0, "pitch": 48.0, "roll": 0.0}}""");
                    }
                    using JsonDocument d = JsonDocument.Parse(line);
                    double y = d.RootElement.TryGetProperty("yaw", out JsonElement ye) ? ye.GetDouble() : 0.0;
                    double p = d.RootElement.TryGetProperty("pitch", out JsonElement pe) ? pe.GetDouble() : 45.0;
                    sentPoses.Add((y, p));
                    return Task.FromResult("""{"ok": true}""");
                },
                endpointResolver: () => ("127.0.0.1", 9080));

            // Démarre en DockedUnknown
            var dock = new MuseDockDetector();
            dock.NotifyPowerState(true, DateTime.UtcNow);
            var validSamples = new List<MuseMotionSample>();
            double t = 0.0;
            void AddPh(int ph, int n, Func<int, double> w)
            {
                for (int i = 0; i < n; i++) { validSamples.Add(new MuseMotionSample(t, ph, 0, w(i), 0, 0, 1, 0)); t += 0.025; }
            }
            AddPh(0, 15, _ => 0.0);
            AddPh(1, 25, i => i is >= 5 and < 18 ? 18 : 0);
            AddPh(2, 30, i => i is >= 5 and < 20 ? -32 : 0);
            AddPh(3, 25, i => i is >= 5 and < 18 ? 18 : 0);
            int sIdx = 0; double sTime = 0;
            await dock.ProbeAsync(head, () => true, () =>
            {
                var s = validSamples[Math.Min(sIdx++, validSamples.Count - 1)];
                sTime = s.TimeSeconds;
                return (s.Gx, s.Gy, s.Gz, s.Ax, s.Ay, s.Az);
            }, CancellationToken.None, delayMs: (_, _) => Task.CompletedTask, elapsedSeconds: () => sTime);
            Assert.Equal(MuseDockState.DockedUnknown, dock.State);

            // Niveau 2 : image identique à Cuisine -> DockedMapped sans room.scan !
            byte[] nextFrontFrame = kitchenRef;
            var tools = new MuseDeviceTools(
                headController: head,
                dockDetector: dock,
                roomMapStore: reloaded,
                quickRoomFrameCapturer: (facing, _) => Task.FromResult<byte[]?>(facing == "front" ? nextFrontFrame : livingRef),
                roomScanDelay: (_, _) => Task.CompletedTask);
            var refCheckOk = await tools.CheckRoomReferenceAsync(CancellationToken.None);
            Assert.True(refCheckOk.Checked);
            Assert.True(refCheckOk.Matched);
            Assert.Equal("Cuisine", refCheckOk.Room!.Name);
            Assert.Equal(MuseDockState.DockedMapped, dock.State);

            // Niveau 2 : nouvelle pièce (Salon) -> Matched=false
            nextFrontFrame = livingRef;
            var refCheckMiss = await tools.CheckRoomReferenceAsync(CancellationToken.None);
            Assert.True(refCheckMiss.Checked);
            Assert.False(refCheckMiss.Matched);

            // Niveau 3 : room.scan avec pitch=10 -> clampé à MinScanPitchDeg (24°), balayage 5×2 (-80/-40/0/+40/+80) et retour à (12, 48)
            sentPoses.Clear();
            using JsonDocument scanParams = JsonDocument.Parse("""{"pitch": 10}""");
            var scanRes = await tools.TryExecuteAsync("room.scan", scanParams.RootElement, CancellationToken.None);
            Assert.Equal(true, scanRes!["ok"]);
            var scanPayload = Assert.IsType<Dictionary<string, object?>>(scanRes["payload"]);
            Assert.Equal(10, scanPayload["captured_tiles"]);
            Assert.Equal(MuseRoomMapStore.MinScanPitchDeg, scanPayload["pitch"]);
            Assert.Equal(
                new[] { (-80.0, 24.0), (-40.0, 24.0), (0.0, 24.0), (40.0, 24.0), (80.0, 24.0), (12.0, 48.0) },
                sentPoses.ToArray());
            byte[] scanJpeg = Convert.FromBase64String((string)scanPayload["data_base64"]!);
            Assert.InRange(scanJpeg.Length, MuseDeviceTools.MinMuseSpilloverJpegBytes, MuseDeviceTools.MaxCameraJpegBytes);
            string p24Path = reloaded.GetLastScanFilePathForPitch(24.0);
            Assert.Equal(p24Path, scanPayload["saved_path"]);
            Assert.True(File.Exists(p24Path));
            Assert.True(File.Exists(reloaded.LastScanFilePath));
            Assert.Equal((int)scanPayload["raw_bytes"]!, File.ReadAllBytes(p24Path).Length);

            // Second scan (multi-pitch serpentin) à pitch=45° -> sens inverse (+80 -> -80), puis retour explicite à (0, 45)
            sentPoses.Clear();
            var scanSerpentine = await tools.CaptureRoomScanMosaicAsync(
                45.0,
                MuseRoomMapStore.HdMosaicTargetMaxBytes,
                CancellationToken.None,
                reverseYaw: true,
                returnToOriginalPose: true,
                returnYawDeg: 0.0,
                returnPitchDeg: MuseHeadController.ActiveRestPitchDeg);
            Assert.NotNull(scanSerpentine);
            Assert.Equal(45.0, scanSerpentine!.PitchDeg);
            Assert.Equal(
                new[] { (80.0, 45.0), (40.0, 45.0), (0.0, 45.0), (-40.0, 45.0), (-80.0, 45.0), (0.0, 45.0) },
                sentPoses.ToArray());
            string p45Path = reloaded.GetLastScanFilePathForPitch(45.0);
            Assert.Equal(p45Path, scanSerpentine.SavedPath);
            Assert.True(File.Exists(p45Path));

            // room.save_map enregistre le Salon avec summary + la vignette pending du scan et passe en DockedMapped
            using JsonDocument saveParams = JsonDocument.Parse("""
            {
              "room_name": "Salon",
              "summary": "Pièce lumineuse avec TV murale et canapé gris.",
              "landmarks": [
                {"label": "TV murale", "camera": "front", "yaw": 40, "pitch": 26, "description": "TV murale face au canapé"},
                {"label": "Canapé", "camera": "back", "yaw": 0, "pitch": 26, "description": "Canapé gris"}
              ]
            }
            """);
            var saveRes = await tools.TryExecuteAsync("room.save_map", saveParams.RootElement, CancellationToken.None);
            Assert.Equal(true, saveRes!["ok"]);
            var savePayload = Assert.IsType<Dictionary<string, object?>>(saveRes["payload"]);
            Assert.Equal("Salon", savePayload["room_name"]);
            Assert.Equal("Pièce lumineuse avec TV murale et canapé gris.", savePayload["summary"]);
            Assert.Equal(false, savePayload["matched_existing"]);
            Assert.Equal(2, savePayload["landmarks_count"]);
            Assert.Equal("docked_mapped", savePayload["dock_state"]);

            // room.look_at sur un repère devant ("télé" -> synonyme TV murale) : envoie les coordonnées ABSOLUES (40, 26)
            sentPoses.Clear();
            using JsonDocument lookFrontParams = JsonDocument.Parse("""{"landmark": "télé"}""");
            var lookFrontRes = await tools.TryExecuteAsync("room.look_at", lookFrontParams.RootElement, CancellationToken.None);
            Assert.Equal(true, lookFrontRes!["ok"]);
            var lookFrontPayload = Assert.IsType<Dictionary<string, object?>>(lookFrontRes["payload"]);
            Assert.Equal(true, lookFrontPayload["found"]);
            Assert.Equal(false, lookFrontPayload["behind"]);
            Assert.Equal("TV murale", lookFrontPayload["landmark"]);
            Assert.Equal(new[] { (40.0, 26.0) }, sentPoses.ToArray());

            // room.look_at sur un repère derrière (caméra back) : behind=true et ZÉRO mouvement servo
            sentPoses.Clear();
            using JsonDocument lookBackParams = JsonDocument.Parse("""{"landmark": "canape"}""");
            var lookBackRes = await tools.TryExecuteAsync("room.look_at", lookBackParams.RootElement, CancellationToken.None);
            Assert.Equal(true, lookBackRes!["ok"]);
            var lookBackPayload = Assert.IsType<Dictionary<string, object?>>(lookBackRes["payload"]);
            Assert.Equal(true, lookBackPayload["found"]);
            Assert.Equal(true, lookBackPayload["behind"]);
            Assert.Empty(sentPoses);

            // room.list retourne Cuisine + Salon
            using JsonDocument emptyDoc = JsonDocument.Parse("{}");
            var listRes = await tools.TryExecuteAsync("room.list", emptyDoc.RootElement, CancellationToken.None);
            Assert.Equal(true, listRes!["ok"]);
            var listPayload = Assert.IsType<Dictionary<string, object?>>(listRes["payload"]);
            Assert.Equal("Salon", listPayload["current_room_name"]);
            Assert.Equal("Pièce lumineuse avec TV murale et canapé gris.", listPayload["current_room_summary"]);

            // Registration & routing Progressive Disclosure + injection contexte pièce sur mot de repère
            string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r-room", "gadget-test", "Patate"));
            Assert.Contains("\"room.scan\"", regJson);
            Assert.Contains("\"room.save_map\"", regJson);
            Assert.Contains("\"room.list\"", regJson);
            Assert.Contains("\"room.look_at\"", regJson);

            var store = new MuseCredentialStore(tempDir);
            var link = new MuseLiveLink(store, new MuseApiClient(new HttpClient()), new MuseAvatarSync(store), deviceTools: tools);
            string ctx = link.BuildVoiceContextNote(userTranscript: "Où es-tu ? Tu peux scanner la pièce ?");
            Assert.Contains("room.scan", ctx);
            Assert.Contains("room.save_map", ctx);
            Assert.Contains("room.look_at", ctx);

            string lookCtx = link.BuildVoiceContextNote(userTranscript: "Regarde la télé !");
            Assert.Contains("Pièce actuelle : Salon", lookCtx);
            Assert.Contains("TV murale", lookCtx);
            Assert.Contains("Canapé", lookCtx);

            string unrelatedCtx = link.BuildVoiceContextNote(userTranscript: "Quelle heure est-il ?");
            Assert.DoesNotContain("Pièce actuelle :", unrelatedCtx);

            // Garde d'auto-exposition (évite les tuiles surexposées en cours de convergence AE)
            Assert.False(TabletApp.Vision.CameraCapture.IsExposureConverged(235.0, 236.0, 20, 1200.0));
            Assert.False(TabletApp.Vision.CameraCapture.IsExposureConverged(150.0, 165.0, 20, 1200.0));
            Assert.True(TabletApp.Vision.CameraCapture.IsExposureConverged(132.0, 134.0, 20, 1200.0));
            Assert.True(TabletApp.Vision.CameraCapture.ScoreExposureBalance(130.0) < TabletApp.Vision.CameraCapture.ScoreExposureBalance(240.0));
            Assert.True(TabletApp.Vision.CameraCapture.ScoreExposureBalance(130.0) < TabletApp.Vision.CameraCapture.ScoreExposureBalance(5.0));

            // Décalage horizontal Δyaw via bande panoramique 5 vignettes (robuste à un écart d'éclairage)
            // Convention géométrique réelle de la caméra avant : bord gauche (x=0) = centerYaw + 30°, bord droit = centerYaw - 30°.
            static byte[] MakeWorldSliceThumb(double centerYaw, int brightnessShift = 0)
            {
                byte[] gray = new byte[MuseRoomMapStore.ThumbByteCount];
                for (int y = 0; y < MuseRoomMapStore.ThumbHeight; y++)
                {
                    for (int x = 0; x < MuseRoomMapStore.ThumbWidth; x++)
                    {
                        double worldYaw = centerYaw + 30.0 - (x / (double)(MuseRoomMapStore.ThumbWidth - 1)) * 60.0;
                        // Motif unique et non périodique sur [-110°, +110°] (simule fenêtre / poteau / TV distincts)
                        double win = Math.Exp(-Math.Pow((worldYaw + 70.0) / 14.0, 2)) * 90.0;
                        double tv = Math.Exp(-Math.Pow((worldYaw - 45.0) / 12.0, 2)) * (y > 10 ? 85.0 : -45.0);
                        double post = Math.Exp(-Math.Pow((worldYaw - 5.0) / 7.0, 2)) * -70.0;
                        double slope = (worldYaw / 110.0) * (y < 12 ? 35.0 : -35.0);
                        double sig = 125.0 + win + tv + post + slope;
                        gray[y * MuseRoomMapStore.ThumbWidth + x] = (byte)Math.Clamp((int)Math.Round(sig + brightnessShift), 0, 255);
                    }
                }
                return gray;
            }

            var refStrip = MuseRoomMapStore.ScanYawAngles
                .Select(y => (y, MakeWorldSliceThumb(y)))
                .ToList();
            byte[] shiftedProbe = MakeWorldSliceThumb(+40.0, brightnessShift: +20); // base pivotée de +40° + lumière +20
            var stripMatch = MuseRoomMapStore.FindBestYawOffsetInStrip(shiftedProbe, refStrip);
            Assert.NotNull(stripMatch);
            Assert.InRange(stripMatch!.Value.MatchedScanYawDeg, 35.0, 45.0);

            // Stockage 5 vignettes + room.recenter + compensation automatique dans room.look_at
            static byte[] ThumbToJpeg(byte[] gray)
            {
                using var bmp = new SKBitmap(new SKImageInfo(MuseRoomMapStore.ThumbWidth, MuseRoomMapStore.ThumbHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
                for (int y = 0; y < MuseRoomMapStore.ThumbHeight; y++)
                {
                    for (int x = 0; x < MuseRoomMapStore.ThumbWidth; x++)
                    {
                        byte g = gray[y * MuseRoomMapStore.ThumbWidth + x];
                        bmp.SetPixel(x, y, new SKColor(g, g, g));
                    }
                }
                using SKData d = bmp.Encode(SKEncodedImageFormat.Jpeg, 95);
                return d.ToArray();
            }

            var offsetStore = new MuseRoomMapStore(Path.Combine(tempDir, "offset"));
            offsetStore.SetPendingYawThumbs(refStrip);
            offsetStore.SaveRoom(
                "Bureau",
                new[]
                {
                    new MuseRoomLandmark { Label = "TV", Camera = "front", Yaw = 40, Pitch = 26 },
                    new MuseRoomLandmark { Label = "Fenêtre", Camera = "front", Yaw = -80, Pitch = 26 },
                },
                MakeWorldSliceThumb(0.0));

            byte[] shiftedProbeJpeg = ThumbToJpeg(shiftedProbe);
            var offsetTools = new MuseDeviceTools(
                headController: head,
                dockDetector: dock,
                roomMapStore: offsetStore,
                quickRoomFrameCapturer: (_, _) => Task.FromResult<byte[]?>(shiftedProbeJpeg),
                roomScanDelay: (_, _) => Task.CompletedTask);

            var recenterRes = await offsetTools.TryExecuteAsync("room.recenter", emptyDoc.RootElement, CancellationToken.None);
            Assert.Equal(true, recenterRes!["ok"]);
            var recenterPayload = Assert.IsType<Dictionary<string, object?>>(recenterRes["payload"]);
            Assert.Equal(true, recenterPayload["matched"]);
            Assert.InRange(offsetStore.CurrentYawOffsetDeg, -45.0, -35.0);

            // Regarder la TV (enregistrée à +40°) compense le pivot de ~-40° -> vise ~0° !
            sentPoses.Clear();
            using JsonDocument lookTvParams = JsonDocument.Parse("""{"landmark": "TV"}""");
            var lookTvRes = await offsetTools.TryExecuteAsync("room.look_at", lookTvParams.RootElement, CancellationToken.None);
            Assert.Equal(true, lookTvRes!["ok"]);
            Assert.InRange(sentPoses[0].Yaw, -5.0, 5.0);
            Assert.Equal(26.0, sentPoses[0].Pitch);

            // Regarder la Fenêtre (enregistrée à -80°) sort de [-85, +85] après ~-40° -> out_of_range=true !
            sentPoses.Clear();
            using JsonDocument lookWinParams = JsonDocument.Parse("""{"landmark": "Fenêtre"}""");
            var lookWinRes = await offsetTools.TryExecuteAsync("room.look_at", lookWinParams.RootElement, CancellationToken.None);
            var lookWinPayload = Assert.IsType<Dictionary<string, object?>>(lookWinRes!["payload"]);
            Assert.Equal(true, lookWinPayload["out_of_range"]);
            Assert.Empty(sentPoses);

            // Auto-correction naturelle post-mouvement dans room.look_at :
            // sans appeler room.recenter, la base est pivotée de +25° (donc à yaw=+40° on voit +65°),
            // room.look_at("TV") vise 40°, voit 65°, déduit offset=-25° et se réajuste vers ~15° !
            var naturalStore = new MuseRoomMapStore(Path.Combine(tempDir, "natural"));
            naturalStore.SetPendingYawThumbs(refStrip);
            naturalStore.SaveRoom(
                "Bureau",
                new[] { new MuseRoomLandmark { Label = "TV", Camera = "front", Yaw = 40, Pitch = 26 } },
                MakeWorldSliceThumb(0.0));
            byte[] wrongViewAt65Jpeg = ThumbToJpeg(MakeWorldSliceThumb(+65.0));
            var naturalTools = new MuseDeviceTools(
                headController: head,
                dockDetector: dock,
                roomMapStore: naturalStore,
                quickRoomFrameCapturer: (_, _) => Task.FromResult<byte[]?>(wrongViewAt65Jpeg),
                roomScanDelay: (_, _) => Task.CompletedTask);
            sentPoses.Clear();
            var natRes = await naturalTools.TryExecuteAsync("room.look_at", lookTvParams.RootElement, CancellationToken.None);
            var natPayload = Assert.IsType<Dictionary<string, object?>>(natRes!["payload"]);
            Assert.Equal(true, natPayload["visual_adjusted"]);
            Assert.Equal(2, sentPoses.Count);
            Assert.Equal((40.0, 26.0), sentPoses[0]); // 1er regard vers l'ancienne position
            Assert.InRange(sentPoses[1].Yaw, 10.0, 20.0); // réajustement vers 40 - 25 = 15° !
            Assert.InRange(naturalStore.CurrentYawOffsetDeg, -30.0, -20.0);
            Assert.Equal(false, natPayload["visual_fallback"]); // recalage local réussi -> 0 photo envoyée (0 token IA)

            // Cas bord de bande : repère enregistré à +80° (ex. TV), base pivotée de +15° -> à yaw=+80° on voit +95° (au-delà du centre +80°).
            var edgeStore = new MuseRoomMapStore(Path.Combine(tempDir, "edge"));
            edgeStore.SetPendingYawThumbs(refStrip);
            edgeStore.SaveRoom(
                "Bureau",
                new[] { new MuseRoomLandmark { Label = "TV", Camera = "front", Yaw = 80, Pitch = 26 } },
                MakeWorldSliceThumb(0.0));
            byte[] edgeViewAt95Jpeg = ThumbToJpeg(MakeWorldSliceThumb(+95.0));
            var edgeTools = new MuseDeviceTools(
                headController: head,
                dockDetector: dock,
                roomMapStore: edgeStore,
                quickRoomFrameCapturer: (_, _) => Task.FromResult<byte[]?>(edgeViewAt95Jpeg),
                roomScanDelay: (_, _) => Task.CompletedTask);
            sentPoses.Clear();
            var edgeRes = await edgeTools.TryExecuteAsync("room.look_at", lookTvParams.RootElement, CancellationToken.None);
            var edgePayload = Assert.IsType<Dictionary<string, object?>>(edgeRes!["payload"]);
            Assert.Equal(true, edgePayload["visual_adjusted"]);
            Assert.Equal(false, edgePayload["visual_fallback"]);
            Assert.Equal(2, sentPoses.Count);
            Assert.Equal((80.0, 26.0), sentPoses[0]);
            Assert.InRange(sentPoses[1].Yaw, 60.0, 70.0); // 80 - 15 = ~65° !
            Assert.InRange(edgeStore.CurrentYawOffsetDeg, -20.0, -10.0);

            // Repli photo automatique si le recalage local 32x24 échoue (ex. scène masquée / très différente)
            byte[] unknownSceneJpeg = MakeSolidJpeg(10, 10, 10);
            var fallbackTools = new MuseDeviceTools(
                headController: head,
                dockDetector: dock,
                roomMapStore: naturalStore,
                quickRoomFrameCapturer: (_, _) => Task.FromResult<byte[]?>(unknownSceneJpeg),
                roomScanDelay: (_, _) => Task.CompletedTask);
            var fbRes = await fallbackTools.TryExecuteAsync("room.look_at", lookTvParams.RootElement, CancellationToken.None);
            var fbPayload = Assert.IsType<Dictionary<string, object?>>(fbRes!["payload"]);
            Assert.Equal(true, fbPayload["visual_fallback"]);
            Assert.Equal("jpeg-base64", fbPayload["format"]);
            string fbJson = JsonSerializer.Serialize(fbPayload);
            Assert.True(fbJson.IndexOf("\"hint\"", StringComparison.Ordinal) > 0);
            Assert.True(fbJson.IndexOf("\"hint\"", StringComparison.Ordinal) < fbJson.IndexOf("\"data_base64\"", StringComparison.Ordinal));
            Assert.True(fbJson.IndexOf("\"capture_id\"", StringComparison.Ordinal) < fbJson.IndexOf("\"data_base64\"", StringComparison.Ordinal));
            byte[] fbJpeg = Convert.FromBase64String((string)fbPayload["data_base64"]!);
            Assert.InRange(fbJpeg.Length, MuseDeviceTools.MinMuseSpilloverJpegBytes, MuseDeviceTools.MaxCameraJpegBytes);

            Assert.Contains("\"room.recenter\"", regJson);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SilentStop_PreservesSpeechDuringActiveWebAppTurn_AndFiresActionEvent()
    {
        DateTime now = new(2026, 12, 25, 19, 20, 0, DateTimeKind.Utc);

        // Hors webapp : arrêt silencieux normal (faux positif / bruit de fond).
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldPreserveSpeechOnSilentStop(
            webAppOpen: false,
            lastWebAppTurnUtc: now.AddSeconds(-2),
            nowUtc: now,
            isSpeaking: true,
            isTtsReplyInFlight: true,
            deferredReplyCount: 1));

        // Webapp ouverte + action récente (< 15 s) : on préserve l'annonce vocale.
        Assert.True(MuseTablet.UI.MuseTabletForm.ShouldPreserveSpeechOnSilentStop(
            webAppOpen: true,
            lastWebAppTurnUtc: now.AddSeconds(-5),
            nowUtc: now,
            isSpeaking: false,
            isTtsReplyInFlight: false,
            deferredReplyCount: 0));

        // Webapp ouverte + parole en cours ou réponse différée : on préserve.
        Assert.True(MuseTablet.UI.MuseTabletForm.ShouldPreserveSpeechOnSilentStop(
            webAppOpen: true,
            lastWebAppTurnUtc: now.AddSeconds(-60),
            nowUtc: now,
            isSpeaking: true,
            isTtsReplyInFlight: false,
            deferredReplyCount: 0));
        Assert.True(MuseTablet.UI.MuseTabletForm.ShouldPreserveSpeechOnSilentStop(
            webAppOpen: true,
            lastWebAppTurnUtc: DateTime.MinValue,
            nowUtc: now,
            isSpeaking: false,
            isTtsReplyInFlight: false,
            deferredReplyCount: 1));

        // Webapp ouverte mais inactive depuis longtemps sans parole : un vrai faux réveil est coupé.
        Assert.False(MuseTablet.UI.MuseTabletForm.ShouldPreserveSpeechOnSilentStop(
            webAppOpen: true,
            lastWebAppTurnUtc: now.AddSeconds(-30),
            nowUtc: now,
            isSpeaking: false,
            isTtsReplyInFlight: false,
            deferredReplyCount: 0));

        // WebAppActionInvoked se déclenche pour human_played mais pas pour state.
        var invoked = new List<string>();
        var tools = new MuseDeviceTools
        {
            WebAppActionCaller = (name, _, _) => Task.FromResult(new Dictionary<string, object?> { ["ok"] = true, ["action"] = name }),
        };
        tools.WebAppActionInvoked += name => invoked.Add(name);

        using JsonDocument stateDoc = JsonDocument.Parse("""{"name":"state"}""");
        _ = await tools.TryExecuteAsync("webapp.call_action", stateDoc.RootElement, CancellationToken.None);
        Assert.Empty(invoked);

        using JsonDocument playDoc = JsonDocument.Parse("""{"name":"human_played","params":{"card":"2 vert"}}""");
        _ = await tools.TryExecuteAsync("webapp.call_action", playDoc.RootElement, CancellationToken.None);
        Assert.Equal(new[] { "human_played" }, invoked);

        // La description commands_v2 de conversation.stop interdit silent=true après un tour de jeu.
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r-stop", "gadget-test", "Patate"));
        Assert.Contains("NEVER call silent=true after playing a game turn", regJson);
    }

    [Fact]
    public async Task VoiceSetTone_ResolvesPresetsAliasesAndRegistersInCommandsV2()
    {
        var store = new MuseCredentialStore(Path.Combine(Path.GetTempPath(), "muse-tone-test-" + Guid.NewGuid().ToString("N")));
        var tools = new MuseDeviceTools();
        var events = new List<(string Tone, float Pitch, float Robot, float VocoderHz)>();
        tools.VoiceToneChanged += (tone, pitch, robot, vocoderHz) => events.Add((tone, pitch, robot, vocoderHz));

        var link = new MuseLiveLink(store, new MuseApiClient(new HttpClient()), new MuseAvatarSync(store), deviceTools: tools);
        string regJson = JsonSerializer.Serialize(MuseLiveLink.BuildRegisterMessage("r-tone", "gadget-test", "Patate"));
        Assert.Contains("\"voice.set_tone\"", regJson);

        using JsonDocument graveDoc = JsonDocument.Parse("""{"tone":"tres_grave"}""");
        var rGrave = await tools.TryExecuteAsync("voice.set_tone", graveDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, rGrave!["ok"]);
        var gravePayload = Assert.IsType<Dictionary<string, object?>>(rGrave["payload"]);
        Assert.Equal("tres_grave", gravePayload["tone"]);
        Assert.Equal(0.76f, gravePayload["pitch"]);
        Assert.Equal(0.0f, gravePayload["robot_mix"]);
        Assert.Equal(0.0f, gravePayload["vocoder_hz"]);

        using JsonDocument ecureuilDoc = JsonDocument.Parse("""{"tone":"écureuil"}""");
        var rEcureuil = await tools.TryExecuteAsync("voice.set_tone", ecureuilDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, rEcureuil!["ok"]);
        var ecureuilPayload = Assert.IsType<Dictionary<string, object?>>(rEcureuil["payload"]);
        Assert.Equal("ecureuil", ecureuilPayload["tone"]);
        Assert.Equal(1.78f, ecureuilPayload["pitch"]);

        using JsonDocument heliumDoc = JsonDocument.Parse("""{"tone":"hélium"}""");
        var rHelium = await tools.TryExecuteAsync("voice.set_tone", heliumDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, rHelium!["ok"]);
        var heliumPayload = Assert.IsType<Dictionary<string, object?>>(rHelium["payload"]);
        Assert.Equal("helium", heliumPayload["tone"]);
        Assert.Equal(2.35f, heliumPayload["pitch"]);

        using JsonDocument robotDoc = JsonDocument.Parse("""{"tone":"ordinateur"}""");
        var rRobot = await tools.TryExecuteAsync("voice.set_tone", robotDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, rRobot!["ok"]);
        var robotPayload = Assert.IsType<Dictionary<string, object?>>(rRobot["payload"]);
        Assert.Equal("robot", robotPayload["tone"]);
        Assert.Equal(165.0f, robotPayload["vocoder_hz"]);

        using JsonDocument patateDoc = JsonDocument.Parse("""{"tone":"normal"}""");
        var rPatate = await tools.TryExecuteAsync("voice.set_tone", patateDoc.RootElement, CancellationToken.None);
        Assert.Equal(true, rPatate!["ok"]);
        var patatePayload = Assert.IsType<Dictionary<string, object?>>(rPatate["payload"]);
        Assert.Equal("patate", patatePayload["tone"]);
        Assert.Equal(1.28f, patatePayload["pitch"]);

        using JsonDocument badDoc = JsonDocument.Parse("""{"tone":"extraterrestre"}""");
        var rBad = await tools.TryExecuteAsync("voice.set_tone", badDoc.RootElement, CancellationToken.None);
        Assert.Equal(false, rBad!["ok"]);

        Assert.Equal(new[]
        {
            ("tres_grave", 0.76f, 0.0f, 0.0f),
            ("ecureuil", 1.78f, 0.0f, 0.0f),
            ("helium", 2.35f, 0.0f, 0.0f),
            ("robot", 1.0f, 0.0f, 165.0f),
            ("patate", 1.28f, 0.0f, 0.0f),
        }, events);

        string hint = link.BuildVoiceContextNote(userTranscript: "Parle comme un robot !");
        Assert.Contains("voice.set_tone", hint);

        // Vérifie que le vocoder 165 Hz produit un PCM 16-bit valide et non silencieux.
        byte[] sine = new byte[2400 * 2];
        for (int i = 0; i < 2400; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * 220.0 * i / 24000.0) * 12000.0);
            sine[i * 2] = (byte)(s & 0xFF);
            sine[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        byte[] voc = MuseVoiceNoteClient.ApplyChannelVocoderPcm16(sine, 24000, f0: 165.0f);
        Assert.Equal(sine.Length, voc.Length);
        int maxAbs = 0;
        for (int i = 0; i < 2400; i++)
        {
            int v = Math.Abs((short)(voc[i * 2] | (voc[i * 2 + 1] << 8)));
            if (v > maxAbs) maxAbs = v;
        }
        Assert.True(maxAbs > 1000, $"Expected audible vocoder output, got maxAbs={maxAbs}");
    }

    private sealed class StubLocationService(TabletApp.AI.DeviceLocation loc) : TabletApp.AI.IDeviceLocationService
    {
        public Task<TabletApp.AI.DeviceLocation?> GetLocationAsync(CancellationToken ct) => Task.FromResult<TabletApp.AI.DeviceLocation?>(loc);
    }

    private sealed class StubWeatherService(string summary) : TabletApp.AI.IWeatherService
    {
        public Task<string> GetWeatherSummaryAsync(string? city, CancellationToken ct, string? day = null) => Task.FromResult(summary);
    }

    // -------------------------------------------------------------------------
    // Helpers & Fakes
    // -------------------------------------------------------------------------

    private static byte[] CreateTonePcm16(int samples, short amplitude)
    {
        byte[] buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short v = (short)(Math.Sin(2.0 * Math.PI * i / 24.0) * amplitude);
            buf[i * 2] = (byte)(v & 0xFF);
            buf[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return buf;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(15, ct);
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _fn(request, cancellationToken);
    }

    private sealed class RecordingAudioSink : IMuseAudioSink
    {
        public int TotalBytes { get; private set; }
        public int FlushCount { get; private set; }
        public void WritePcm24k(byte[] pcm24k) => TotalBytes += pcm24k.Length;
        public void Flush() => FlushCount++;
    }

    private sealed class FakeMuseStream : IMuseStream
    {
        private readonly int _status;
        private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
        private readonly List<string> _sent = new();
        private readonly object _lock = new();

        public long StreamId => 1;
        public IReadOnlyList<string> SentLines
        {
            get { lock (_lock) return _sent.ToList(); }
        }

        public FakeMuseStream(int status) => _status = status;

        public void PushServerEvent(string jsonLine) => _incoming.Writer.TryWrite(jsonLine);

        public Task<int> WaitResponseStatusAsync(CancellationToken ct) => Task.FromResult(_status);

        public Task SendBodyAsync(byte[] data, bool endBody = false, CancellationToken ct = default)
        {
            string text = Encoding.UTF8.GetString(data);
            lock (_lock)
            {
                foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    _sent.Add(line.Trim());
                }
            }
            return Task.CompletedTask;
        }

        public async Task WaitSentCountAsync(int expectedCount, CancellationToken ct)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_sent.Count >= expectedCount) return;
                }
                ct.ThrowIfCancellationRequested();
                await Task.Delay(10, ct);
            }
        }

        public async IAsyncEnumerable<byte[]> ReadChunksAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (string line in _incoming.Reader.ReadAllAsync(ct))
            {
                yield return Encoding.UTF8.GetBytes(line + "\n");
            }
        }

        public async IAsyncEnumerable<string> ReadLinesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (string line in _incoming.Reader.ReadAllAsync(ct))
            {
                yield return line;
            }
        }

        public ValueTask DisposeAsync()
        {
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeMuseNoiseSession : IMuseNoiseSession
    {
        private readonly string _identityJson;
        private readonly FakeMuseStream? _stream;
        private readonly Func<string, string, MuseServiceType, MuseHttpReply?>? _customHandler;

        public bool IsOpen => true;
        public MuseServiceType LastRequestService { get; private set; }
        public List<(string Method, string Path, MuseServiceType Service)> Requests { get; } = new();

        public FakeMuseNoiseSession(
            string identityJson,
            FakeMuseStream? stream = null,
            Func<string, string, MuseServiceType, MuseHttpReply?>? customHandler = null)
        {
            _identityJson = identityJson;
            _stream = stream;
            _customHandler = customHandler;
        }

        public Task<MuseHttpReply> RequestAsync(
            string method,
            string path,
            byte[]? body = null,
            MuseServiceType service = MuseServiceType.ServiceDaemon,
            IReadOnlyList<MuseHeader>? headers = null,
            CancellationToken ct = default)
        {
            LastRequestService = service;
            Requests.Add((method, path, service));
            if (_customHandler?.Invoke(method, path, service) is { } custom)
            {
                return Task.FromResult(custom);
            }
            byte[] replyBody = path == "/api/gadget/identity"
                ? Encoding.UTF8.GetBytes(_identityJson)
                : Encoding.UTF8.GetBytes("{\"ok\":true}");
            return Task.FromResult(new MuseHttpReply(200, Array.Empty<MuseHeader>(), replyBody));
        }

        public Task<IMuseStream> StartStreamRequestAsync(
            string method,
            string path,
            MuseServiceType service = MuseServiceType.ServiceDaemon,
            IReadOnlyList<MuseHeader>? headers = null,
            CancellationToken ct = default)
        {
            Requests.Add((method, path, service));
            return Task.FromResult<IMuseStream>(_stream ?? new FakeMuseStream(200));
        }

        public Task<IMuseStream> StartHttpStreamAsync(
            string method,
            string path,
            byte[]? body = null,
            MuseServiceType service = MuseServiceType.ServiceDaemon,
            IReadOnlyList<MuseHeader>? headers = null,
            CancellationToken ct = default)
        {
            Requests.Add((method, path, service));
            return Task.FromResult<IMuseStream>(_stream ?? new FakeMuseStream(200));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
