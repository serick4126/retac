using System.Globalization;
using ReTAC.App;
using ReTAC.Domain.Commands;
using ReTAC.Domain.Keys;
using ReTAC.Domain.Listing;
using ReTAC.Domain.Navigation;
using ReTAC.Domain.Tools;

namespace ReTAC.Domain.Tests;

/// <summary>
/// 形式検証で証明した性質を、作った入力で実際のコードにも当てる。証明が見ているのは写しなので、写し間違いはここで見つける。
/// 個々の値の例は、それぞれの型のテストにある。
/// </summary>
public class GeneratedPropertyTests
{
    [Fact]
    public void 列幅を縮めると枠に収まるか最小幅になり_前の列が最小幅になるまで次を縮めない()
    {
        var rng = new Random(35);
        for (var n = 0; n < 5000; n++)
        {
            var columns = Enumerable.Range(0, rng.Next(1, 6))
                .Select(_ => new DetailsColumnInput(null, rng.Next(0, 60), rng.Next(0, 30), rng.Next(3) == 0 ? rng.Next(0, 60) : null)).ToList();
            var full = columns.Select(c => Math.Max(c.MinWidth, c.ManualWidth ?? c.AutoWidth)).ToList();
            var available = rng.Next(0, 200);
            var widths = DetailsLayout.ResolveWidths(columns, fit: true, available);
            Assert.Equal(Math.Max(Math.Min(full.Sum(), available), columns.Sum(c => c.MinWidth)), widths.Sum());
            // 縮める順: 名前の列、次に右から
            var order = new[] { 0 }.Concat(Enumerable.Range(1, columns.Count - 1).Reverse()).ToList();
            for (var i = 0; i < order.Count; i++)
            {
                Assert.InRange(widths[order[i]], columns[order[i]].MinWidth, full[order[i]]);
                if (widths[order[i]] < full[order[i]])
                    Assert.All(order.Take(i), j => Assert.Equal(columns[j].MinWidth, widths[j]));
            }
        }
    }

    [Fact]
    public void ファイルビューの列の設定は_何を読んでも全列が1回ずつ並び_2回直しても同じ()
    {
        var rng = new Random(35);
        var all = Enum.GetValues<DetailsColumn>();
        for (var n = 0; n < 2000; n++)
        {
            var read = Enumerable.Range(0, rng.Next(0, 10))
                .Select(_ => new DetailsColumnSetting { Column = (DetailsColumn)rng.Next(-1, 8), Visible = rng.Next(2) == 0 }).ToList();
            var once = FileViewSettings.Normalize(new() { Details = new() { Columns = read } }).Details.Columns;
            Assert.Equal(all.Order(), once.Select(c => c.Column).Order());
            Assert.All(once, c => Assert.Equal(read.FirstOrDefault(r => r.Column == c.Column)?.Visible ?? false, c.Visible));
            Assert.Equal(once, FileViewSettings.Normalize(new() { Details = new() { Columns = once } }).Details.Columns);
        }
    }

    [Fact]
    public void キー割り当ては_保存しても書き出しても元に戻る()
    {
        var rng = new Random(35);
        var commands = Enum.GetValues<CommandId>();
        for (var n = 0; n < 200; n++)
        {
            var settings = new AppSettings();
            var ids = settings.ExternalTools.Select(t => t.Id).ToList();
            var keys = KeySlots.All.ToDictionary(s => s, s => (CommandTarget?)(rng.Next(4) switch
            {
                0 => null,
                1 => new ToolTarget(ids[rng.Next(ids.Count)]),
                _ => new BuiltinTarget(commands[rng.Next(commands.Length)]),
            }));
            settings.FromKeyMap(new KeyMap(keys.Where(k => k.Value is not null).Select(k => new KeyValuePair<KeyBinding, CommandTarget>(k.Key, k.Value!))));
            var loaded = settings.ToKeyMap();
            Assert.All(keys, k => Assert.Equal(k.Value, loaded.Resolve(k.Key)));

            var imported = KeyBindingFile.Import(KeyBindingFile.Export(keys), keys, ids)!;
            Assert.All(keys, k => Assert.Equal(k.Value, imported.Assignments[k.Key]));
        }
    }

