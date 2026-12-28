using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ReTAC.App;
using ReTAC.App.Rendering;
using ReTAC.Domain.Listing;
using ReTAC.Domain.Navigation;
using ReTAC.Shell;
using SortOrder = ReTAC.Domain.Listing.SortOrder;

namespace ReTAC.Domain.Tests;

/// <summary>
/// R-66 / R-66-5: 開いたままの拡大率の変更。Windows の設定は変えず、届くのと同じメッセージを送って再現する
/// （WinForms はメッセージに入っている dpi を先に読む）。窓は作るが、画面には出さない。
/// </summary>
[Collection(nameof(DpiChangeTests))]
public class DpiChangeTests
{
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, ref Rect lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private static void RunPerMonitor(Action action) => Sta.Run(() =>
    {
        Assert.NotEqual(0, SetThreadDpiAwarenessContext(-4));   // PerMonitorV2。testhost は DPI 非対応なので、このスレッドだけ変える
        // WinForms は、対応しているかを最初に触れたスレッドで決めて覚える。ほかのテストが先に走ると非対応になるので、ここで立てる。
        // 立てても、実際に働くのは上の設定をしたスレッドだけ
        ScaleHelper().GetField("s_processPerMonitorAware", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, true);
        // 画面の中で例外が起きると、WinForms はエラーの窓を出して止まり、テストを走らせている人の画面に残る。
        // 窓を出させずに集め、テストの失敗として出す
        LayoutFailures.Clear();
        var errors = new List<Exception>();
        void Catch(object? sender, ThreadExceptionEventArgs e)
        {
            if (e.Exception.Message.Contains("はみ出しています")) LayoutFailures.Add(e.Exception.Message);
            else errors.Add(e.Exception);
        }
        Application.ThreadException += Catch;
        try { action(); }
        finally { Application.ThreadException -= Catch; }
        Assert.Empty(errors);
    });

    /// <summary>設定画面の、開発用ビルドの確認の失敗。起動時の拡大率の差し替えは文字の実寸に効かず、文字のはみ出しは当てにならないので、見るかはテストが決める。</summary>
    private static readonly List<string> LayoutFailures = [];

    private static Type ScaleHelper() => typeof(Control).Assembly.GetReferencedAssemblies().Select(Assembly.Load)
        .Select(a => a.GetType("System.Windows.Forms.ScaleHelper")).First(t => t is not null)!;

