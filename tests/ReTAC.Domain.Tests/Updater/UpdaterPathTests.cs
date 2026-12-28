using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ReTAC.Updater;
using ReTAC.Updater.Core;
using ReTAC.Updater.Net;

namespace ReTAC.Domain.Tests.Updater;

/// <summary>
/// R-109: 部品をつないだ経路。取得の失敗が置き換えを通って表示まで届くこと、昇格したプロセスとの受け渡し、
/// 受け付けた ReTAC の見届け、展開先への書き込みの失敗。
/// </summary>
public sealed class UpdaterPathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ReTAC-path-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _install;

    public UpdaterPathTests()
    {
        _install = Path.Combine(_root, "install");
        Directory.CreateDirectory(_install);
        foreach (var name in Distribution.Names) File.WriteAllText(Path.Combine(_install, name), "v1:" + name);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Status(int code, string? remaining = null, string? reset = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("{}") };
        if (remaining is not null) response.Headers.Add("x-ratelimit-remaining", remaining);
        if (reset is not null) response.Headers.Add("x-ratelimit-reset", reset);
        return response;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string AssetJson = """{"tag_name":"v2.8.0","assets":[{"name":"ReTAC-2.8.0-win-x64.zip","browser_download_url":"https://example.invalid/r.zip","digest":"DIGEST"}]}""";

    private ReplaceReport RunWith(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var fetch = Fetchers.FromGitHub("2.8.0", _root, (_, _) => { }, CancellationToken.None,
                                        () => new GitHubReleases(new FakeHandler(respond), TimeSpan.FromSeconds(5)));
        return Replacer.Run(new ReplaceRequest(_install, fetch) { RetryDelay = TimeSpan.FromMilliseconds(10), Attempts = 2 });
    }

    // ---- 取得の失敗が表示まで届く（Fetchers → Replacer → Outcome）----

    [Fact]
    public void アセットの取得でのレート制限はやり直せる時刻まで表示に届く()
    {
        var at = new DateTimeOffset(2026, 9, 28, 10, 30, 0, TimeSpan.Zero);
        var report = RunWith(_ => Status(429, "0", at.ToUnixTimeSeconds().ToString()));

        Assert.Equal((ReplaceResult.Unchanged, Reason.RateLimited), (report.Result, report.Reason));
        Assert.Equal("HTTP 429", report.Detail);
        var time = at.ToLocalTime().ToString("HH:mm");
        Assert.Equal($"GitHub への問い合わせが多すぎます。{time} 以降にやり直してください。ReTAC は変更していません。",
                     Outcome.Message(report.Result, report.Reason, false, false, "v2.8.0", report.RetryAt));
    }

    [Fact]
    public void ダウンロードでの404は状態コードまで表示に届く()
    {
        var report = RunWith(r => r.RequestUri!.AbsoluteUri.Contains("/releases/tags/") ? Json(AssetJson) : Status(404));

        Assert.Equal((ReplaceResult.Unchanged, Reason.GitHubError, "HTTP 404"), (report.Result, report.Reason, report.Detail));
        Assert.All(Distribution.Names, n => Assert.Equal("v1:" + n, File.ReadAllText(Path.Combine(_install, n))));
    }

    [Fact]
    public void ダウンロードでのレート制限も表示に届く()
    {
        var report = RunWith(r => r.RequestUri!.AbsoluteUri.Contains("/releases/tags/") ? Json(AssetJson) : Status(403, "0", "abc"));

        Assert.Equal(Reason.RateLimited, report.Reason);
        Assert.Null(report.RetryAt);
        Assert.StartsWith("GitHub への問い合わせが多すぎます。しばらくしてから",
                          Outcome.Message(report.Result, report.Reason, false, false, "v2.8.0", report.RetryAt));
    }

    [Fact]
    public void 照合が合わなければ壊れているとして何も変えない()
    {
        var zip = ZipBytes();
        var json = AssetJson.Replace("DIGEST", "sha256:" + new string('0', 64));
        var report = RunWith(r => r.RequestUri!.AbsoluteUri.Contains("/releases/tags/") ? Json(json)
                                 : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });

        Assert.Equal((ReplaceResult.Unchanged, Reason.Corrupt), (report.Result, report.Reason));
    }

    [Fact]
    public void 照合が合えば置き換える()
    {
        var zip = ZipBytes();
        var json = AssetJson.Replace("DIGEST", "sha256:" + Convert.ToHexString(SHA256.HashData(zip)));
        var report = RunWith(r => r.RequestUri!.AbsoluteUri.Contains("/releases/tags/") ? Json(json)
                                 : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });

        Assert.Equal(ReplaceResult.Completed, report.Result);
        Assert.All(Distribution.Names, n => Assert.Equal("v2:" + n, File.ReadAllText(Path.Combine(_install, n))));
        Assert.Empty(Directory.GetFiles(_root, "ReTAC-*.zip"));   // ダウンロードした zip は閉じたときに消えている
    }

    private static byte[] ZipBytes()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in Distribution.Names)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write("v2:" + name);
            }
        return memory.ToArray();
    }

    // ---- 展開先への書き込みの失敗 ----

    [Fact]
    public void 展開先に書けなければファイルを置けなかったとして扱う()
    {
        var zip = Path.Combine(_root, "v2.zip");
        File.WriteAllBytes(zip, ZipBytes());
        var request = new ReplaceRequest(_install, staging =>
        {
            // 書き出す名前の場所にフォルダがある（書き込めない）
            Directory.CreateDirectory(Path.Combine(staging.FullPath, "README.md"));
            using var stream = File.OpenRead(zip);
            return ZipPackage.Extract(stream, staging) is { } problem ? new FetchFailure(problem) : null;
        });

        var report = Replacer.Run(request);

        Assert.Equal((ReplaceResult.Unchanged, Reason.WriteFailed), (report.Result, report.Reason));
        Assert.Equal("ファイルを置けませんでした。ReTAC は変更していません。",
                     Outcome.Message(report.Result, report.Reason, false, false, "v2.8.0"));
        Assert.All(Distribution.Names, n => Assert.Equal("v1:" + n, File.ReadAllText(Path.Combine(_install, n))));
    }

    // ---- 昇格したプロセスとの受け渡し（R-109-5）----

    [Fact]
    public void 終わりの行は詳細とやり直せる時刻を往復する()
    {
        var line = ProgressLine.Parse(ProgressLine.End("HTTP 429", "10:30"))!;
        Assert.True(line.IsEnd);
        Assert.Equal(("HTTP 429", "10:30"), (line.File, line.RetryAt));
    }

    [Fact]
    public void 詳細の中のタブや改行は空白にして往復する()
    {
        var line = ProgressLine.Parse(ProgressLine.End("a\tb\r\nc", null))!;
        Assert.Equal("a b  c", line.File);
        Assert.Null(line.RetryAt);
    }

    [Fact]
    public void 進み具合の行は段とファイル名を往復する()
    {
        var line = ProgressLine.Parse(ProgressLine.Format("入れ替え", Protocol.ReTacExe))!;
        Assert.False(line.IsEnd);
        Assert.Equal(("入れ替え", Protocol.ReTacExe), (line.Stage, line.File));
        Assert.Null(ProgressLine.Parse(ProgressLine.Format("準備", null))!.File);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("壊れた行")]
    public void 読めない行は無いものとして扱う(string? raw) => Assert.Null(ProgressLine.Parse(raw));

    [Fact]
    public void 昇格したプロセスの詳細と時刻が表示に届く()
    {
        // 昇格したプロセスの結果（終了コード）と、最後の行（詳細・時刻）を親が合わせて表示する
        var code = ExitCodes.Encode(ReplaceResult.Unchanged, Reason.RateLimited);
        var end = ProgressLine.Parse(ProgressLine.End("HTTP 403", "10:30"))!;
        var (result, reason) = ExitCodes.Decode(code)!.Value;

        Assert.Equal("GitHub への問い合わせが多すぎます。10:30 以降にやり直してください。ReTAC は変更していません。",
                     Outcome.Message(result, reason, false, false, "v2.8.0", end.RetryAt));
        Assert.Equal("HTTP 403", end.File);
    }

    // ---- 頼んだ ReTAC の見届け（R-109-3）----

    private static readonly PendingQuitState Quitting = PendingQuitState.Quitting;
    private static readonly PendingQuitState Stayed = PendingQuitState.NotQuitting;
    private static readonly PendingQuitState Gone = PendingQuitState.Exited;
    private static readonly PendingQuitState Silent = PendingQuitState.Unknown;

    private static PendingQuitEnd Watch(params PendingQuitState[][] steps)
    {
        var i = 0;
        return PendingQuitWatch.Wait(() => steps[Math.Min(i++, steps.Length - 1)], () => { });
    }

    [Fact]
    public void アップデータを閉じた後にK5で終了を選べば起動し直す() =>
        // 受け付け → K-5 の確認を出している間にアップデータを閉じる → 利用者が「終了」を選ぶ → ReTAC が終わる
        Assert.Equal(PendingQuitEnd.AllExited, Watch([Quitting], [Quitting], [Quitting], [Gone]));

    [Fact]
    public void K5で取りやめたと答えたらやめる() =>
        Assert.Equal(PendingQuitEnd.SomeStayed, Watch([Quitting], [Quitting], [Stayed]));

    [Fact]
    public void 終わる途中が長く続いても時間では打ち切らない()
    {
        // 終了を選んだ後の設定の保存が長くかかる。ウィンドウの様子や時間では取りやめと決めない
        var steps = Enumerable.Repeat(new[] { Quitting }, 50).Append([Silent]).Append([Gone]).ToArray();
        Assert.Equal(PendingQuitEnd.AllExited, Watch(steps));
    }

    [Fact]
    public void 答えが無い間は見届けを続ける() =>
        // ウィンドウを閉じていく途中は問い合わせに答えられない
        Assert.Equal(PendingQuitEnd.AllExited, Watch([Silent], [Silent], [Silent], [Gone]));

    [Fact]
    public void 複数のうち1つでも取りやめて残れば起動し直しの判断は残りの様子で決まる() =>
        Assert.Equal(PendingQuitEnd.SomeStayed, Watch([Quitting, Quitting], [Gone, Stayed]));

    [Fact]
    public void すべて終わるまで見届ける() =>
        Assert.Equal(PendingQuitEnd.AllExited, Watch([Quitting, Quitting], [Gone, Quitting], [Gone, Gone]));

    [Fact]
    public async Task 送っている最中に閉じても返事を待ってから見届ける()
    {
        // 送信を保留 → アップデータを閉じる（見届けを始める）→ ReTAC が「受け付けた」と返す → ReTAC が終わる
        var sending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = false;
        var probes = 0;
        var follow = PendingQuitWatch.FollowAsync([sending.Task], 1, _ =>
        {
            probes++;
            // 受け付ける前に問い合わせると「受け付けていない」と答えられてしまう
            if (!accepted) return Stayed;
            return probes < 4 ? Quitting : Gone;
        }, () => { });

        await Task.Delay(100);
        Assert.Equal(0, probes);   // 返事が返るまでは問い合わせない
        accepted = true;
        sending.SetResult(true);

        Assert.Equal(PendingQuitEnd.AllExited, await follow);
    }

    [Fact]
    public void 答えが無い状態がずっと続けば上限で打ち切る()
    {
        // 応答しない ReTAC。見届けを無期限に続けない（INV-UPDATER-NO-DEADLOCK）
        var clock = TimeSpan.Zero;
        var end = PendingQuitWatch.Wait(() => { clock += TimeSpan.FromSeconds(1); return [Silent]; },
                                        () => clock += TimeSpan.FromSeconds(0.5), clock: () => clock);
        Assert.Equal(PendingQuitEnd.GaveUp, end);
        Assert.InRange(clock.TotalSeconds, 600, 602);
    }

    [Fact]
    public void 問い合わせが遅くても実際に経った時間で打ち切る()
    {
        // 応答しない ReTAC への問い合わせは、1 回に 5 秒（SendMessageTimeout）かかる。回数で数えると 1200 回で 110 分になる
        var clock = TimeSpan.Zero;
        var probes = 0;
        var end = PendingQuitWatch.Wait(() => { probes++; clock += TimeSpan.FromSeconds(5); return [Silent]; },
                                        () => clock += TimeSpan.FromSeconds(0.5), clock: () => clock);
        Assert.Equal(PendingQuitEnd.GaveUp, end);
        Assert.InRange(clock.TotalSeconds, 600, 606);   // 上限に届いた問い合わせの分だけ超える
        Assert.InRange(probes, 108, 112);
    }

    [Fact]
    public void 既定の上限は10分() => Assert.Equal(TimeSpan.FromMinutes(10), PendingQuitWatch.DefaultUnknownLimit);

    [Fact]
    public void 答えの無いReTACが後から終われば起動し直す()
    {
        // 固まっていた ReTAC が、数分後に終了依頼を処理して終わる。先に打ち切ると、ReTAC が 1 つも残らない
        var clock = TimeSpan.Zero;
        var end = PendingQuitWatch.Wait(() =>
        {
            clock += TimeSpan.FromSeconds(5);
            return clock < TimeSpan.FromMinutes(3) ? [Silent] : [Gone];
        }, () => clock += TimeSpan.FromSeconds(0.5), clock: () => clock);

        Assert.Equal(PendingQuitEnd.AllExited, end);
        Assert.True(PendingQuitWatch.ShouldRelaunch(end, [(true, true)]));
    }

    [Fact]
    public void 答えているReTACがあれば上限を数えない()
    {
        // 片方は K-5 の確認を出している（終わる途中と答える）。もう片方は答えない。10 分続いても打ち切らない
        var clock = TimeSpan.Zero;
        var end = PendingQuitWatch.Wait(() =>
        {
            clock += TimeSpan.FromSeconds(5);
            return clock < TimeSpan.FromMinutes(10) ? [Quitting, Silent] : [Gone, Gone];
        }, () => clock += TimeSpan.FromSeconds(0.5), clock: () => clock);
        Assert.Equal(PendingQuitEnd.AllExited, end);
    }

    [Fact]
    public void 答えが途切れても答えが戻れば数え直す()
    {
        // 答えない 50 秒 → 答える → 答えない 50 秒 → 終わる。どちらの区間も 60 秒に届かない
        var clock = TimeSpan.Zero;
        var end = PendingQuitWatch.Wait(() =>
        {
            clock += TimeSpan.FromSeconds(1);
            var t = clock.TotalSeconds;
            return t < 50 ? [Silent] : t < 52 ? [Quitting] : t < 100 ? [Silent] : [Gone];
        }, () => { }, clock: () => clock);
        Assert.Equal(PendingQuitEnd.AllExited, end);
    }

    // ---- 起動し直すか（頼んだ ReTAC だけで決める）----

    [Fact]
    public void 検索の後で送る前に閉じてReTACが自分で終わっても起動し直さない() =>
        // 頼んでいない（Requested が無い）ReTAC が別の理由で終わった
        Assert.False(PendingQuitWatch.ShouldRelaunch(PendingQuitEnd.AllExited, [(false, true)]));

    [Fact]
    public void 頼んだReTACが終わっていれば起動し直す() =>
        Assert.True(PendingQuitWatch.ShouldRelaunch(PendingQuitEnd.AllExited, [(true, true), (false, false)]));

    [Fact]
    public void 頼んだReTACが取りやめて残れば起動し直さない() =>
        Assert.False(PendingQuitWatch.ShouldRelaunch(PendingQuitEnd.SomeStayed, [(true, false)]));

    [Fact]
    public void 打ち切ったときは頼んだものがあれば起動し直す() =>
        // 時間切れの依頼も後から届いて終わりうる。使える ReTAC を残す
        Assert.True(PendingQuitWatch.ShouldRelaunch(PendingQuitEnd.GaveUp, [(true, false)]));

    [Fact]
    public void 打ち切っても頼んだものが無ければ起動し直さない() =>
        Assert.False(PendingQuitWatch.ShouldRelaunch(PendingQuitEnd.GaveUp, [(false, false)]));

    [Fact]
    public async Task 送れなかった依頼も様子の問い合わせで決める()
    {
        var failed = Task.FromException(new InvalidOperationException());
        Assert.Equal(PendingQuitEnd.SomeStayed, await PendingQuitWatch.FollowAsync([failed], 1, _ => Stayed, () => { }));
    }

    // ---- 複数の ReTAC が応答しないとき（実際に経った時間の上限）----

    [Fact]
    public void 応答しないReTACが多くても実際に経った時間で打ち切る()
    {
        // 20 個がどれも応答しない。1 件の問い合わせに 0.3 秒かかる（本物は最大 5 秒）。順番に問い合わせると 1 巡で 6 秒かかるが、
        // 同時に問い合わせるので 1 巡は 1 件分で済み、上限（1 秒）の少し後に打ち切る
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var end = PendingQuitWatch.Wait(20, _ => { Thread.Sleep(300); return Silent; }, () => Thread.Sleep(50),
                                        unknownLimit: TimeSpan.FromSeconds(1));
        watch.Stop();

        Assert.Equal(PendingQuitEnd.GaveUp, end);
        Assert.InRange(watch.Elapsed.TotalSeconds, 1, 2.5);   // 上限 + 1 巡分。順番に行えば 6 秒を超える
    }

    [Fact]
    public void 決まったReTACにはもう問い合わせない()
    {
        var asked = new int[3];
        var end = PendingQuitWatch.Wait(3, i =>
        {
            Interlocked.Increment(ref asked[i]);
            return i switch
            {
                0 => Gone,                                   // 最初から終わっている
                1 => Stayed,                                 // 取りやめた
                _ => Volatile.Read(ref asked[2]) < 5 ? Quitting : Gone,
            };
        }, () => { });

        Assert.Equal(PendingQuitEnd.SomeStayed, end);
        Assert.Equal(1, asked[0]);
        Assert.Equal(1, asked[1]);
        Assert.Equal(5, asked[2]);
    }
}