    [Fact]
    public void 折り返した名前は_省略しなければ文字を失わず書記素を割らない()
    {
        var rng = new Random(35);
        string[] graphemes = ["a", "W", "あ", "が", "👨‍👩‍👧", "𠮷", "葛\U000E0100", " ", "."];
        for (var n = 0; n < 3000; n++)
        {
            string Text(int max) => string.Concat(Enumerable.Range(0, rng.Next(0, max)).Select(_ => graphemes[rng.Next(graphemes.Length)]));
            var (body, tail, width) = (Text(12), rng.Next(2) == 0 ? "" : ".txt", rng.Next(0, 40));
            int Measure(string s) => s.Length * 2;
            Assert.Equal(body + tail, string.Concat(NameWrap.Lines(body, tail, width, int.MaxValue, Measure).Lines));

            var cut = FileListView.CutAtGrapheme(body, "…" + tail, width, Measure);
            var kept = cut[..^(1 + tail.Length)];
            Assert.StartsWith(kept, body, StringComparison.Ordinal);
            Assert.Contains(kept.Length, StringInfo.ParseCombiningCharacters(body).Append(body.Length));
            Assert.True(kept.Length == 0 || Measure(cut) <= width);
        }
    }

    [Fact]
    public void ホイールは_同じ向きに回した量を失わない()
    {
        var rng = new Random(35);
        for (var n = 0; n < 500; n++)
        {
            var (wheel, sign, turned, steps) = (new WheelAccumulator(), rng.Next(2) * 2 - 1, 0, 0);
            for (var i = 0; i < 30; i++)
            {
                var delta = sign * rng.Next(1, 300);
                turned += delta;
                steps += wheel.Add(delta, 120);
                Assert.Equal(turned / 120, steps);
            }
        }
    }

    [Fact]
    public void 画像の置き場は_上限を超えず_入れた物を1回だけ解放する()
    {
        var rng = new Random(35);
        for (var n = 0; n < 300; n++)
        {
            var released = new List<int[]>();
            var cache = new LruCache<int, int[]>(20, v => v[0], released.Add);
            var added = new List<int[]>();
            for (var i = 0; i < 60; i++)
            {
                if (rng.Next(3) == 0) { cache.TryGet(rng.Next(6), out _); continue; }
                var value = new[] { rng.Next(1, 25) };
                added.Add(value);
                cache.Add(rng.Next(6), value);
                Assert.InRange(cache.Total, 0, 20);
                Assert.Equal(added.Count, cache.Count + released.Count);
            }
            cache.Clear();
            Assert.Equal(added.Count, released.Count);
            Assert.Equal(added.Count, released.Distinct().Count());   // 配列は参照で比べる
        }
    }

    [Fact]
    public void ブックマークは_どう移しても項目を失わず増やさない()
    {
        var rng = new Random(35);
        for (var n = 0; n < 500; n++)
        {
            var items = Enumerable.Range(0, 8)
                .Select(i => new Bookmark($"{i}", i < 4 ? BookmarkKind.Group : BookmarkKind.Folder, @"C:\w", i < 4 ? [] : null)).ToList();
            var set = new BookmarkSet { Bar = [.. items], Other = [] };
            for (var i = 0; i < 40; i++)
            {
                var dest = rng.Next(3) switch { 0 => set.Bar, 1 => set.Other, _ => items[rng.Next(4)].Children! };
                BookmarkRules.Move(set, items[rng.Next(items.Count)], dest, rng.Next(-1, 10));
                // 輪になった項目は根からたどれなくなるので、数が減って見つかる
                Assert.Equal(items.Select(b => b.Title).Order(), All(set.Bar).Concat(All(set.Other)).Select(b => b.Title).Order());
            }
        }
        static IEnumerable<Bookmark> All(IEnumerable<Bookmark> list) => list.SelectMany(b => All(b.Children ?? []).Prepend(b));
    }

    [Fact]
    public void 前後の移動は_往復すると元の場所に戻る()
    {
        var rng = new Random(35);
        for (var n = 0; n < 500; n++)
        {
            var history = new FolderHistory();
            var now = @"C:\0";
            for (var i = 0; i < 30; i++)
            {
                var next = $@"C:\{rng.Next(5)}";
                history.Visit(now, next);
                now = next;
                if (history.Step(-1, now) is { } back)
                {
                    history.Arrive(now);
                    Assert.Equal(now, history.Step(1, back));
                    history.Arrive(back);
                    if (rng.Next(3) == 0) { var from = now; now = history.Step(-1, from)!; history.Arrive(from); }
                }
            }
        }
    }
}
