using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace AlertTaskbar.Core;

public enum AxisTokenProblem { Expired, Rejected }

/// <summary>
/// AXIS (https://axis.prioris.jp/)。利用者が自分で登録してトークンを取得したときだけ使う、緊急地震速報の追加の経路。
/// 短い間隔でつなぎ直すとアカウントを止められるので、ほかの配信元よりゆっくりつなぎ直す。
/// </summary>
public sealed class AxisClient(Uri apiBaseUri, string token, TimeProvider time) : SocketFeedClient(FeedSource.Axis, socketUri: null)
{
    public static readonly Uri DefaultApiBaseUri = new("https://axis.prioris.jp/api/");

    private static readonly TimeSpan MinConnectInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// トークンが使えなかったとき、もう一度試すまでの時間。配信元の一時的な不調で断られることもあるので、あきらめずに、間を長く空けて試す。
    /// </summary>
    public IReadOnlyList<TimeSpan> RejectedRetryDelays { get; init; } = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(6)];

    private string _token = token;
    private readonly ServerClock _clock = new(time);
    /// <summary>最後に接続を始めた時点。まだなら 0。複数のスレッドから使う。</summary>
    private long _connectedAt;

    /// <summary>トークンが新しくなったとき。次からはこれを使う。</summary>
    public event Action<string>? TokenRefreshed;
    /// <summary>トークンが使えないとき。利用者が新しいトークンを登録するまで、ほとんど受信できない。</summary>
    public event Action<AxisTokenProblem>? TokenFailed;

    /// <summary>更新を頼んでよいか。1日1回までに抑えるために使う。</summary>
    public Func<bool> MayRefreshToken { get; init; } = () => true;

    // 1つのトークンで同時につなげるのは2本まで。2台で使う人が上限を超えないよう、1台では必ず1本だけにする
    protected override bool AllowsOverlap => false;
    protected override TimeSpan MaxRetryDelay => TimeSpan.FromMinutes(5);
    protected override TimeSpan FirstRetryDelay => TimeSpan.FromSeconds(3);
    protected override (TimeSpan, TimeSpan) KeepAlive => (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15));

    private DateTimeOffset ServerNow => _clock.Now ?? time.GetUtcNow();

    public override async Task RunAsync(CancellationToken token)
    {
        var wasConnected = false;
        StateChanged += state => wasConnected |= state == FeedState.Connected;
        var failures = 0;
        while (true)
        {
            try
            {
                await base.RunAsync(token);
            }
            catch (AxisTokenException e)
            {
                Trace.WriteLine($"{Source}: {e.Problem}");
                OnState(FeedState.Disconnected);
                if (wasConnected) failures = 0;
                // さっきまで使えていたトークンが断られたときは、一時的な不調かもしれないので、もう一度断られてから知らせる
                if (!wasConnected || e.Problem == AxisTokenProblem.Expired) TokenFailed?.Invoke(e.Problem);
                wasConnected = false;
            }
            await Task.Delay(RejectedRetryDelays[Math.Min(failures++, RejectedRetryDelays.Count - 1)], token);
        }
    }

    protected override bool IsFatal(Exception e) => e is AxisTokenException;

    // ネットワークが変わっても、すぐには何度もつなぎ直さない
    public override void Refresh()
    {
        if (Volatile.Read(ref _connectedAt) is not 0 and var at && time.GetElapsedTime(at) < MinConnectInterval) return;
        base.Refresh();
    }

    protected override async Task<Uri> PrepareAsync(ClientWebSocketOptions options, CancellationToken token)
    {
        Volatile.Write(ref _connectedAt, time.GetTimestamp());
        await RefreshTokenIfNeededAsync(token);
        using var response = await SendAsync("server/list/", token);
        response.EnsureSuccessStatusCode();
        _clock.Set(ServerTime(response), isExact: false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var server = MessageParser.Items(document.RootElement, "servers").Select(s => s.ValueKind == JsonValueKind.String ? s.GetString() : null)
            .FirstOrDefault(s => Uri.TryCreate(s, UriKind.Absolute, out var uri) && (uri.Scheme == "wss" || uri.IsLoopback))
            ?? throw new InvalidDataException("接続先がありませんでした");
        options.SetRequestHeader("Authorization", "Bearer " + _token);
        return new Uri(server.TrimEnd('/') + "/socket");
    }

    /// <summary>期限が近ければ、翌月末まで使えるトークンに取り替える。</summary>
    private async Task RefreshTokenIfNeededAsync(CancellationToken token)
    {
        if (AxisToken.ExpiresAt(_token) is not { } expiresAt) return;
        var left = expiresAt - time.GetUtcNow();
        if (left <= TimeSpan.Zero) throw new AxisTokenException(AxisTokenProblem.Expired);
        if (left >= AxisToken.RefreshWindow || !MayRefreshToken()) return;
        try
        {
            using var response = await SendAsync("token/refresh/", token);
            if (!response.IsSuccessStatusCode) return;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var renewed = AxisToken.Clean(MessageParser.Text(document.RootElement, "token"));
            if (renewed.Length == 0 || renewed == _token) return;
            _token = renewed;
            TokenRefreshed?.Invoke(renewed);
        }
        catch (Exception e) when (!token.IsCancellationRequested && IsFetchFailure(e))
        {
            // 今のトークンが使える間は、そのまま続ける
            Trace.WriteLine($"{Source}: トークンを更新できませんでした: {e.Message}");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiBaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var response = await Http.SendAsync(request, token);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)) return response;
        response.Dispose();
        throw new AxisTokenException(response.StatusCode == HttpStatusCode.PaymentRequired ? AxisTokenProblem.Expired : AxisTokenProblem.Rejected);
    }

    protected override IReadOnlyList<FeedMessage> Parse(string text)
    {
        // 接続の確認 (hello) や生存確認 (hb) は JSON ではない
        if (text.StartsWith("error", StringComparison.OrdinalIgnoreCase)) throw new IOException(text);
        if (!text.StartsWith('{')) return [];

        using var document = JsonDocument.Parse(text);
        var message = MessageParser.Child(document.RootElement, "message");
        return MessageParser.Text(document.RootElement, "channel") switch
        {
            "eew" => AxisParser.ParseEew(message, ServerNow) is { } eew && ServerNow - eew.IssuedAt <= QuakeMonitor.EewFreshness ? [eew] : [],
            "jmx-seismology" => [new QuakeHint()],
            _ => [],
        };
    }

    protected override Task FetchHistoryAsync(CancellationToken token) => Task.CompletedTask;

    private sealed class AxisTokenException(AxisTokenProblem problem) : Exception(problem.ToString())
    {
        public AxisTokenProblem Problem => problem;
    }
}
