using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ChatProto.Bindings;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Cli;

/// <summary>
/// Sends hostile and malformed input to a server and checks it answers with the error the spec
/// requires and keeps serving other clients. Targets the canonical TCP binding, where the wire
/// format can be driven byte by byte.
/// </summary>
public static class FuzzCommand
{
    public static int Run(Args args)
    {
        if (args.Has("help"))
        {
            Out.Bold("chatproto fuzz — hostile wire-level input for a server");
            Console.WriteLine();
            Console.WriteLine("  chatproto fuzz [tcp://host:port] [--verbose]");
            Console.WriteLine();
            Console.WriteLine("Each case opens its own connection and asserts the SPEC/08 §8.10 behaviour:");
            Console.WriteLine("  overwritten length prefix, non-JSON payload, zero-length frame, split and");
            Console.WriteLine("  coalesced frames, frames before hello, bad version, incomplete capabilities,");
            Console.WriteLine("  forged identity, unknown kind, duplicate ids, missing fields, missing targets.");
            Console.WriteLine("It finishes by proving a normal client still works, so a crash is visible.");
            return 0;
        }

        var target = args.At(0) ?? "tcp://127.0.0.1:7480";
        Endpoint endpoint;
        try
        {
            endpoint = Endpoint.Parse(target);
        }
        catch (FormatException ex)
        {
            throw new CliUsageException($"invalid endpoint: {ex.Message}", "example: chatproto fuzz tcp://127.0.0.1:7480");
        }

        if (!endpoint.IsTcp)
            throw new CliUsageException("fuzz drives raw bytes, so it needs the tcp:// binding",
                "point it at the TCP port, e.g. tcp://127.0.0.1:7480");

        var checks = new Checks();
        Out.Bold("ChatProtocol wire fuzzing");
        Out.Dim($"target {endpoint.Url}");
        Out.Dim("each case gets a fresh connection");

        var conv = "fuzz";

        // 1. A length prefix larger than any allowed frame.
        Run(checks, "oversized length prefix", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendLengthOnly(0x7FFF_FFFF);
            var frame = client.ReadFrame(4000);
            return ExpectError(frame, "frame_too_large", expectClose: true, client);
        });