    private static Form Host(params Control[] controls)
    {
        var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ClientSize = new Size(1200, 800) };
        form.Controls.AddRange(controls);
        CreateHandles(form);
        return form;
    }

    private static void CreateHandles(Control control)
    {
        _ = control.Handle;
        foreach (var child in control.Controls.Cast<Control>().ToList()) CreateHandles(child);
    }

    private static void ChangeDpi(Form form, int dpi)
    {
        const uint WM_DPICHANGED = 0x02E0;
        foreach (var child in form.Controls.Cast<Control>().ToList()) DpiMessages.SendBeforeParent(child, dpi);
        var bounds = form.Bounds;
        var rect = new Rect
        {
            Left = bounds.Left, Top = bounds.Top,
            Right = bounds.Left + bounds.Width * dpi / form.DeviceDpi, Bottom = bounds.Top + bounds.Height * dpi / form.DeviceDpi,
        };
        SendMessage(form.Handle, WM_DPICHANGED, dpi | dpi << 16, ref rect);
        // 文字が変わると WinForms が入力欄などの窓を作り直し、新しい窓は本物の画面の拡大率を読む。本物の変更と同じ値にそろえる
        foreach (var child in form.Controls.Cast<Control>().ToList()) DpiMessages.SendBeforeParent(child, dpi);
        foreach (var child in form.Controls.Cast<Control>().ToList()) DpiMessages.SendAfterParent(child, dpi);
    }

    private static FileListView List(FileViewMode mode)
    {
        var list = new FileListView { Size = new Size(800, 600) };
        list.SetView(mode, new FileViewSettings(), new Dictionary<string, int?>(), SortOrder.Default);
        list.SetEntries(Enumerable.Range(0, 30).Select(i => TestEntries.File($"file{i:D2}.txt")).ToList());
        return list;
    }

    [Theory]
    [InlineData(96, 16f)]
    [InlineData(144, 24f)]
    public void ピクセル数はポイント数とdpiで決まる(int dpi, float pixels)
    {
        using var font = DpiFont.Create("メイリオ", 12f, dpi);
        Assert.Equal(GraphicsUnit.Pixel, font.Unit);
        Assert.Equal(pixels, font.Size);
    }

    [Theory]
    [InlineData(FileViewMode.List)]
    [InlineData(FileViewMode.Details)]
    [InlineData(FileViewMode.MediumIcons)]
    [InlineData(FileViewMode.Tiles)]
    [InlineData(FileViewMode.Content)]
    public void 拡大率が変わるとファイルリストの文字と行が変わり元に戻る(FileViewMode mode) => RunPerMonitor(() =>
    {
        using var list = List(mode);
        using var form = Host(list);
        var dpi = list.DeviceDpi;
        var (width, height) = (list.ZeroWidth, list.Layout.ItemBounds(0).Height);

        ChangeDpi(form, dpi * 2);
        Assert.Equal(dpi * 2, list.DeviceDpi);
        Assert.InRange((double)list.ZeroWidth / width, 1.8, 2.2);
        Assert.InRange((double)list.Layout.ItemBounds(0).Height / height, 1.8, 2.2);

        ChangeDpi(form, dpi);
        Assert.Equal((width, height), (list.ZeroWidth, list.Layout.ItemBounds(0).Height));
    });

    [Fact]
    public void 拡大率が変わってもカーソルとマークは残る() => RunPerMonitor(() =>
    {
        using var list = List(FileViewMode.List);
        using var form = Host(list);
        list.State.MoveCursor(7);
        list.State.ToggleMark(3);

        ChangeDpi(form, list.DeviceDpi * 2);

        Assert.Equal(7, list.State.CursorIndex);
        Assert.Contains(3, list.State.Marks);
    });

    /// <summary>上下のバーの高さも変わって大きさの変更が何度か届くので、本物の主ウィンドウで確かめる。</summary>
    [Theory]
    [InlineData(FileViewMode.List)]
    [InlineData(FileViewMode.Details)]
    [InlineData(FileViewMode.MediumIcons)]
    [InlineData(FileViewMode.Tiles)]
    [InlineData(FileViewMode.Content)]
    public void 拡大率が変わっても見ている所はカーソルの位置へ動かない(FileViewMode mode) => RunPerMonitor(() =>
    {
        using var form = Main();
        var list = Find<FileListView>(form)!;
        list.SetView(mode, new FileViewSettings(), new Dictionary<string, int?>(), SortOrder.Default);
        list.SetEntries(Enumerable.Range(0, 800).Select(i => TestEntries.File($"file{i:D3}.txt")).ToList());
        list.ScrollWheel(-5);
        var (dpi, first) = (form.DeviceDpi, list.FirstVisibleIndex);
        Assert.True(first > 0 && !list.IsCursorVisible);

        foreach (var next in new[] { dpi * 2, dpi })
        {
            ChangeDpi(form, next);
            Application.DoEvents();
            form.Height -= 1;   // ドライブのアイコンが届いた後など、遅れて来る大きさの変更
            // 先頭に見えていた項目が、先頭の行（一覧は左端の列）に残る
            var bounds = FileViewScroll.VisibleBounds(list.Layout, list.ScrollPosition, first);
            var top = FileViewScroll.VisibleBounds(list.Layout, list.ScrollPosition, list.FirstVisibleIndex);
            Assert.Equal(mode == FileViewMode.List ? top.X : top.Y, mode == FileViewMode.List ? bounds.X : bounds.Y);
            Assert.False(list.IsCursorVisible);
        }

        // 自分でスクロールした後は、その所を見ている
        list.ScrollWheel(-3);
        var moved = list.FirstVisibleIndex;
        Assert.True(moved > first);
        ChangeDpi(form, dpi * 2);
        Application.DoEvents();
        Assert.True(list.FirstVisibleIndex > first);
    });

    [Fact]
    public void 拡大率が変わると見えていたカーソルは見えたままになる() => RunPerMonitor(() =>
    {
        using var form = Main();
        var list = Find<FileListView>(form)!;
        list.SetEntries(Enumerable.Range(0, 800).Select(i => TestEntries.File($"file{i:D3}.txt")).ToList(), cursorIndex: 500);
        Assert.True(list.IsCursorVisible);

        ChangeDpi(form, form.DeviceDpi * 2);
        Application.DoEvents();

        Assert.True(list.IsCursorVisible);
    });

    [Fact]
    public void ファイルリストのスクロールバーの太さが変わり元に戻る() => RunPerMonitor(() =>
    {
        using var list = List(FileViewMode.Details);
        using var form = Host(list);
        var (dpi, vertical, horizontal) = (list.DeviceDpi, list.Controls.OfType<VScrollBar>().Single(), list.Controls.OfType<HScrollBar>().Single());
        var before = (vertical.Width, horizontal.Height);

        ChangeDpi(form, dpi * 2);
        Assert.Equal((SystemInformation.GetVerticalScrollBarWidthForDpi(dpi * 2), SystemInformation.GetHorizontalScrollBarHeightForDpi(dpi * 2)),
            (vertical.Width, horizontal.Height));
        Assert.True(vertical.Width > before.Width);

        ChangeDpi(form, dpi);
        Assert.Equal(before, (vertical.Width, horizontal.Height));
    });

    /// <summary>開いたことのあるメニューは、前の拡大率の大きさを持ち続ける。新しく作れば今の拡大率になる。</summary>
    [Fact]
    public void 左パネルの選択欄のメニューは拡大率が変わると作り直されキーの表記も残る() => RunPerMonitor(() =>
    {
        using var form = Main();
        var selector = Find<LeftPanel>(form)!.Controls.OfType<Button>().Single();
        var menu = selector.ContextMenuStrip!;
        string?[] Keys(ContextMenuStrip m) => [.. m.Items.OfType<ToolStripMenuItem>().Select(i => i.Text + i.ShortcutKeyDisplayString)];
        var keys = Keys(menu);
        Assert.Contains(keys, k => k!.Contains("Ctrl+B"));

        ChangeDpi(form, form.DeviceDpi * 2);
        Application.DoEvents();

        Assert.NotSame(menu, selector.ContextMenuStrip);
        Assert.True(menu.IsDisposed);
        Assert.Equal(keys, Keys(selector.ContextMenuStrip!));
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? name);

    /// <summary>隠れている間の窓は、画面の拡大率に付いて行かない。中のツリーは、出したときに作り直さないとアイコンが前の大きさのまま残る。</summary>
    [Fact]
    public void 隠れている間に拡大率が変わったツリーは出したときに作り直す() => RunPerMonitor(() =>
    {
        using var panel = new LeftPanel();
        using var form = Host(panel);
        using var tree = new DriveTreeView(NameSpaceTreeRootKind.Desktop);
        using var other = new Panel();
        nint Native() => FindWindowEx(tree.Handle, 0, "NamespaceTreeControl", null);
        void Show(Control view) { panel.ShowView(LeftPanelViewKind.DesktopTree, view); CreateHandles(form); }
        Show(tree);
        var native = Native();
        Assert.NotEqual(0, native);

        Show(other);
        Show(tree);
        Assert.Equal(native, Native());   // 拡大率が変わっていなければ、展開状態を失わないよう作り直さない

        Show(other);
        DpiMessages.Send(tree, tree.DeviceDpi * 2);
        Show(tree);
        Assert.NotEqual(0, Native());
        Assert.NotEqual(native, Native());

        native = Native();
        ChangeDpi(form, form.DeviceDpi * 2);
        Show(tree);
        Assert.Equal(native, Native());   // 出ている間は、ツリーが自分で付いて行く
    });

    /// <summary>
    /// 変わった後に開いたウィンドウの経路。部品は窓ができる前と後で拡大率が変わり、変更の知らせは来ない。
    /// 画面の拡大率に左右されないよう、2 倍を知らせてから窓だけを作り直し、画面の拡大率へ戻る形で確かめる。
    /// </summary>
    private static void RecreateHandle(Control control)
    {
        // 子から作り直す。新しいウィンドウの子は前の大きさを持たないので、親が測るときに古い子が残らないようにする
        foreach (var child in control.Controls.Cast<Control>().ToList()) RecreateHandle(child);
        typeof(Control).GetMethod("RecreateHandle", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);
    }

    [Fact]
    public void 窓ができて拡大率が決まったときも文字を作り直す() => RunPerMonitor(() =>
    {
        using var list = List(FileViewMode.List);
        using var form = Host(list);
        var (dpi, width, height) = (list.DeviceDpi, list.ZeroWidth, list.Layout.ItemBounds(0).Height);
        ChangeDpi(form, dpi * 2);

        RecreateHandle(list);

        Assert.Equal(dpi, list.DeviceDpi);
        Assert.Equal((width, height), (list.ZeroWidth, list.Layout.ItemBounds(0).Height));
    });

    // ---- バーと左パネル -----------------------------------------------------

    private static AddressBar Address() => new(new FolderHistory(), new QuickAccessList(_ => null), _ => []);

    public static TheoryData<string> Bars => ["DriveBar", "StatusBar", "AddressBar", "TopRow"];

    private static Control Bar(string name)
    {
        if (name == "DriveBar") return new DriveBar();
        if (name == "StatusBar") return new ReTAC.App.StatusBar();
        if (name == "AddressBar") return Address();
        var row = new TopRow(new DriveBar(), Address());
        row.SetParts(drive: true, address: true);
        return row;
    }

    [Theory]
    [MemberData(nameof(Bars))]
    public void バーの高さは拡大率に比例し元に戻る(string name) => RunPerMonitor(() =>
    {
        using var bar = Bar(name);
        using var form = Host(bar);
        var (dpi, height) = (bar.DeviceDpi, bar.Height);

        ChangeDpi(form, dpi * 2);
        Assert.InRange((double)bar.Height / height, 1.7, 2.3);

        ChangeDpi(form, dpi);
        Assert.Equal(height, bar.Height);
    });

    [Theory]
    [MemberData(nameof(Bars))]
    public void バーは窓ができて拡大率が決まったときも高さを直す(string name) => RunPerMonitor(() =>
    {
        using var bar = Bar(name);
        using var form = Host(bar);
        var height = bar.Height;
        ChangeDpi(form, bar.DeviceDpi * 2);

        RecreateHandle(bar);

        Assert.Equal(height, bar.Height);
    });

    [Fact]
    public void 左パネルの幅と選択欄の高さは比例し保存する幅は変わらない() => RunPerMonitor(() =>
    {
        using var panel = new LeftPanel();
        var list = List(FileViewMode.List);
        using var area = new CentralDisplayArea(new FileDisplayPanel(list, new IncrementalSearchBar(list)), 200);
        using var form = Host(area);
        area.ShowLeft(panel);
        CreateHandles(form);
        LeftPanel.ApplyFont(panel, Theme.Default);
        var selector = panel.Controls.OfType<Button>().Single();
        var (dpi, width, height) = (panel.DeviceDpi, panel.Width, selector.Height);

        ChangeDpi(form, dpi * 2);
        Assert.InRange((double)panel.Width / width, 1.95, 2.05);
        Assert.InRange((double)selector.Height / height, 1.7, 2.3);
        Assert.Equal(200, area.SavedLeftWidth);

        ChangeDpi(form, dpi);
        Assert.Equal((width, height), (panel.Width, selector.Height));
    });

    [Fact]
    public void 変わった後にフォントを選び直しても左パネルの大きさが合う() => RunPerMonitor(() =>
    {
        using var panel = new LeftPanel();
        using var form = Host(panel);
        var dpi = panel.DeviceDpi;
        ChangeDpi(form, dpi * 2);

        LeftPanel.ApplyFont(panel, Theme.Default with { LeftPanelFontSize = 9f });
        Assert.Equal(9f * dpi * 2 / 72f, panel.Font.Size, 0.01f);

        ChangeDpi(form, dpi);
        Assert.Equal(9f * dpi / 72f, panel.Font.Size, 0.01f);
    });

    [Fact]
    public void プレビューの名前欄の高さが比例する() => RunPerMonitor(() =>
    {
        using var preview = new PreviewView();
        using var form = Host(preview);
        LeftPanel.ApplyFont(preview, Theme.Default);
        var name = preview.Controls.OfType<Label>().Single();
        var (dpi, height) = (preview.DeviceDpi, name.Height);

        ChangeDpi(form, dpi * 2);
        Assert.InRange((double)name.Height / height, 1.7, 2.3);
        ChangeDpi(form, dpi);
        Assert.Equal(height, name.Height);
    });

    public class BookmarkHost : DispatchProxy
    {
        public BookmarkSet Set = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(BookmarkSet) ? Set
            : method.ReturnType == typeof(string) ? ""
            : method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType)
            : null;
    }

    private static BookmarkItems Items(out Bookmark group)
    {
        var host = DispatchProxy.Create<IBookmarkHost, BookmarkHost>();
        group = new Bookmark("まとめ", BookmarkKind.Group) { Children = [new Bookmark("中", BookmarkKind.Group) { Children = [] }] };
        ((BookmarkHost)(object)host).Set.Bar.Add(group);
        return new BookmarkItems(host, new Control());
    }

    [Fact]
    public void ブックマークビューのアイコンの大きさが変わり展開状態は残る() => RunPerMonitor(() =>
    {
        using var view = new BookmarkTreeView(Items(out var group), []);
        view.Rebuild();
        using var form = Host(view);
        view.Nodes[0].Nodes[0].Expand();
        var dpi = view.DeviceDpi;

        ChangeDpi(form, dpi * 2);
        Assert.Equal(16 * dpi * 2 / 96, view.ImageList!.ImageSize.Width);
        Assert.Equal([group.Id], view.ExpandedGroupIds);

        // 窓を作り直すと、展開状態は素の TreeView でも消える（最初の窓では残る）。ここではアイコンの大きさだけを見る
        RecreateHandle(view);
        Assert.Equal(16 * dpi / 96, view.ImageList!.ImageSize.Width);
    });

    // ---- 主ウィンドウ --------------------------------------------------------

    /// <summary>設定を保存しないよう、閉じずに破棄する。左パネルは、シェルの部品を使わないビューだけを出す。</summary>
    private static MainForm Main()
    {
        var form = new MainForm(settings: new AppSettings { ShowLeftPanel = true, LeftPanelView = LeftPanelViewKind.Preview })
        {
            ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000),
        };
        CreateHandles(form);
        return form;
    }

    private static T? Find<T>(Control root) where T : Control =>
        root.Controls.Cast<Control>().Select(c => c as T ?? Find<T>(c)).FirstOrDefault(c => c is not null);

    [Fact]
    public void 主ウィンドウは拡大率が変わるとメニューとブックマークバーを組み直し元に戻る() => RunPerMonitor(() =>
    {
        using var form = Main();
        var (dpi, menu) = (form.DeviceDpi, form.MainMenuStrip!);
        var bar = Find<BookmarkBar>(form)!;
        var (icon, barHeight, menuHeight, text) = (bar.ImageScalingSize.Width, bar.Height, menu.Height, bar.Items[0].Font.SizeInPoints);

        ChangeDpi(form, dpi * 2);
        Application.DoEvents();
        Assert.NotSame(menu, form.MainMenuStrip);
        Assert.True(menu.IsDisposed);
        Assert.Equal(16 * dpi * 2 / 96, bar.ImageScalingSize.Width);
        Assert.All(bar.Items.Cast<ToolStripItem>().Where(i => i.Image is not null), i => Assert.Equal(16 * dpi * 2 / 96, i.Image!.Width));
        Assert.InRange((double)bar.Height / barHeight, 1.7, 2.3);
        Assert.InRange(bar.Items[0].Font.SizeInPoints / text, 1.8, 2.2);   // 案内の文字

        ChangeDpi(form, dpi);
        Application.DoEvents();
        Assert.Equal(text, bar.Items[0].Font.SizeInPoints);
        Assert.Equal((icon, barHeight, menuHeight), (bar.ImageScalingSize.Width, bar.Height, form.MainMenuStrip!.Height));
    });

    [Fact]
    public void 続けて変わったときは最後の拡大率で一度だけ組み直す() => RunPerMonitor(() =>
    {
        using var form = Main();
        ChangeDpi(form, form.DeviceDpi);   // サインインの後に拡大率が変わった環境では、作ったときの値と今の値が違うので、先にそろえる
        Application.DoEvents();
        var (dpi, menu) = (form.DeviceDpi, form.MainMenuStrip);

        ChangeDpi(form, dpi * 2);
        ChangeDpi(form, dpi);
        Application.DoEvents();

        Assert.Same(menu, form.MainMenuStrip);   // 元に戻ったので、組み直すものが無い
        Assert.Equal(16 * dpi / 96, Find<BookmarkBar>(form)!.ImageScalingSize.Width);
    });

    [Fact]
    public void 隠れている左パネルのビューにも拡大率の変更が届く() => RunPerMonitor(() =>
    {
        using var form = Main();
        var dpi = form.DeviceDpi;
        var panel = Find<LeftPanel>(form)!;
        var hidden = panel.CurrentView;
        panel.ShowView(LeftPanelViewKind.Preview, new Panel());   // プレビューを外す。窓は残る
        Assert.True(hidden.IsHandleCreated);

        ChangeDpi(form, dpi * 2);
        Application.DoEvents();

        Assert.Equal(dpi * 2, hidden.DeviceDpi);
    });

    /// <summary>Windows が比例の大きさを使うのは、0 を返したときだけ。</summary>
    [Fact]
    public void ウィンドウの大きさは拡大率に比例させる() => RunPerMonitor(() =>
    {
        const uint WM_GETDPISCALEDSIZE = 0x02E4;
        using var form = Main();
        var size = new Rect();
        Assert.Equal(0, SendMessage(form.Handle, WM_GETDPISCALEDSIZE, form.DeviceDpi * 2, ref size));
    });

    // ---- 拡大率が変わった後に開いた画面 ----------------------------------------

    /// <summary>
    /// プロセスを起動したときの拡大率だけを変える。作るときはその値、窓ができたときに本物の値になる。
    /// プロセス全体の値なので、このクラスはほかのテストと同時に走らせない。
    /// </summary>
    private static void StartedAt(int dpi, Action action)
    {
        var property = ScaleHelper().GetProperty("InitialSystemDpi", BindingFlags.Static | BindingFlags.NonPublic)!;
        var before = property.GetValue(null);
        property.SetValue(null, dpi);
        try { action(); }
        finally { property.SetValue(null, before); }
    }

    [Fact]
    public void 変わった後に開いた主ウィンドウも今の拡大率で組む() => RunPerMonitor(() => StartedAt(192, () =>
    {
        using var form = Main();
        typeof(MainForm).GetMethod("OnLoad", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, [EventArgs.Empty]);

        var size = 16 * form.DeviceDpi / 96;
        var bar = Find<BookmarkBar>(form)!;
        Assert.All(bar.Items.Cast<ToolStripItem>().Where(i => i.Image is not null), i => Assert.Equal(size, i.Image!.Width));
        using var measure = new TextMeasure(DpiFont.Create(Theme.Default.FontFamily, Theme.Default.FontSize, form.DeviceDpi), form.DeviceDpi);
        Assert.Equal(measure.Width("0"), Find<FileListView>(form)!.ZeroWidth);
        Assert.Equal(Theme.Default.LeftPanelFontSize * form.DeviceDpi / 72f, Find<LeftPanel>(form)!.Font.Size, 0.01f);
    }));

    [Fact]
    public void 変わった後に開いた設定画面は起動し直したときと同じ大きさで崩れない() => RunPerMonitor(() =>
    {
        var settings = new AppSettings();
        SettingsDialog Dialog() => new(SettingsDraft.From(settings, settings.ToKeyMap(), Theme.Default, new QuickAccessList(_ => null)),
            SettingsPage.Environment, @"C:\", _ => true);
        int[] Columns(SettingsDialog d) => [.. d.Controls.OfType<UserControl>().SelectMany(p => p.Controls.OfType<ListView>())
            .SelectMany(l => l.Columns.Cast<ColumnHeader>()).Select(c => c.Width)];
        Size expected = default;
        int[] columns = [];
        using var screen = Host();
        StartedAt(screen.DeviceDpi, () =>
        {
            using var normal = Dialog();
            CreateHandles(normal);
            (expected, columns) = (normal.ClientSize, Columns(normal));
        });
        // 2 倍にすると、窓ができるときに Windows が画面の大きさまで縮め、そこから比例で小さくなる。画面に収まる倍率で見る
        StartedAt(screen.DeviceDpi * 4 / 3, () =>
        {
            using var dialog = Dialog();
            CreateHandles(dialog);
            // 枠とタイトルバーも含めた大きさで拡大されるので、中身は少し広くなる。狭くなると切れる
            var frame = dialog.Size - dialog.ClientSize;
            Assert.InRange(dialog.ClientSize.Width, expected.Width, expected.Width + frame.Width);
            Assert.InRange(dialog.ClientSize.Height, expected.Height, expected.Height + frame.Height);
            Assert.Equal(columns, Columns(dialog));
            foreach (var page in dialog.Controls.OfType<UserControl>())
                Assert.True(page.Right <= dialog.ClientSize.Width && page.Bottom <= dialog.ClientSize.Height, page.GetType().Name);
        });
    });

    /// <summary>窓の枠の大きさは拡大率に比例しないので、窓ごと拡大すると中身の分が足りなくなり、下のボタンが切れる。</summary>
    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void 起動時と違う拡大率で開いたダイアログの中身の大きさは起動し直したときと同じになる(int times, int over) => RunPerMonitor(() =>
    {
        using var screen = Host();
        Size Client(int startedAt)
        {
            Size size = default;
            StartedAt(startedAt, () =>
            {
                var settings = new AppSettings();
                using var dialog = new SettingsDialog(SettingsDraft.From(settings, settings.ToKeyMap(), Theme.Default, new QuickAccessList(_ => null)),
                    SettingsPage.Environment, @"C:\", _ => true) { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000) };
                dialog.Show();
                Application.DoEvents();
                size = dialog.ClientSize;
            });
            return size;
        }
        var (expected, actual) = (Client(screen.DeviceDpi), Client(screen.DeviceDpi * times / over));
        Assert.True(Math.Abs(expected.Width - actual.Width) <= 1 && Math.Abs(expected.Height - actual.Height) <= 1, $"{expected} → {actual}");
    });

    /// <summary>主ウィンドウと、自分で大きさを決めるドライブの選択だけは別。</summary>
    [Fact]
    public void ダイアログはどれも中身の大きさを保つ土台を使う() =>
        Assert.Empty(typeof(MainForm).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Form)) && !t.IsSubclassOf(typeof(DpiDialog))
            && t != typeof(DpiDialog) && t != typeof(MainForm) && t != typeof(DriveSelectForm)).Select(t => t.Name));

    /// <summary>
    /// 起動時と拡大率が違う画面。ページは表示するまで窓ができず、起動時の拡大率の大きさのままなので、
    /// 利用者と同じように 1 ページずつ表示して、今の拡大率で起動し直したときの配置と比べる。
    /// </summary>
    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void 起動時と違う拡大率で開いた設定画面のどのページも起動し直したときと同じ配置になる(int times, int over) => RunPerMonitor(() =>
    {
        List<(string Name, Rectangle Bounds)> Pages(int startedAt)
        {
            var result = new List<(string, Rectangle)>();
            StartedAt(startedAt, () =>
            {
                var settings = new AppSettings();
                using var dialog = new SettingsDialog(SettingsDraft.From(settings, settings.ToKeyMap(), Theme.Default, new QuickAccessList(_ => null)),
                    SettingsPage.Environment, @"C:\", _ => true) { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000) };
                dialog.Show();
                for (var i = 0; i < 7; i++)
                {
                    Application.DoEvents();
                    Collect(dialog, $"{dialog.SelectedPage}");
                    // ファイル表示のページは、中でさらに切り替わる
                    if (dialog.SelectedPage == SettingsPage.FileView && Find<FileViewPage>(dialog)!.Controls.OfType<ListBox>().First() is var modes)
                        for (var mode = 0; mode < modes.Items.Count; mode++)
                        {
                            modes.SelectedIndex = mode;
                            Application.DoEvents();
                            Collect(dialog, $"{dialog.SelectedPage}{mode}");
                        }
                    dialog.TryHandleCmdKey(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Tab);
                }
            });
            return result;

            void Collect(Control parent, string path)
            {
                foreach (var (child, n) in parent.Controls.Cast<Control>().Select((c, n) => (c, n)).Where(x => x.c.Visible))
                {
                    // 差し替えた起動時の拡大率は、文字の実寸には効かない。大きさが文字で決まる部品は比べない
                    if (child is UserControl or Panel or Button or ListBox or ListView) result.Add(($"{path}/{child.GetType().Name}{n}", child.Bounds));
                    Collect(child, $"{path}/{child.GetType().Name}{n}");
                }
            }
        }
        using var screen = Host();
        var expected = Pages(screen.DeviceDpi);
        var actual = Pages(screen.DeviceDpi * times / over);
        Assert.Equal(expected.Select(x => x.Name), actual.Select(x => x.Name));
        // 拡大して縮めると端数の丸めで少しずれる
        static bool Near(Rectangle a, Rectangle b) =>
            Math.Abs(a.X - b.X) <= 3 && Math.Abs(a.Y - b.Y) <= 3 && Math.Abs(a.Width - b.Width) <= 3 && Math.Abs(a.Height - b.Height) <= 3;
        var moved = expected.Zip(actual).Where(x => !Near(x.First.Bounds, x.Second.Bounds)).Select(x => $"{x.First.Name}: {x.First.Bounds} → {x.Second.Bounds}").ToList();
        moved.AddRange(LayoutFailures.Where(x => x.Contains("設定画面の枠から")));
        Assert.True(moved.Count == 0, string.Join(Environment.NewLine, moved));
    });

    /// <summary>項目の大きさの下限と余白は起動時の拡大率で決まる。開いたままのバーには、その後の拡大率が伝わらない。</summary>
    [Fact]
    public void ブックマークバーの項目の幅は今の拡大率で起動し直したときと同じになる() => RunPerMonitor(() =>
    {
        using var screen = Host();
        var dpi = screen.DeviceDpi;
        (int Width, Padding Margin) IconItem(int startedAt, params int[] changes)
        {
            (int, Padding) result = default;
            StartedAt(startedAt, () =>
            {
                using var form = Main();
                typeof(MainForm).GetMethod("OnLoad", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, [EventArgs.Empty]);
                foreach (var next in changes) { ChangeDpi(form, next); Application.DoEvents(); }
                var bar = Find<BookmarkBar>(form)!;
                bar.Rebuild([new Bookmark("まとめ", BookmarkKind.Group) { Children = [] }], BookmarkBarStyle.IconOnly, Items(out _));
                bar.PerformLayout();
                result = (bar.Items[0].Width, bar.Items[0].Margin);
            });
            return result;
        }
        var expected = IconItem(dpi);
        Assert.Equal(expected, IconItem(dpi * 3 / 2));
        Assert.Equal(expected, IconItem(dpi * 3 / 2, dpi * 3 / 2, dpi));
        var large = IconItem(dpi, dpi * 3 / 2);
        Assert.Equal(large, IconItem(dpi * 3 / 2, dpi * 3 / 2));
        Assert.InRange((double)large.Width / expected.Width, 1.4, 1.6);
    });

    [Fact]
    public void 一覧の列幅は窓ができたときも開いたまま変わったときも合わせる() => RunPerMonitor(() => StartedAt(192, () =>
    {
        using var list = new ListView { View = View.Details };
        list.Columns.Add("名前", 150 * list.DeviceDpi / 96);   // ダイアログの作り方。このときは起動時の拡大率
        DpiColumns.Follow(list);
        using var form = Host(list);
        var dpi = list.DeviceDpi;
        Assert.Equal(150 * dpi / 96, list.Columns[0].Width);

        ChangeDpi(form, dpi * 2);
        Assert.Equal(150 * dpi * 2 / 96, list.Columns[0].Width);

        ChangeDpi(form, dpi);
        Assert.Equal(150 * dpi / 96, list.Columns[0].Width);
    }));
}

[CollectionDefinition(nameof(DpiChangeTests), DisableParallelization = true)]
public class DpiChangeCollection;
