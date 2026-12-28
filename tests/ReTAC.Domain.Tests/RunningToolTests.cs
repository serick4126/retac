using System.Diagnostics;
using ReTAC.App;
using ReTAC.Domain.Tools;

namespace ReTAC.Domain.Tests;

/// <summary>R-73: 外部ツールキューで動いている 1 件と、強制終了の印</summary>
public class RunningToolTests
{
    private static LaunchRequest Request(string label) =>
        new(new ExternalTool { Name = "t", Path = "t.exe" }, [], @"C:\", label);

    [Fact]
    public void 確認した1件が入れ替わっていたら印を付けない()
    {
        var running = new RunningTool();
        using var first = new Process();     // 起動はしない。どの 1 件かを見分けるだけ
        using var second = new Process();
        var request = Request("a");
        running.Start(first, request);
        Assert.Same(first, running.Find(request));

        running.End(first);
        running.Start(second, Request("b"));

        Assert.Null(running.Find(request));
        Assert.False(running.TryMarkKill(first));
        running.UnmarkKill(first);
        Assert.False(running.End(second));   // 次の 1 件は強制終了として数えない
    }

    [Fact]
    public void 印を付けた1件は強制終了として終わる()
    {
        var running = new RunningTool();
        using var process = new Process();
        running.Start(process, Request("a"));
        Assert.True(running.TryMarkKill(process));
        Assert.True(running.End(process));
        Assert.False(running.End(process));
    }
}
