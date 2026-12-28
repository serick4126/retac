namespace ReTAC.Domain.Navigation;

/// <summary>
/// R-7・N-05: フォルダを移る要求の番号。利用者の移動は選んだ時点で番号を進め、後の番号だけが画面を変える。
/// 利用者の移動が終わっていない間の再表示は、始めずに覚える（始めると番号が進み、移動が捨てられる）。
/// </summary>
public sealed class NavigationGate
{
    private int _current;
    private bool _moving, _reloading, _requested;

    /// <summary>利用者の移動を始める。存在を確かめてから開く移動も、確かめる前に呼ぶ。</summary>
    public int BeginMove()
    {
        // 始めていた再表示の結果は使わないので、移動が開けなかったときのために覚え直す
        if (_reloading) _requested = true;
        (_reloading, _moving) = (false, true);
        return ++_current;
    }

    /// <summary>再表示を始める。利用者の移動が終わっていなければ、頼まれたことだけを覚えて null。</summary>
    public int? BeginReload()
    {
        if (_moving)
        {
            _requested = true;
            return null;
        }
        _reloading = true;
        return ++_current;
    }

    public bool IsCurrent(int ticket) => ticket == _current;

    /// <summary>
    /// R-23・R-67: 監視を付け直すか。同じフォルダの再表示で付け直すと、付くまでの間の変化を拾わず、
    /// 付いた後の読み直しがまた付け直して止まらない。<paramref name="watchedFolder"/> は監視が無ければ null。
    /// </summary>
    public static bool NeedsNewWatcher(string? watchedFolder, string folder) =>
        watchedFolder is null || !string.Equals(Path.TrimEndingDirectorySeparator(watchedFolder),
            Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase);

    /// <summary>番号の処理が終わった。古い番号なら何もしない。</summary>
    /// <returns>覚えた再表示を 1 回行う（移動が開けずに終わり、待っている間に頼まれていた）</returns>
    public bool End(int ticket, bool opened)
    {
        if (ticket != _current) return false;
        var again = _moving && !opened && _requested;
        (_moving, _reloading, _requested) = (false, false, false);
        return again;
    }
}
