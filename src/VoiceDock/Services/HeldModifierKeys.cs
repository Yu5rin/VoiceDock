namespace VoiceDock.Services;

/// <summary>送るキーの 1 動作（押す・離す）。</summary>
public readonly record struct KeyEvent(ushort Vk, bool KeyUp);

/// <summary>
/// 文字を送る間だけ修飾キーを「離した」ことにし、必要なら押し直す判断と、そのとき送るキーの並び。
/// Windows の API を直接呼ばないので、単体でテストできる（状態の読み取りと送信は呼び出し側が渡す）。
/// </summary>
/// <param name="isDown">そのキーが押されているか</param>
/// <param name="send">キーを送る。戻り値は実際に送れた数</param>
public sealed class HeldModifierKeys(Func<ushort, bool> isDown, Func<IReadOnlyList<KeyEvent>, int> send)
{
    public const ushort LShift = 0xA0, RShift = 0xA1, LCtrl = 0xA2, RCtrl = 0xA3, LAlt = 0xA4, RAlt = 0xA5,
        LWin = 0x5B, RWin = 0x5C;

    /// <summary>
    /// 左右を区別して並べる。区別しない VK_CONTROL などで送ると左のキーとして扱われ、
    /// 右を押していたときに、右を離しても左が押されたまま残る。
    /// </summary>
    private static readonly ushort[] Modifiers = { LCtrl, RCtrl, LShift, RShift, LAlt, RAlt, LWin, RWin };

    /// <summary>押し直したまま、まだ「離した」を送っていないキー。</summary>
    private readonly List<ushort> _repressed = new();

    /// <summary>
    /// KEYEVENTF_EXTENDEDKEY を付けないと左のキーとして扱われるキーか。
    /// 右 Shift も、印が無いと左として扱われるとされている（AutoHotkey も付けて送っている）。
    /// </summary>
    public static bool NeedsExtendedFlag(ushort vk) => vk is RCtrl or RAlt or RShift;

    /// <summary>
    /// 送り終えた後に修飾キーを押し直してよいか。
    /// 押し直すと「離した」を後で必ず送る必要があるので、録音キーが離れるのを見張っている
    /// 押しっぱなし方式で、その録音キーがまだ押されているときだけにする。
    /// </summary>
    public static bool ShouldRepress(bool pushToTalk, bool recordKeyDown) => pushToTalk && recordKeyDown;

    /// <summary>押されている修飾キーを、押されている側だけ「離した」ことにする。</summary>
    /// <returns>離したことにしたキー（<see cref="Restore"/> に渡す）。</returns>
    public IReadOnlyList<ushort> Release()
    {
        var held = Modifiers.Where(isDown).ToList();
        if (held.Count == 0) return held;
        int sent = send(held.Select(vk => new KeyEvent(vk, KeyUp: true)).ToList());
        // 実際に離せた分だけ忘れる。離せなかったキーは、後でもう一度「離した」を送る
        foreach (var vk in held.Take(sent)) _repressed.Remove(vk);
        return held;
    }

    /// <summary><see cref="Release"/> で離したことにしたキーを、<paramref name="repress"/> のときだけ押し直す。</summary>
    public void Restore(IReadOnlyList<ushort> released, bool repress)
    {
        if (!repress || released.Count == 0) return;
        // 送る前に覚える。途中までしか送れなくても、後で「離した」を送れるように
        _repressed.AddRange(released.Except(_repressed).ToList());
        send(released.Select(vk => new KeyEvent(vk, KeyUp: false)).ToList());
    }

    /// <summary>押し直したキーの「離した」を送る。押し直していなければ何もしない。</summary>
    /// <returns>残りが無くなれば true。送れなかったら覚えたまま false（もう一度呼べば送り直す）。</returns>
    public bool ReleaseRepressed()
    {
        if (_repressed.Count == 0) return true;
        int sent = send(_repressed.Select(vk => new KeyEvent(vk, KeyUp: true)).ToList());
        _repressed.RemoveRange(0, Math.Clamp(sent, 0, _repressed.Count));
        return _repressed.Count == 0;
    }

    /// <summary>
    /// 途中までしか送れなかったときに、押したまま残ったキーの「離した」を、押したのと逆の順で返す。
    /// </summary>
    /// <param name="events">送ろうとした並び</param>
    /// <param name="sent">先頭から実際に送れた数</param>
    public static IReadOnlyList<KeyEvent> KeysLeftDown(IReadOnlyList<KeyEvent> events, int sent)
    {
        var down = new List<ushort>();
        foreach (var e in events.Take(sent))
        {
            if (e.KeyUp) down.Remove(e.Vk);
            else down.Add(e.Vk);
        }
        down.Reverse();
        return down.Select(vk => new KeyEvent(vk, KeyUp: true)).ToList();
    }
}