        // 2. Payload that is not JSON at all.
        Run(checks, "non-JSON payload", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendRaw(Wire.Pack("this is not json"));
            return ExpectError(client.ReadFrame(4000), "malformed_frame");
        });

        // 3. Payload is JSON but not an object.
        Run(checks, "JSON array instead of an object", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendRaw(Wire.Pack("[1,2,3]"));
            return ExpectError(client.ReadFrame(4000), "malformed_frame");
        });

        // 4. Zero-length frame.
        Run(checks, "zero-length frame", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendLengthOnly(0);
            return ExpectError(client.ReadFrame(4000), "malformed_frame");
        });

        // 5. A message before hello (§8.3).
        Run(checks, "message before hello", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Envelope.Text(conv, "ad1_fuzz", "too early")));
            return ExpectError(client.ReadFrame(4000), "handshake_required");
        });

        // 6. Unknown protocol version.
        Run(checks, "hello with unsupported version", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Hello(99)));
            return ExpectError(client.ReadFrame(4000), "unsupported_version");
        });

        // 7. Capabilities that omit required root types (§7.2 MUST declare all five).
        Run(checks, "hello with incomplete root types", () =>
        {
            using var client = RawClient.Connect(endpoint);
            var hello = Hello(1);
            hello["capabilities"]!["types"]!["roots"] = Js.Arr(["text"]);
            client.SendPayload(Js.Compact(hello));
            return ExpectError(client.ReadFrame(4000), "invalid_capabilities");
        });

        // 8. Forged identity document: actor is not the hash of the key.
        Run(checks, "forged identity document", () =>
        {
            using var client = RawClient.Connect(endpoint);
            var hello = Hello(1);
            hello["auth"] = new JsonObject
            {
                ["actor"] = "ad1_" + new string('0', 64),
                ["device"] = "d_forged",
                ["nonce"] = "AAAA",
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["sig"] = "AAAA"
            };
            hello["identity_document"] = new JsonObject
            {
                ["v"] = 1,
                ["actor"] = "ad1_" + new string('0', 64),
                ["identity_key"] = new JsonObject { ["ed25519"] = "AAAA", ["ml-dsa-65"] = "AAAA" },
                ["devices"] = new JsonArray(),
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["sig"] = "AAAA"
            };
            client.SendPayload(Js.Compact(hello));
            return ExpectError(client.ReadFrame(6000), "unauthorized", expectClose: true, client);
        });

        // 9. Unknown frame kind after a good handshake (§8.10: error, stay open).
        Run(checks, "unknown frame kind", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Hello(1)));
            if (client.ReadFrame(4000) is null) return (false, "no welcome");

            client.SendPayload(new JsonObject { ["v"] = 1, ["kind"] = "definitely-not-a-kind" }.ToJsonString());
            var result = ExpectError(client.ReadFrame(4000), "unknown_kind");
            if (!result.Ok) return result;

            // The connection must still be usable after an unknown kind.
            client.SendPayload(new JsonObject { ["v"] = 1, ["kind"] = "ping", ["ts"] = 1 }.ToJsonString());
            var pong = client.ReadFrame(4000);
            return (Js.Str(pong, "kind") == "pong", $"expected pong, got {Js.Compact(pong)}");
        });

        // 10. Two frames arriving in a single write must both be dispatched (§8.5).
        Run(checks, "coalesced frames in one write", () =>
        {
            using var client = RawClient.Connect(endpoint);
            var helloBytes = Wire.Pack(Js.Compact(Hello(1)));
            var pingBytes = Wire.Pack(new JsonObject { ["v"] = 1, ["kind"] = "ping", ["ts"] = 7 }.ToJsonString());

            var combined = new byte[helloBytes.Length + pingBytes.Length];
            helloBytes.CopyTo(combined, 0);
            pingBytes.CopyTo(combined, helloBytes.Length);
            client.SendRaw(combined);

            var welcome = client.ReadFrame(4000);
            var pong = client.ReadFrame(4000);
            return (Js.Str(welcome, "kind") == "welcome" && Js.Str(pong, "kind") == "pong",
                $"got {Js.Str(welcome, "kind")} then {Js.Str(pong, "kind")}");
        });

        // 11. A frame delivered one byte at a time must be reassembled.
        Run(checks, "frame split across writes", () =>
        {
            using var client = RawClient.Connect(endpoint);
            var bytes = Wire.Pack(Js.Compact(Hello(1)));
            foreach (var b in bytes)
            {
                client.SendRaw([b]);
                Thread.Sleep(1);
            }
            var welcome = client.ReadFrame(6000);
            return (Js.Str(welcome, "kind") == "welcome", $"got {Js.Compact(welcome)}");
        });

        // 12. Duplicate message ids must re-ack the original seq (§3.3).
        Run(checks, "duplicate message id", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Hello(1)));
            if (client.ReadFrame(4000) is null) return (false, "no welcome");

            var message = Envelope.Text(conv, "ad1_fuzz", "same id twice");
            var json = Js.Compact(message);

            client.SendPayload(json);
            var ack1 = client.ReadFrame(4000);
            client.SendPayload(json);
            var ack2 = client.ReadFrame(4000);

            var seq1 = Js.Long(ack1, "seq");
            var seq2 = Js.Long(ack2, "seq");
            return (seq1 is not null && seq1 == seq2,
                $"expected identical seq, got {seq1} and {seq2}");
        });

        // 13. A message missing required envelope fields.
        Run(checks, "message with no id", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Hello(1)));
            if (client.ReadFrame(4000) is null) return (false, "no welcome");

            client.SendPayload(Js.Compact(new JsonObject
            {
                ["v"] = 1,
                ["kind"] = "message",
                ["conv"] = conv,
                ["from"] = "ad1_fuzz",
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["type"] = "text",
                ["root"] = "text",
                ["body"] = Js.Obj(("text", "no id"))
            }));

            return ExpectError(client.ReadFrame(4000), "invalid_message");
        });

        // 14. Recall of a message that does not exist.
        Run(checks, "recall of a missing target", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Hello(1)));
            if (client.ReadFrame(4000) is null) return (false, "no welcome");

            client.SendPayload(Js.Compact(Control.Recall(conv, "ad1_fuzz", "01NOTAREALMESSAGEID0000000")));
            return ExpectError(client.ReadFrame(4000), "not_found");
        });

        // 15. After all of that, a normal client must still work.
        Run(checks, "server still serves a normal client", () =>
        {
            using var client = RawClient.Connect(endpoint);
            client.SendPayload(Js.Compact(Hello(1)));
            var welcome = client.ReadFrame(4000);
            if (Js.Str(welcome, "kind") != "welcome") return (false, $"no welcome: {Js.Compact(welcome)}");

            client.SendPayload(Js.Compact(Envelope.Text(conv, "ad1_fuzz", "still alive")));
            var ack = client.ReadFrame(4000);
            return (Js.Long(ack, "seq") is not null, $"no ack: {Js.Compact(ack)}");
        });

        return checks.Finish("fuzz");
    }

    private static void Run(Checks checks, string name, Func<(bool Ok, string Detail)> scenario)
    {
        try
        {
            var (ok, detail) = scenario();
            if (ok) checks.Pass(name);
            else checks.Fail(name, detail);
        }
        catch (Exception ex)
        {
            checks.Fail(name, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static (bool Ok, string Detail) ExpectError(
        JsonObject? frame,
        string expectedCode,
        bool expectClose = false,
        RawClient? client = null)
    {
        if (frame is null) return (false, "no frame received");

        var kind = Js.Str(frame, "kind");
        if (kind != "error") return (false, $"expected error/{expectedCode}, got {Js.Compact(frame)}");

        var code = Js.Str(frame, "code");
        if (code != expectedCode) return (false, $"expected {expectedCode}, got {code}");

        if (expectClose && client is not null && !client.WaitForClose(4000))
            return (false, "connection was not closed after the error");

        return (true, "");
    }

    private static JsonObject Hello(int version) => new()
    {
        ["v"] = version,
        ["kind"] = "hello",
        ["client"] = new JsonObject { ["name"] = "chatproto-fuzz", ["version"] = "1.0.0", ["actor"] = "ad1_fuzz" },
        ["capabilities"] = Capabilities.ClientDefault()
    };

    /// <summary>Minimal synchronous TCP client used to write bytes the normal client never would.</summary>
    private sealed class RawClient : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;

        private RawClient(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
            _stream.ReadTimeout = 8000;
        }

        public static RawClient Connect(Endpoint endpoint)
        {
            var client = new TcpClient { NoDelay = true };
            if (!client.ConnectAsync(endpoint.Host, endpoint.Port).Wait(TimeSpan.FromSeconds(8)))
                throw new TimeoutException($"could not connect to {endpoint.Host}:{endpoint.Port}");
            return new RawClient(client);
        }

        public void SendRaw(byte[] bytes)
        {
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush();
        }

        public void SendPayload(string json) => SendRaw(Wire.Pack(json));

        public void SendLengthOnly(uint length)
        {
            Span<byte> header = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, length);
            SendRaw(header.ToArray());
        }

        public JsonObject? ReadFrame(int timeoutMs)
        {
            _stream.ReadTimeout = timeoutMs;
            try
            {
                var header = new byte[4];
                if (!ReadExact(header, 4)) return null;

                var length = (uint)((header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3]);
                if (length == 0 || length > 8 * 1024 * 1024) return null;

                var payload = new byte[length];
                if (!ReadExact(payload, (int)length)) return null;
                return JsonNode.Parse(Encoding.UTF8.GetString(payload)) as JsonObject;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool ReadExact(byte[] buffer, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = _stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        public bool WaitForClose(int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            try
            {
                _stream.ReadTimeout = 500;
                var probe = new byte[256];
                while (Environment.TickCount64 < deadline)
                {
                    if (_stream.Read(probe, 0, probe.Length) == 0) return true;
                }
            }
            catch (Exception)
            {
                return true; // reset or closed both mean the server dropped the connection
            }
            return false;
        }

        public void Dispose()
        {
            try { _stream.Dispose(); } catch (Exception) { }
            _client.Dispose();
        }
    }
}
