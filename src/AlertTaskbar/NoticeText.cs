using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>ポップアップに出す、津波や臨時情報のお知らせ。</summary>
/// <param name="Key">お知らせの種類。同じ種類の続報で内容を差し替えるために使う。</param>
/// <param name="Body">地図の代わりに出す長い文章。</param>
internal sealed record PopupNotice(string Key, string Title, string Note, Color Back, StripBadge? Badge,
    string Caption, string Headline, string Emphasis, string Advice, string Detail, MapScene? Map, string Body, bool IsDrill, TimeSpan DisplayTime)
{
    /// <summary>近くの海岸に津波の発表が出ている。揺れが過ぎた後の緊急地震速報より優先して見せる。</summary>
    public bool IsUrgent { get; init; }
}

/// <summary>津波と臨時情報の内容を、帯とポップアップで同じ言い回しにするための文章と色。</summary>
internal static class NoticeText
{
    public const string TsunamiKey = "tsunami", SpecialKey = "special";

    private static readonly TimeSpan AlertTime = TimeSpan.FromMinutes(10), LiftedTime = TimeSpan.FromSeconds(40);

    public static string Name(TsunamiGrade grade) => grade switch
    {
        TsunamiGrade.MajorWarning => "大津波警報",
        TsunamiGrade.Warning => "津波警報",
        TsunamiGrade.Watch => "津波注意報",
        TsunamiGrade.Forecast => "津波予報",
        _ => "",
    };

    /// <summary>地図の海岸線とバッジの色 (気象庁の配色に準じる)。</summary>
    public static (Color Back, Color Fore) MapColor(TsunamiGrade grade) => grade switch
    {
        TsunamiGrade.MajorWarning => (Color.FromArgb(0xC8, 0x00, 0xFF), Color.White),
        TsunamiGrade.Warning => (Color.FromArgb(0xFF, 0x28, 0x00), Color.White),
        _ => (Color.FromArgb(0xFA, 0xF5, 0x00), Color.Black),
    };

    /// <summary>白い文字を載せる背景の色。</summary>
    public static Color HeaderColor(TsunamiGrade grade) => grade switch
    {
        TsunamiGrade.MajorWarning => Color.FromArgb(0x86, 0x00, 0xAB),
        TsunamiGrade.Warning => Color.FromArgb(0xC4, 0x22, 0x00),
        _ => Color.FromArgb(0x80, 0x68, 0x00),
    };

    public static StripBadge Badge(TsunamiGrade grade)
    {
        var (back, fore) = MapColor(grade);
        return new StripBadge("津波", back, fore);
    }

    private static readonly StripBadge SpecialBadge = new("注意", Color.FromArgb(0xFF, 0xB3, 0x00), Color.Black);
    public static readonly Color SpecialColor = Color.FromArgb(0x8A, 0x4B, 0x00);
    private static readonly Color QuietColor = Color.FromArgb(0x4A, 0x4F, 0x57);

    /// <summary>第1波の到達予想。予想時刻を過ぎても津波は続くので、過ぎたことが分かるようにする。</summary>
    private static (string Caption, string Value)? Arrival(TsunamiArea area) =>
        area.IsImmediate ? ("津波の到達", "すぐ")
        : area.HasArrived ? ("津波の到達", "到達")
        : area.ArrivalTime is { } time ? (IsPast(time) ? "予想時刻を過ぎた" : "第1波の予想", Time(time))
        : null;

    private static bool IsPast(DateTimeOffset time) => time < DateTimeOffset.UtcNow;

    /// <summary>今日でなければ日付も付けた時刻。</summary>
    private static string Time(DateTimeOffset time)
    {
        var local = time.ToOffset(TimeSpan.FromHours(9));
        return local.ToString(local.Date == DateTimeOffset.UtcNow.ToOffset(local.Offset).Date ? "HH:mm" : "M/d HH:mm");
    }

    // ---- 帯 ----

    /// <summary>近くの海岸に注意報以上が出ているときの表示。</summary>
    /// <param name="isStale">受信が途切れていて、最新の内容か分からない。</param>
    public static StripContent Strip(TsunamiStatus tsunami, TsunamiArea local, Municipality home, bool hasMap, bool isStale)
    {
        var arrival = Arrival(local);
        var height = local.Height.Length > 0 ? $" 予想{local.Height}" : "";
        var line2 = isStale ? "受信が途切れています。テレビなどで確認を"
            : !hasMap && arrival is { } a ? $"{a.Caption}{(a.Value.Contains(':') ? " " : ": ")}{a.Value} {local.Name}"
            : local.Name + height;
        return new StripContent(Intensity.Unknown,
            $"{Drill(tsunami.IsDrill)}{Name(local.Grade)} {(local.Grade >= TsunamiGrade.Warning ? "すぐ高台へ避難" : "海から離れて")}", line2,
            HeaderColor(local.Grade), Side: arrival, Map: Map(tsunami, home), Badge: Badge(local.Grade));
    }

    public static StripContent Strip(SpecialReport special, MapScene map) =>
        new(Intensity.Unknown, special.FullTitle, $"{Time(special.IssuedAt)} 発表　クリックで一覧", IsWarning: true, Map: map, Badge: SpecialBadge);

