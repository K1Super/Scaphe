using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace Scaphe;

/// <summary>
/// 北京时间源：以 NTP 为主、HTTP 时间接口为辅，修正本机时钟偏差后固定按 UTC+8 显示。
/// 同步失败时保持上一次偏差，不阻塞界面。
/// </summary>
internal static class TimeService
{
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);
    private static readonly string[] NtpServers = { "ntp.aliyun.com", "ntp.tencent.com" };
    private static readonly Uri[] HttpSources =
    {
        new("https://api.m.taobao.com/rest/api3.do?api=mtop.common.getTimestamp"),
        new("https://www.baidu.com/")
    };

    // 进程生命周期内复用连接，避免每轮同步重建 HttpClient。
    private static readonly HttpClient Http = CreateHttpClient();

    private static long _offsetTicks;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(4),
            // 时间接口响应很小，限制缓冲避免异常响应占用内存。
            MaxResponseContentBufferSize = 64 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Scaphe/" + (typeof(TimeService).Assembly.GetName().Version?.ToString(3) ?? "1.0"));
        return client;
    }

    public static DateTimeOffset Now =>
        DateTimeOffset.UtcNow
            .AddTicks(Interlocked.Read(ref _offsetTicks))
            .ToOffset(ChinaOffset);

    public static async Task<bool> SyncAsync()
    {
        try
        {
            TimeSpan? offset = await TryNtpAsync().ConfigureAwait(false)
                ?? await TryHttpAsync().ConfigureAwait(false);

            if (offset is { } value && Math.Abs(value.TotalDays) < 3650)
            {
                Interlocked.Exchange(ref _offsetTicks, value.Ticks);
                return true;
            }
        }
        catch
        {
            // 网络不可用时保留本机时钟，下一次同步继续尝试。
        }

        return false;
    }

    private static async Task<TimeSpan?> TryNtpAsync()
    {
        foreach (string server in NtpServers)
        {
            try
            {
                using var client = new UdpClient();
                client.Connect(server, 123);

                var request = new byte[48];
                request[0] = 0x1B;
                DateTimeOffset sent = DateTimeOffset.UtcNow;
                await client.SendAsync(request, request.Length)
                    .WaitAsync(TimeSpan.FromSeconds(1))
                    .ConfigureAwait(false);
                UdpReceiveResult result = await client.ReceiveAsync()
                    .WaitAsync(TimeSpan.FromSeconds(1.5))
                    .ConfigureAwait(false);
                DateTimeOffset received = DateTimeOffset.UtcNow;

                byte[] buffer = result.Buffer;
                if (buffer.Length < 48)
                {
                    continue;
                }

                // 只接受已同步的服务器应答：模式 4 为服务器，LI=3 与 stratum 0/16 表示时间不可信。
                byte leapIndicator = (byte)(buffer[0] >> 6);
                byte mode = (byte)(buffer[0] & 0x7);
                byte stratum = buffer[1];
                if (mode != 4 || leapIndicator == 3 || stratum is 0 or > 15)
                {
                    continue;
                }

                long seconds = ((long)buffer[40] << 24) | ((long)buffer[41] << 16) |
                               ((long)buffer[42] << 8) | buffer[43];
                long fraction = ((long)buffer[44] << 24) | ((long)buffer[45] << 16) |
                                ((long)buffer[46] << 8) | buffer[47];
                if (seconds == 0)
                {
                    continue;
                }

                long unixMilliseconds = (seconds - 2208988800L) * 1000L +
                                        (long)Math.Round(fraction * 1000.0 / 4294967296.0);
                DateTimeOffset serverTime = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
                DateTimeOffset midpoint = sent + (received - sent) / 2;
                return serverTime - midpoint;
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException or FormatException)
            {
            }
        }

        return null;
    }

    /// <summary>时间接口把毫秒时间戳同时存在字符串与数字两种形态，这里统一解析并拒绝非法值。</summary>
    private static bool TryGetUnixMilliseconds(JsonElement value, out long milliseconds)
    {
        milliseconds = 0;
        return value.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(
                value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out milliseconds),
            JsonValueKind.Number => value.TryGetInt64(out milliseconds),
            _ => false
        };
    }

    private static async Task<TimeSpan?> TryHttpAsync()
    {
        foreach (Uri uri in HttpSources)
        {
            try
            {
                var method = uri.Host.Contains("baidu", StringComparison.OrdinalIgnoreCase)
                    ? HttpMethod.Head
                    : HttpMethod.Get;
                using var request = new HttpRequestMessage(method, uri);
                DateTimeOffset sent = DateTimeOffset.UtcNow;
                using HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false);
                DateTimeOffset received = DateTimeOffset.UtcNow;

                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                DateTimeOffset? serverTime = null;
                if (uri.Host.Contains("taobao", StringComparison.OrdinalIgnoreCase))
                {
                    string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using JsonDocument json = JsonDocument.Parse(body);
                    JsonElement root = json.RootElement;
                    // 先确认结构类型再取值：对非对象调用 TryGetProperty 会抛异常并中断后续时间源。
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("data", out JsonElement data) &&
                        data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("t", out JsonElement t) &&
                        TryGetUnixMilliseconds(t, out long milliseconds))
                    {
                        serverTime = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                    }
                }

                serverTime ??= response.Headers.Date;
                if (serverTime is { } value)
                {
                    DateTimeOffset midpoint = sent + (received - sent) / 2;
                    return value - midpoint;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or ArgumentException)
            {
            }
        }

        return null;
    }
}
