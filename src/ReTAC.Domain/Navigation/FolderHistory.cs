namespace ReTAC.Domain.Navigation;

/// <summary>
/// フォルダ履歴（0x82FD）と前後フォルダ（0x832D / 0x832E）。
/// N-02: 移動の履歴とコピー先の履歴は共通のひとつ。宛先入力欄もこの履歴を引く。
/// </summary>
public sealed class FolderHistory
{
    /// <summary>過去 16 回分。</summary>
    public const int Capacity = 16;

    private readonly List<string> _recent = [];
    private readonly List<string> _back = [];      // 手前ほど近い
    private readonly List<string> _forward = [];
    private int _pending;   // 移動がまだ済んでいない F8（負）・F9（正）の分

    /// <summary>新しい順。ポップアップ（N-06）と宛先入力欄の ↑ が引く。</summary>
    public IReadOnlyList<string> Recent => _recent;

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    /// <summary>
    /// 移動が起きた。<paramref name="from"/> は移動前のカレントフォルダ（起動直後は null）。
    ///
    /// 積むのは<b>出ていったフォルダ</b>であって、着いたフォルダではない（卓駆と同じ）。
    /// 着いた先を積むと一覧の先頭が常に今いるフォルダになり、「さっきまでどこにいたか」が読めない。
    /// 今いるフォルダも、以前そこを出ていれば一覧に残る（卓駆もそう見えている）。
    /// </summary>
    public void Visit(string? from, string to)
    {
        Abandon();
        if (from is null) return;   // 起動直後。まだどこからも出ていない
        Remember(from);
        if (PathEquals(from, to)) return;
        _back.Insert(0, from);
        // 分岐したので進む先は捨てる（ブラウザと同じ作法）
        _forward.Clear();
    }

    /// <summary>移動を伴わない登録。コピー・移動の宛先を確定したときに使う（N-02）。</summary>
    public void Remember(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _recent.RemoveAll(p => PathEquals(p, path));
        _recent.Insert(0, path);
        if (_recent.Count > Capacity) _recent.RemoveRange(Capacity, _recent.Count - Capacity);
    }

    /// <summary>
    /// 卓駆の「履歴のクリア」。一覧を空にする。
    /// 前後フォルダ（F8 / F9）は別の機能なので触らない。
    /// </summary>
    public void Clear() => _recent.Clear();

    /// <summary>存在しなくなったフォルダを履歴から外す。</summary>
    public void Forget(string path) => _recent.RemoveAll(p => PathEquals(p, path));

    /// <summary>
    /// F8（<paramref name="delta"/> = -1）・F9（+1）。行き先を返し、進められなければ null（それまでの分は残す）。
    /// 並びはここでは動かさない。移動の前に動かすと、失敗したときに戻り先が消える。
    /// 済む前にもう一度押した分は足し合わせる。
    /// </summary>
    public string? Step(int delta, string current)
    {
        var offset = _pending + delta;
        if (offset < -_back.Count || offset > _forward.Count) return null;
        _pending = offset;
        return offset < 0 ? _back[-offset - 1] : offset > 0 ? _forward[offset - 1] : current;
    }

    /// <summary>F8・F9 の移動が済んだ。<paramref name="from"/> は出てきたフォルダ。</summary>
    public void Arrive(string from)
    {
        for (; _pending < 0; _pending++) from = Shift(_back, _forward, from);
        for (; _pending > 0; _pending--) from = Shift(_forward, _back, from);
    }

    /// <summary>失敗・時間切れ・別の移動。並びは変えない。</summary>
    public void Abandon() => _pending = 0;

    /// <summary>行き先のフォルダが無かった。残すと、何度押しても同じ無いフォルダで止まるので、一覧と並びから外す。</summary>
    public void ForgetTarget()
    {
        if (_pending == 0) return;
        var line = _pending < 0 ? _back : _forward;
        var index = Math.Abs(_pending) - 1;
        Forget(line[index]);
        line.RemoveAt(index);
        _pending = 0;
    }

    /// <summary>並びを 1 つたどる。出てきたフォルダを反対側へ積み、着いたフォルダを返す。</summary>
    private static string Shift(List<string> toward, List<string> away, string from)
    {
        away.Insert(0, from);
        var next = toward[0];
        toward.RemoveAt(0);
        return next;
    }

    private static bool PathEquals(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
