using System.Buffers.Binary;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace ServiceLib.Services.CoreConfig;

internal sealed class XrayRoundRobinStartup(
    string configPath, int port, string password, List<XrayRoundRobinStartup.PendingBalancer> pending)
{
    private const string ApiTag = "v2rayn-round-robin-startup-api";
    private const string ApiInbound = ApiTag + "-in";
    private const string ApiUser = "v2rayn";
    private const string ObservationRpc = "/xray.core.app.observatory.command.ObservatoryService/GetOutboundStatus";
    private const string OverrideRpc = "/xray.app.router.command.RoutingService/OverrideBalancerTarget";

    internal sealed record PendingBalancer(string Tag, string Target, HashSet<string> Members);

    internal string ConfigFileName => Path.GetFileName(configPath);

    internal static async Task<XrayRoundRobinStartup?> PrepareAsync(string configPath)
    {
        var content = await File.ReadAllTextAsync(configPath);
        const string block = CoreConfigV2rayService.HealthCheckedBalancerBlockTag;
        if (!content.Contains(block, StringComparison.Ordinal)
            || JsonUtils.ParseJson(content) is not JsonObject config
            || config["api"] is not null
            || config["routing"] is not JsonObject routing
            || routing["balancers"] is not JsonArray balancers
            || routing["rules"] is not JsonArray rules
            || config["outbounds"] is not JsonArray outbounds)
        {
            return null;
        }

        var groups = balancers.OfType<JsonObject>()
            .Where(item => item["fallbackTag"]?.ToString() == block
                && item["strategy"]?["type"]?.ToString() == "roundRobin"
                && item["selector"] is JsonArray { Count: > 0 })
            .ToArray();
        if (groups.Length == 0)
        {
            return null;
        }

        var pending = new List<PendingBalancer>(groups.Length);
        foreach (var group in groups)
        {
            var tag = group["tag"]!.GetValue<string>();
            var members = group["selector"]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();
            var target = "v2rayn-round-robin-startup-switch-" + tag;
            var inbound = target + "-in";
            var rotation = group.DeepClone().AsObject();
            rotation["tag"] = target + "-rotation";
            balancers.Add(rotation);
            group["selector"] = new JsonArray(JsonValue.Create(members[0]));
            group.Remove("fallbackTag"); // Without a fallback, the stock balancer picks its only member.

            outbounds.Add(new JsonObject
            {
                ["tag"] = target, ["protocol"] = "loopback",
                ["settings"] = new JsonObject { ["inboundTag"] = inbound },
            });
            rules.Insert(0, new JsonObject
            {
                ["type"] = "field", ["inboundTag"] = new JsonArray(JsonValue.Create(inbound)),
                ["balancerTag"] = rotation["tag"]!.GetValue<string>(),
            });
            pending.Add(new(tag, target, members.ToHashSet(StringComparer.Ordinal)));
        }

        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var password = Guid.NewGuid().ToString("N");
        config["api"] = new JsonObject
        {
            ["tag"] = ApiTag,
            ["services"] = new JsonArray(JsonValue.Create("ObservatoryService"), JsonValue.Create("RoutingService")),
        };
        var inbounds = (config["inbounds"] ??= new JsonArray()).AsArray();
        inbounds.Add(new JsonObject
        {
            ["tag"] = ApiInbound, ["listen"] = "127.0.0.1", ["port"] = port, ["protocol"] = "socks",
            ["settings"] = new JsonObject
            {
                ["auth"] = "password",
                ["accounts"] = new JsonArray(new JsonObject { ["user"] = ApiUser, ["pass"] = password }),
            },
        });
        rules.Insert(0, new JsonObject
        {
            ["type"] = "field", ["inboundTag"] = new JsonArray(JsonValue.Create(ApiInbound)), ["outboundTag"] = ApiTag,
        });

        var runtimePath = Path.Combine(Path.GetDirectoryName(configPath)!, $"config-round-robin-{Guid.NewGuid():N}.json");
        var startup = new XrayRoundRobinStartup(runtimePath, port, password, pending);
        try
        {
            await File.WriteAllTextAsync(runtimePath, JsonUtils.Serialize(config));
            return startup;
        }
        catch
        {
            startup.DeleteConfigFile();
            throw;
        }
    }

    internal async Task CompleteAsync(ProcessService process)
    {
        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://127.0.0.1:{port}")
            {
                Credentials = new NetworkCredential(ApiUser, password),
            },
        };
        using var client = new HttpClient(handler) { BaseAddress = new("http://xray-api.invalid"), Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            while (pending.Count > 0 && !process.HasExited)
            {
                try
                {
                    var report = await InvokeAsync(client, ObservationRpc, []);
                    var observed = ReadMessageFields(report, 1)
                        .SelectMany(result => ReadMessageFields(result, 1))
                        .SelectMany(status => ReadMessageFields(status, 4))
                        .Select(tag => Encoding.UTF8.GetString(tag.Span))
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var group in pending.Where(group => group.Members.IsSubsetOf(observed)).ToArray())
                    {
                        await InvokeAsync(client, OverrideRpc, EncodeOverride(group.Tag, group.Target));
                        pending.Remove(group);
                    }
                }
                catch (HttpRequestException)
                {
                    // The management listener may still be starting.
                }
                catch (OperationCanceledException)
                {
                    // A timed-out request can be repeated without changing the route.
                }

                if (pending.Count > 0)
                {
                    await Task.Delay(200);
                }
            }
        }
        catch (InvalidOperationException) when (IsStopped(process))
        {
        }
        catch (Exception ex)
        {
            Logging.SaveLog(nameof(XrayRoundRobinStartup), ex);
        }
        finally
        {
            DeleteConfigFile();
        }
    }

    private static bool IsStopped(ProcessService process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    internal void DeleteConfigFile()
    {
        try
        {
            File.Delete(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.SaveLog(nameof(XrayRoundRobinStartup), ex);
        }
    }

    private static async Task<ReadOnlyMemory<byte>> InvokeAsync(HttpClient client, string path, byte[] payload)
    {
        var frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame, 5);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(frame),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TE.ParseAdd("trailers");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsByteArrayAsync();
        if (!response.TrailingHeaders.TryGetValues("grpc-status", out var status) || status.SingleOrDefault() != "0"
            || body.Length < 5 || body[0] != 0 || BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(1)) != body.Length - 5)
        {
            throw new HttpRequestException("Xray returned an invalid gRPC response.");
        }
        return body.AsMemory(5);
    }

    // Both Xray RPCs use protobuf length-delimited fields for messages and strings.
    private static IEnumerable<ReadOnlyMemory<byte>> ReadMessageFields(ReadOnlyMemory<byte> data, int number)
    {
        while (!data.IsEmpty)
        {
            var tag = ReadVarint(ref data);
            switch (tag & 7)
            {
                case 0:
                    ReadVarint(ref data);
                    break;
                case 1:
                    data = data[8..];
                    break;
                case 2:
                    var length = checked((int)ReadVarint(ref data));
                    var value = data[..length];
                    data = data[length..];
                    if ((tag >> 3) == (ulong)number)
                    {
                        yield return value;
                    }
                    break;
                case 5:
                    data = data[4..];
                    break;
                default:
                    throw new InvalidDataException("Invalid Xray protobuf field.");
            }
        }
    }

    private static ulong ReadVarint(ref ReadOnlyMemory<byte> data)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64 && !data.IsEmpty; shift += 7)
        {
            var next = data.Span[0];
            data = data[1..];
            value |= (ulong)(next & 127) << shift;
            if (next < 128)
            {
                return value;
            }
        }
        throw new InvalidDataException("Invalid Xray protobuf integer.");
    }

    private static byte[] EncodeOverride(string tag, string target)
    {
        using var output = new MemoryStream();
        WriteStringField(output, 1, tag);
        WriteStringField(output, 2, target);
        return output.ToArray();
    }

    private static void WriteStringField(Stream output, int field, string value)
    {
        output.WriteByte((byte)((field << 3) | 2));
        var utf8 = Encoding.UTF8.GetBytes(value);
        var length = utf8.Length;
        while (length >= 128)
        {
            output.WriteByte((byte)((length & 127) | 128));
            length >>= 7;
        }
        output.WriteByte((byte)length);
        output.Write(utf8);
    }
}
