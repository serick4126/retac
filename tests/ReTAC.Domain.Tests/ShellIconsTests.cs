using ReTAC.Shell;

namespace ReTAC.Domain.Tests;

/// <summary>
/// アイコンキャッシュの上限処理（R-12）。パスでキャッシュする種別（.dll / .exe など）で
/// 上限を超えたとき、返した Bitmap が生きていることを確かめる。
/// </summary>
public class ShellIconsTests
{
    /// <summary>
    /// 上限を超えても、返したアイコンは破棄されていない。
    ///
    /// 以前は「キャッシュに入れてから上限判定」だったため、今追加したキーも
    /// DropPathKeyed の対象になり、返す Bitmap ごと Dispose していた。
    /// 呼び出し側が描くと GDI+ が "Parameter is not valid." を投げ、
    /// System32 を横スクロールするとファイルリストが消えた。
    ///
    /// SHGFI_USEFILEATTRIBUTES で解決するのでパスは実在しなくてよい。
    /// </summary>
    [Fact]
    public void 上限を超えても返したアイコンは生きている()
    {
        using var icons = new ShellIcons(16);

        // 上限（512）を確実に超える件数を、すべて別々のパスキーで要求する
        for (var i = 0; i < 600; i++)
        {
            var bitmap = icons.ForFile($@"C:\__retac_test__\icon-{i}.dll");
            if (bitmap is null) continue;   // シェルがアイコンを返さない環境では確かめようがない

            // 破棄済みなら Width を読むだけで ArgumentException になる
            Assert.Equal(16, bitmap.Width);
        }
    }

    /// <summary>拡張子で共有できるものは上限を超えても捨てられない（同じ実体が返る）。</summary>
    [Fact]
    public void 拡張子キーのアイコンは上限を超えても捨てられない()
    {
        using var icons = new ShellIcons(16);

        var first = icons.ForFile(@"C:\__retac_test__\a.txt");
        for (var i = 0; i < 600; i++) icons.ForFile($@"C:\__retac_test__\icon-{i}.dll");
        var again = icons.ForFile(@"C:\__retac_test__\b.txt");

        Assert.Same(first, again);
    }

    /// <summary>
    /// 外部ツールのパスは名前だけ（notepad.exe）でもよい。起動と同じく PATH から探さないと、
    /// ブックマークバーのボタンにアイコンが出ない（「アイコンだけ」なら名前の表示に落ちる）。
    /// </summary>
    [Fact]
    public void 名前だけの実行ファイルもPATHから探してアイコンを返す()
    {
        using var icons = new ShellIcons(16);
        Assert.NotNull(icons.ForPath("notepad.exe"));
    }

    /// <summary>
    /// N-05: 描画から使うときは、パスで決まるアイコンをその場で取らない（ネットワークやクラウドのフォルダで画面が止まる）。
    /// まず拡張子の共通のアイコンを返し、背景で取ったものは指定の文脈へ届けてから使う。
    /// </summary>
    [Fact]
    public void 描画用ではパスで決まるアイコンを背景で取り指定の文脈へ届ける()
    {
        var ui = new QueueContext();
        using var icons = new ShellIcons(16) { PathIconsOn = ui };
        var arrived = 0;
        icons.PathIconArrived += () => arrived++;
        var path = Path.Combine(Environment.SystemDirectory, "notepad.exe");

        // 絵そのものは比べない（シェルがアイコンを返さない環境がある）。取り方の順序だけを確かめる
        icons.ForFile(path);
        icons.ForFile(path);   // 届く前に何度描いても、取りに行くのは 1 回
        Assert.Equal(0, arrived);

        Assert.True(ui.Posted.TryTake(out var deliver, TimeSpan.FromSeconds(30)), "背景で取った結果が届かない");
        deliver();   // UI スレッドの代わりに、ここで受け取る
        Assert.Equal(1, arrived);

        icons.ForFile(path);   // 届いた後はキャッシュから返し、取り直さない
        Assert.False(ui.Posted.TryTake(out _, TimeSpan.FromMilliseconds(500)));
    }

    /// <summary>Post を溜めるだけの文脈（UI スレッドの代わり）。</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        public System.Collections.Concurrent.BlockingCollection<Action> Posted { get; } = new();
        public override void Post(SendOrPostCallback d, object? state) => Posted.Add(() => d(state));
    }

    [Theory]
    [InlineData(48)]
    [InlineData(96)]
    [InlineData(256)]
    public void 大きなアイコンは指定の大きさで返る(int size)
    {
        using var icons = new ShellIcons(size);
        var bitmap = icons.ForFile(@"C:\x\a.txt");
        Assert.NotNull(bitmap);
        Assert.Equal((size, size), (bitmap!.Width, bitmap.Height));
        Assert.NotNull(icons.ForFolder());
    }
}
