using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace HyPanel.Agent.Backends.Xray;

/// <summary>Unary StatsService.QueryStats on Xray's loopback h2c endpoint. Never reset its counters.</summary>
internal static class XrayStatsClient
{
    private const int MaximumBytes = 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    // gRPC envelope + QueryStatsRequest { pattern: "user>>>" }. Proto3 omits reset=false.
    private static readonly byte[] Query = [0, 0, 0, 0, 9, 0x0a, 7, .. "user>>>"u8];

    public static async Task<List<(string Name, long Value)>> QueryAsync(int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"http://127.0.0.1:{port}/xray.app.stats.command.StatsService/QueryStats")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(Query)
        };
        request.Headers.TE.ParseAdd("trailers");
        request.Content.Headers.ContentType = new("application/grpc");
        try
        {
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes) return [];
            await response.Content.LoadIntoBufferAsync(MaximumBytes, timeout.Token);
            if (!response.TrailingHeaders.TryGetValues("grpc-status", out var status) || !status.SequenceEqual(["0"]))
                return [];
            return Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                   || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The process can be starting or restarting. Keep the last baseline and retry on the next poll.
            return [];
        }
    }

    // Xray app/stats/command/command.proto: QueryStatsResponse contains repeated Stat {name, value}.
    // Reject malformed frames as a unit so partial results never replace accounting baselines.
    internal static List<(string Name, long Value)> Parse(ReadOnlySpan<byte> frame)
    {
        if (frame.Length is < 5 or > MaximumBytes || frame[0] != 0 ||
            BinaryPrimitives.ReadUInt32BigEndian(frame[1..]) != frame.Length - 5)
            throw new InvalidDataException();
        var result = new List<(string, long)>();
        var reader = new ProtoReader(frame[5..]);
        while (reader.Next(out var field))
        {
            if (field != 10) { reader.Skip(field); continue; }
            var stat = new ProtoReader(reader.Bytes());
            string? name = null;
            long value = 0;
            while (stat.Next(out var tag))
            {
                if (tag == 10) name = Encoding.UTF8.GetString(stat.Bytes());
                else if (tag == 16) value = (long)stat.Varint();
                else stat.Skip(tag);
            }
            if (!string.IsNullOrEmpty(name) && value >= 0) result.Add((name, value));
        }
        return result;
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;

        public bool Next(out ulong tag)
        {
            if (remaining.IsEmpty) { tag = 0; return false; }
            tag = Varint();
            if (tag is < 8 or > uint.MaxValue) throw new InvalidDataException();
            return true;
        }

        public ulong Varint()
        {
            ulong value = 0;
            for (var shift = 0; shift <= 63; shift += 7)
            {
                if (remaining.IsEmpty) throw new InvalidDataException();
                var b = remaining[0];
                remaining = remaining[1..];
                if (shift == 63 && b > 1) throw new InvalidDataException();
                value |= (ulong)(b & 127) << shift;
                if (b < 128) return value;
            }
            throw new InvalidDataException();
        }

        public ReadOnlySpan<byte> Bytes() => Take(Varint());

        private ReadOnlySpan<byte> Take(ulong count)
        {
            if (count > (ulong)remaining.Length) throw new InvalidDataException();
            var result = remaining[..(int)count];
            remaining = remaining[(int)count..];
            return result;
        }

        public void Skip(ulong tag)
        {
            switch (tag & 7)
            {
                case 0: Varint(); break;
                case 1: Take(8); break;
                case 2: Bytes(); break;
                case 5: Take(4); break;
                default: throw new InvalidDataException();
            }
        }
    }
}
