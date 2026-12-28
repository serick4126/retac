using System.IO;
using ReTAC.App;

namespace ReTAC.Domain.Tests;

/// <summary>
/// R-55-3 / V-07: 設定の書き込みの一時的な失敗（直前に書いたファイルをウイルス対策などが開いている間の「アクセス拒否」）は、
/// 少し待ってやり直す。続けて保存したとき（Ctrl+ホイールでの表示モードの切り替えなど）に、書き込める実行ディレクトリを
/// 「書き込めない」と見なして保存先を移さない。
/// </summary>
public class AppSettingsWriteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "retac-write-" + Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(_dir, "retac.settings.json");

    public AppSettingsWriteTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Fallback => Path.Combine(_dir, "fallback", "retac.settings.json");

    /// <summary>横には書けない（書く先の排他が取れない）状態を作るための差し替え。</summary>
    private sealed class FakeLocks(params string[] refused) : IInstanceLocks
    {
        public bool TryHold(string settingsPath) => !refused.Contains(settingsPath);
    }

    private void Save(AppSettings settings, params string[] refused)
    {
        string? actual = null;
        settings.Save(Target, Fallback, new FakeLocks(refused), ref actual);
    }

    private AppSettings Load(string? preferred = null) => AppSettings.Load(Target, Fallback, preferred).Settings;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 保存先が替わっても_最後に保存した設定を読む(bool startOnFallback)
    {
        // R-55-3: 横 → 逃がし先 → 横。どこから起動しても、最後に保存したほうが残る
        var first = new AppSettings { LastFolder = "1" };
        Save(first);
        var second = Load();
        second.LastFolder = "2";
        Save(second, Target);
        Assert.Equal("2", Load(startOnFallback ? Fallback : null).LastFolder);
        var third = Load();
        third.LastFolder = "3";
        Save(third);
        Assert.Equal("3", Load(startOnFallback ? Fallback : null).LastFolder);
    }

    [Fact]
    public void 別の配置が書いた逃がし先は読まない()
    {
        Save(new AppSettings { LastFolder = "mine" });
        var other = new AppSettings { LastFolder = "other", SaveNumber = 100 };
        var otherPrimary = Path.Combine(_dir, "other", "retac.settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(otherPrimary)!);
        string? actual = null;
        other.Save(otherPrimary, Fallback, new FakeLocks(otherPrimary), ref actual);

        Assert.Equal("mine", Load().LastFolder);
        Assert.Equal("mine", Load(Fallback).LastFolder);
    }

    [Theory]
    [InlineData(null, 0L, true, true)]     // 印が無い: 起動時に決めた書く先
    [InlineData(null, 9L, false, false)]
    [InlineData("mine", 9L, false, true)]  // 自分の横の代わり: 番号の大きいほう
    [InlineData("mine", 5L, false, false)] // 同じ番号なら横
    [InlineData("mine", 4L, true, false)]
    [InlineData("theirs", 9L, true, false)]
    public void 読むファイルは印と通し番号で決める(string? mark, long fallbackNumber, bool preferFallback, bool expected)
    {
        var primary = new AppSettings { SaveNumber = 5 };
        var fallback = new AppSettings { SaveNumber = fallbackNumber, StandsInFor = mark };
        Assert.Equal(expected, AppSettings.ReadsFallback(primary, fallback, "mine", preferFallback));
    }

    [Fact]
    public void 片方しか読めなければ読めたほう()
    {
        var one = new AppSettings { StandsInFor = "theirs" };
        Assert.True(AppSettings.ReadsFallback(null, one, "mine", false));
        Assert.False(AppSettings.ReadsFallback(one, null, "mine", true));
        Assert.False(AppSettings.ReadsFallback(null, null, "mine", true));
    }

    [Fact]
    public void 番号の無い今のファイルも読める()
    {
        File.WriteAllText(Target, "{\"LastFolder\":\"old\"}");
        var loaded = Load();
        Assert.Equal(("old", 0L), (loaded.LastFolder, loaded.SaveNumber));
        Assert.Null(loaded.StandsInFor);
    }

    [Fact]
    public void 横を読めなかった回は_横へ書かない()
    {
        Save(new AppSettings { LastFolder = "kept" });
        var before = File.ReadAllText(Target);
        AppSettings loaded;
        using (new FileStream(Target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            loaded = Load();
        loaded.LastFolder = "defaults";

        Save(loaded);

        Assert.Equal(before, File.ReadAllText(Target));
        Assert.Equal("kept", Load().LastFolder);   // 読んでいない設定は、次の起動でも残る
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(IOException))]
    public void 一時的に失敗しても待ってやり直し_書き切る(Type failure)
    {
        var (calls, waits) = (0, new List<int>());
        AppSettings.WriteAtomic(Target, "{}", (temp, path) =>
        {
            if (++calls <= 2) throw (Exception)Activator.CreateInstance(failure)!;
            File.Move(temp, path, overwrite: true);
        }, waits.Add);
        Assert.Equal(3, calls);
        Assert.Equal(2, waits.Count);
        Assert.Equal("{}", File.ReadAllText(Target));
    }

    [Fact]
    public void 失敗が続けば回数の上限で諦めて例外を出す()
    {
        var (calls, waits) = (0, new List<int>());
        File.WriteAllText(Target + ".tmp", "neighbor");   // 決まった名前の一時ファイルを使っていたころに壊していた、同名の隣のファイル
        Assert.Throws<UnauthorizedAccessException>(() => AppSettings.WriteAtomic(Target, "{}",
            (_, _) => { calls++; throw new UnauthorizedAccessException(); }, waits.Add));
        Assert.Equal(AppSettings.WriteAttempts, calls);
        Assert.Equal(AppSettings.WriteAttempts - 1, waits.Count);   // 最後の失敗の後は待たない
        Assert.False(File.Exists(Target));
        // 失敗した回ごとの一時ファイルは片付け、隣のファイルは触らない（SafeFileWrite）
        Assert.Equal("neighbor", File.ReadAllText(Target + ".tmp"));
        Assert.Equal(new[] { Target + ".tmp" }, Directory.GetFiles(Path.GetDirectoryName(Target)!));
    }

    [Fact]
    public void 最初から通れば待たない()
    {
        var waits = new List<int>();
        AppSettings.WriteAtomic(Target, "{\"a\":1}", (temp, path) => File.Move(temp, path, overwrite: true), waits.Add);
        Assert.Empty(waits);
        Assert.Equal("{\"a\":1}", File.ReadAllText(Target));
        Assert.False(File.Exists(Target + ".tmp"));
    }

    [Fact]
    public void 一時的な失敗でない例外はやり直さない()
    {
        var calls = 0;
        Assert.Throws<InvalidOperationException>(() => AppSettings.WriteAtomic(Target, "{}",
            (_, _) => { calls++; throw new InvalidOperationException(); }, _ => { }));
        Assert.Equal(1, calls);
    }
}
