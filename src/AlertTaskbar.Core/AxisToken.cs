using System.Text;
using System.Text.Json;

namespace AlertTaskbar.Core;

/// <summary>AXIS のアクセストークン (JWT)。署名は確かめず、有効期限だけを読む。</summary>
public static class AxisToken
{
    /// <summary>更新できるのは、期限まで7日を切ってから。それより前に更新を頼むことは、AXIS の利用条件で禁じられている。</summary>
    public static readonly TimeSpan RefreshWindow = TimeSpan.FromDays(7);

    /// <summary>貼り付けたときに混ざる空白や「Bearer」を取り除く。トークンの形でなければ空。</summary>
    public static string Clean(string text)
    {
        var token = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not ('"' or '\''))) switch
        {
            var t when t.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase) => t[6..],
            var t => t,
        };
        return token.Split('.') is { Length: 3 } parts && parts.All(p => p.Length > 0) && ReadPayload(token) is not null ? token : "";
    }

    /// <summary>有効期限。読み取れなければ null。</summary>
    public static DateTimeOffset? ExpiresAt(string token) =>
        ReadPayload(token) is { } payload && MessageParser.Number(payload, "exp") is { } seconds and > 0 and < 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds((long)seconds)
            : null;

    /// <summary>
    /// 緊急地震速報のチャンネル (eew) が選ばれているとみられるか。中身の形は公開されていないので、名前が出てくるかだけを見る。
    /// false でも、選ばれていないとは言い切れない。
    /// </summary>
    public static bool MentionsEew(string token) => ReadPayload(token)?.GetRawText().Contains("eew", StringComparison.OrdinalIgnoreCase) == true;

    private static JsonElement? ReadPayload(string token)
    {
        if (token.Split('.') is not [_, var body, _]) return null;
        try
        {
            var base64 = body.Replace('-', '+').Replace('_', '/');
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='))));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}