    public static StripContent Strip(FeltReport felt, Municipality home, MapScene map)
    {
        var isNear = felt.Prefs.Any(p => home.Pref.StartsWith(p, StringComparison.Ordinal));
        return new StripContent(Intensity.Unknown, isNear ? "現在地の周辺で揺れの報告" : "揺れの報告が増えています",
            $"{string.Join("・", felt.Prefs.Take(3))}{(felt.Prefs.Count > 3 ? "など" : "")} {felt.Count}件（利用者の報告）",
            IsWarning: isNear, Map: map, Badge: new StripBadge("揺れ", QuietColor, Color.White));
    }

    // ---- 一覧の上の見出し ----

    public static string Banner(TsunamiStatus tsunami)
    {
        var area = tsunami.IsLocalInEffect ? tsunami.Local! : tsunami.Report.InEffect[0];
        var others = tsunami.Report.InEffect.Count - 1;
        return $"{Drill(tsunami.IsDrill)}{Name(area.Grade)} 発表中　{area.Name}{(others > 0 ? $" ほか{others}区域" : "")}";
    }

    public static string Banner(SpecialReport special) => $"{special.FullTitle}　{Time(special.IssuedAt)} 発表";

    // ---- ポップアップ ----

    public static PopupNotice Popup(TsunamiStatus tsunami, TsunamiChange? change, Municipality? home)
    {
        var report = tsunami.Report;
        var note = $"{Time(report.IssuedAt)} 発表";
        if (change == TsunamiChange.Lifted)
            // ほかの地域の発表が続いていても、続報で「解除」の内容が差し替わらないよう、別の種類にする
            return new PopupNotice(TsunamiKey + "-lifted", "津波警報・注意報の解除", note, QuietColor, null, "",
                report.InEffect.Count > 0 ? "近くの海岸への発表は解除されました" : "発表はすべて解除されました", "", "海面の変動がしばらく続くことがあります", "",
                Map(tsunami, home), "", tsunami.IsDrill, LiftedTime);

        var local = tsunami.IsLocalInEffect ? tsunami.Local : null;
        var area = local ?? report.InEffect[0];
        var others = report.InEffect.Count - 1;
        var arrival = Arrival(area);
        return new PopupNotice(TsunamiKey, Drill(tsunami.IsDrill) + Name(area.Grade), note, HeaderColor(area.Grade), Badge(area.Grade),
            (local is not null ? "近くの海岸: " : "") + area.Name,
            area.Height.Length > 0 ? $"予想される高さ {area.Height}" : "予想される高さは不明",
            arrival switch
            {
                { Value: "すぐ" } => "ただちに津波が来るおそれ",
                { Value: "到達" } => "津波が到達したとみられます",
                { } a when IsPast(area.ArrivalTime!.Value) => $"第1波の予想時刻（{a.Value}）を過ぎました",
                { } a => $"第1波の到達予想 {a.Value}",
                null => "到達予想時刻は不明",
            },
            local is null ? "登録した現在地の近くの海岸には発表されていません"
                : area.Grade >= TsunamiGrade.Warning ? "ただちに高台や避難ビルなど、安全な場所へ避難" : "海の中や海岸にいる人は、ただちに海岸から離れて",
            others > 0 ? $"ほかに{others}区域に発表中（{string.Join("、", report.InEffect.Where(a => a != area).Take(2).Select(a => a.Name))}{(others > 2 ? " など" : "")}）" : "",
            Map(tsunami, home), "", tsunami.IsDrill, AlertTime) { IsUrgent = local is not null };
    }

    public static PopupNotice Popup(SpecialReport special) => new(SpecialKey, special.Title, $"{Time(special.IssuedAt)} 発表",
        SpecialColor, null, "", special.Label, "",
        special.Kind == SpecialKind.SubsequentEarthquake
            ? "北海道から千葉県の太平洋側では、地震と津波への備えを確認してください"
            : "政府や自治体の呼びかけに従い、地震への備えを確認してください",
        "", null, Excerpt(special.Text), IsDrill: false, AlertTime);

    /// <summary>千字を超える発表文から、何が起きたか・どうすればよいかの段落を選ぶ。言い回しが変わっていて選べなければ、最初から出す。</summary>
    private static string Excerpt(string text)
    {
        var paragraphs = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        string[] keywords = ["相対的に高ま", "備え", "必ず発生する"];
        var chosen = paragraphs.Where((p, i) => i == 0 || keywords.Any(p.Contains)).ToArray();
        return chosen.Length > 1 && chosen.Length < paragraphs.Length
            ? "【気象庁の発表文から抜粋】\n" + string.Join("\n", chosen)
            : string.Join("\n", paragraphs);
    }

    private static string Drill(bool isDrill) => isDrill ? "【訓練】" : "";

    private static MapScene Map(TsunamiStatus tsunami, Municipality? home) =>
        new(MapScene.NoAreas, null, home, Tsunami: tsunami.Report, LocalCoast: tsunami.IsLocalInEffect ? tsunami.Local!.Name : null);
}
