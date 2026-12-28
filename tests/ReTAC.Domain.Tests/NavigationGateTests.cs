using ReTAC.Domain.Navigation;

namespace ReTAC.Domain.Tests;

/// <summary>
/// R-7・N-05: 利用者の移動と再表示の番号。最後に選んだフォルダへ必ず移り、画面は今のフォルダの今の中身を出す。
/// </summary>
public class NavigationGateTests
{
    private readonly NavigationGate _gate = new();

    [Fact]
    public void 移動の途中の再表示は移動を捨てない()
    {
        var move = _gate.BeginMove();

        Assert.Null(_gate.BeginReload());
        Assert.True(_gate.IsCurrent(move));
        Assert.False(_gate.End(move, opened: true));   // 移れたので、覚えた再表示は要らない
    }

    [Fact]
    public void 後に選んだ移動が勝つ()
    {
        var first = _gate.BeginMove();   // 存在を確かめてから開く移動も、始めた時点で番号を取る
        var second = _gate.BeginMove();

        Assert.False(_gate.IsCurrent(first));
        Assert.True(_gate.IsCurrent(second));
    }

    [Fact]
    public void 後の移動があれば前の失敗を知らせない()
    {
        var first = _gate.BeginMove();
        var second = _gate.BeginMove();
        Assert.Null(_gate.BeginReload());

        Assert.False(_gate.IsCurrent(first));          // 呼び出し側は知らせる前にこれを見る
        Assert.False(_gate.End(first, opened: false)); // 古い番号の終わりは何も変えない
        Assert.True(_gate.IsCurrent(second));
        Assert.Null(_gate.BeginReload());
    }

    [Fact]
    public void 移動が開けなければ覚えた再表示を1回だけ行う()
    {
        var move = _gate.BeginMove();
        _gate.BeginReload();
        _gate.BeginReload();

        Assert.True(_gate.End(move, opened: false));
        var reload = _gate.BeginReload();
        Assert.NotNull(reload);
        Assert.False(_gate.End(reload!.Value, opened: false));   // 再表示が失敗しても繰り返さない
        Assert.False(_gate.End(_gate.BeginMove(), opened: false));   // 頼まれていなければしない
    }

    [Fact]
    public void 始めていた再表示は移動が開けなければやり直す()
    {
        var reload = _gate.BeginReload()!.Value;
        var move = _gate.BeginMove();

        Assert.False(_gate.IsCurrent(reload));   // 結果は使わない
        Assert.True(_gate.End(move, opened: false));
    }

    [Fact]
    public void 同じフォルダの再表示では監視を付け直さない()
    {
        Assert.False(NavigationGate.NeedsNewWatcher(@"C:\a", @"C:\A\"));
        Assert.True(NavigationGate.NeedsNewWatcher(@"C:\a", @"C:\b"));
        Assert.True(NavigationGate.NeedsNewWatcher(null, @"C:\a"));   // 監視が無い（止めた・壊れた・作れなかった）
    }

    [Fact]
    public void 移動が開けたら覚えた再表示は捨てる()
    {
        var move = _gate.BeginMove();
        _gate.BeginReload();
        Assert.False(_gate.End(move, opened: true));
        Assert.False(_gate.End(_gate.BeginMove(), opened: false));
    }
}
