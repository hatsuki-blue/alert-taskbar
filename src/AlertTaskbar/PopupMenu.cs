namespace AlertTaskbar;

/// <summary>
/// Windows 標準のポップアップメニュー。フォーカスを受け取らない帯から開いても、
/// 外側のクリックで確実に閉じるように、WinForms の ContextMenuStrip ではなくこちらを使う。
/// </summary>
internal static class PopupMenu
{
    public readonly record struct Item(string? Text, Action? Action = null, bool Checked = false)
    {
        public static readonly Item Separator = new(null);
    }

    /// <param name="bottom">メニューの下端を合わせる位置。</param>
    public static void Show(nint owner, Point bottom, IReadOnlyList<Item> items)
    {
        var menu = NativeMethods.CreatePopupMenu();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Text is { } text) NativeMethods.AppendMenu(menu, items[i].Checked ? NativeMethods.MF_CHECKED : NativeMethods.MF_STRING, i + 1, text);
                else NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, 0, null);
            }
            // 前面にしておかないと、メニューの外をクリックしても閉じない (TrackPopupMenu の仕様)
            NativeMethods.SetForegroundWindow(owner);
            var chosen = NativeMethods.TrackPopupMenuEx(menu,
                NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY | NativeMethods.TPM_BOTTOMALIGN | NativeMethods.TPM_RIGHTBUTTON,
                bottom.X, bottom.Y, owner, 0);
            if (chosen > 0) items[chosen - 1].Action?.Invoke();
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }
}
