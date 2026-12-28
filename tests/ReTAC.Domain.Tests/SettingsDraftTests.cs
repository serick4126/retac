using ReTAC.App;
using ReTAC.App.Rendering;
using ReTAC.Domain.Commands;
using ReTAC.Domain.Keys;
using ReTAC.Domain.Listing;
using ReTAC.Domain.Navigation;
using ReTAC.Domain.Tools;

namespace ReTAC.Domain.Tests;

/// <summary>
/// INV-SETTINGS-DRAFT: 下書きは共有の実体から独立していて、確定（CommitTo）を呼ぶまでは
/// AppSettings・キーマップ・共有のクイックアクセスを変えない。浅いコピーが 1 つでも混ざると
/// 実機確認だけでは気づけないため、ここで自動テストとして押さえる（R-102-3）。
/// </summary>
public class SettingsDraftTests
{
    private static readonly KeyBinding EditorKey = new(Vk.Letter('E'));
    private static readonly KeyBinding SpareKey = new(Vk.Letter('Z'), Ctrl: true);

    private static (AppSettings Settings, KeyMap KeyMap, QuickAccessList QuickAccess) Baseline()
    {
        var settings = new AppSettings();
        var keyMap = settings.ToKeyMap();
        var quickAccess = new QuickAccessList(_ => null);
        quickAccess.Add(new QuickAccessEntry("仕事", @"D:\work"));
        quickAccess.Add(new QuickAccessEntry("エディタ", new ToolTarget(DefaultExternalTools.EditorId).Serialize(), BookmarkKind.Command));
        return (settings, keyMap, quickAccess);
    }

    [Fact]
    public void 下書きのキー割り当てを変えても元のKeyMapは変わらない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        draft.KeyBindings[SpareKey] = new BuiltinTarget(CommandId.Rename);
        draft.KeyBindings[EditorKey] = null;

        Assert.Null(keyMap.Resolve(SpareKey));
        Assert.Equal(new ToolTarget(DefaultExternalTools.EditorId), keyMap.Resolve(EditorKey));
    }

    [Fact]
    public void 下書きで外部ツールを編集してもAppSettingsのExternalToolsは変わらない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var originalTools = settings.ExternalTools;
        var originalFirst = originalTools[0];
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        // 追加
        draft.ExternalTools = [.. draft.ExternalTools, new ExternalTool { Id = 99, Name = "追加" }];
        // 変更（record なので with で別インスタンスになる）
        draft.ExternalTools = [.. draft.ExternalTools.Select(t => t.Id == DefaultExternalTools.EditorId ? t with { Name = "改名" } : t)];
        // 削除
        draft.RemoveTool(DefaultExternalTools.ViewerId);

        Assert.Same(originalTools, settings.ExternalTools);
        Assert.Equal("テキスト エディタ", originalFirst.Name);
        Assert.Equal(3, settings.ExternalTools.Count);
    }

    [Fact]
    public void 下書きのクイックアクセスを変えても共有の実体は変わらない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var originalCount = quickAccess.Items.Count;
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        draft.QuickAccess.Add(new QuickAccessEntry("新規", @"D:\new"));   // 追加
        draft.QuickAccess.RemoveAt(0);                                     // 削除
        draft.QuickAccess.Move(0, 1);                                      // 並べ替え
        draft.QuickAccess.ShowTitles = false;                              // 設定 1
        draft.QuickAccess.FixMissingAutomatically = true;                  // 設定 2

        Assert.Equal(originalCount, quickAccess.Items.Count);
        Assert.True(quickAccess.ShowTitles);
        Assert.False(quickAccess.FixMissingAutomatically);
        Assert.NotSame(draft.QuickAccess, quickAccess);
    }

    [Fact]
    public void 下書きでツールを削除すると下書きの中のキー割り当てとクイックアクセスだけ整理される()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        draft.RemoveTool(DefaultExternalTools.EditorId);

        // 下書きの中は整理される（F-01 / INV-TOOLTARGET-FK）
        Assert.Null(draft.KeyBindings[EditorKey]);
        Assert.DoesNotContain(draft.QuickAccess.Items, e => e.Kind == BookmarkKind.Command);
        Assert.Equal([DefaultExternalTools.EditorId], draft.RemovedToolIds);

        // 共有の側は変わらない
        Assert.Equal(new ToolTarget(DefaultExternalTools.EditorId), keyMap.Resolve(EditorKey));
        Assert.Contains(quickAccess.Items, e => e.Kind == BookmarkKind.Command);
    }

    [Fact]
    public void 動作環境配色表示するドライブを下書きで変えてもAppSettingsはApplySettingsまで変わらない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        draft.Resident = !settings.Resident;
        draft.StartMinimized = !settings.StartMinimized;
        draft.KeepLastFolder = !settings.KeepLastFolder;
        draft.Theme = Theme.Default with { FontSize = 20f };
        draft.HiddenDrives = ['D'];
        draft.ShowDesktopButton = !settings.ShowDesktopButton;

        Assert.False(settings.Resident);
        Assert.False(settings.StartMinimized);
        Assert.True(settings.KeepLastFolder);
        Assert.Equal(16f, settings.ToTheme().FontSize);
        Assert.Empty(settings.HiddenDrives);
        Assert.True(settings.ShowDesktopButton);
    }

    /// <summary>R-40: 設定ファイルが無いとき・欄が無いときは常駐しない（2026-09-29 利用者の決定）</summary>
    [Fact]
    public void 常駐の既定はしない()
    {
        Assert.False(new AppSettings().Resident);
        Assert.False(new SettingsDraft().Resident);
    }

    private static ExternalTool PromptTool(string? last) => new()
    {
        Id = 50, Name = "入力", Prompt = new PromptDefinition { RememberLast = true, Items = [new PromptItem { Id = 1, Label = "値", LastText = last }] },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 開いている間に別のウィンドウで足したクイックアクセスは確定しても消えない(bool editedInDialog)
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);
        var added = new QuickAccessEntry("別窓", @"D:\other-window");
        quickAccess.Add(added);
        quickAccess.RemoveAt(0);   // 別のウィンドウで消した項目は戻さない
        if (editedInDialog) draft.QuickAccess.Add(new QuickAccessEntry("画面", @"D:\dialog"));

        draft.CommitTo(settings, quickAccess);

        Assert.Contains(added, quickAccess.Items);
        Assert.DoesNotContain(quickAccess.Items, e => e.Title == "仕事");
        Assert.Equal(editedInDialog, quickAccess.Items.Any(e => e.Title == "画面"));
    }

    [Fact]
    public void 消したツールを指す登録は_別のウィンドウで足したものも外す()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);
        quickAccess.Add(new QuickAccessEntry("ビュー", new ToolTarget(DefaultExternalTools.ViewerId).Serialize(), BookmarkKind.Command));

        draft.RemoveTool(DefaultExternalTools.ViewerId);
        draft.CommitTo(settings, quickAccess);

        Assert.DoesNotContain(quickAccess.Items, e => e.Title == "ビュー");
    }

    [Fact]
    public void 適用の後に別のウィンドウで変えた分も次の確定で消えない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);
        draft.QuickAccess.Add(new QuickAccessEntry("画面", @"D:\dialog"));
        draft.FileViews = draft.FileViews with { Common = draft.FileViews.Common with { ShowOverlays = false } };
        draft.CommitTo(settings, quickAccess);   // 適用

        var added = new QuickAccessEntry("後から", @"D:\later");
        quickAccess.Add(added);
        quickAccess.FixMissingAutomatically = true;
        settings.FileViews = settings.FileViews with { Common = settings.FileViews.Common with { ShowOverlays = true } };
        draft.CommitTo(settings, quickAccess);   // 何も変えずに OK

        Assert.Contains(added, quickAccess.Items);
        Assert.True(quickAccess.FixMissingAutomatically);
        Assert.True(settings.FileViews.Common.ShowOverlays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 開いている間に変わった外部ツールの前回の値は確定しても残る(bool definitionEdited)
    {
        var (settings, keyMap, quickAccess) = Baseline();
        settings.ExternalTools = [PromptTool(null)];
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);
        settings.ExternalTools = [PromptTool("前回")];   // ツールを実行すると変わる
        draft.ExternalTools = [draft.ExternalTools[0] with { Name = "改名" }];
        if (definitionEdited)
            draft.ExternalTools = [draft.ExternalTools[0] with { Prompt = PromptTool(null).Prompt! with { Title = "直した" } }];

        draft.CommitTo(settings, quickAccess);

        var tool = Assert.Single(settings.ExternalTools);
        Assert.Equal("改名", tool.Name);
        // 定義を画面で直したツールは画面のもの。直していなければ今の前回の値
        Assert.Equal(definitionEdited ? null : "前回", tool.Prompt!.Items[0].LastText);
    }

    [Fact]
    public void ToolsChangedは一覧を差し替えるたびに上がる()
    {
        var draft = new SettingsDraft();
        var raised = 0;
        draft.ToolsChanged += (_, _) => raised++;

        draft.ExternalTools = [new ExternalTool { Id = 1, Name = "x" }];

        Assert.Equal(1, raised);
    }

    [Fact]
    public void CommitToは各項目をAppSettingsへ書き写す()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        draft.Resident = true;
        draft.Theme = Theme.Default with { FontSize = 20f };
        draft.HiddenDrives = ['D'];
        draft.ShowDesktopButton = false;
        draft.QuickAccess.ShowTitles = false;

        draft.CommitTo(settings, quickAccess);

        Assert.True(settings.Resident);
        Assert.Equal(20f, settings.ToTheme().FontSize);
        Assert.Equal(['D'], settings.ToHiddenDrives());
        Assert.False(settings.ShowDesktopButton);
        Assert.False(quickAccess.ShowTitles);
    }

    [Fact]
    public void CommitToはQuickAccessListの実体を差し替えず中身だけ入れ替える()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);
        draft.QuickAccess.RemoveAt(0);

        draft.CommitTo(settings, quickAccess);

        Assert.Single(quickAccess.Items);   // ReplaceAll で中身だけ変わる
    }

    [Fact]
    public void CommitToは消したツールを指すブックマークも外す()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        // B-22 の初期のブックマークと混ざらないよう、この項目だけの状態にする
        settings.Bookmarks.Bar.Clear();
        settings.Bookmarks.Bar.Add(new Bookmark("エディタ起動", BookmarkKind.Command,
            new ToolTarget(DefaultExternalTools.EditorId).Serialize()));
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        draft.RemoveTool(DefaultExternalTools.EditorId);
        draft.CommitTo(settings, quickAccess);

        Assert.Empty(settings.Bookmarks.Bar);
    }

    [Fact]
    public void CommitToは存在しないツールを指すキー割り当てを保存しない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        // ExternalTools のセッターを経由しない直接編集（インポート等を想定）で、
        // 存在しないツールを指す割り当てを紛れ込ませる（INV-TOOLTARGET-FK）
        draft.KeyBindings[EditorKey] = new ToolTarget(9999);

        draft.CommitTo(settings, quickAccess);

        // ToKeyMap は読み込み時に自分でも同じ掃除をするので、CommitTo 自体が落としたかは
        // 生の KeyBindings（JSON に書く辞書）の値を見ないと確かめられない
        Assert.DoesNotContain(settings.KeyBindings.Values, v => v == new ToolTarget(9999).Serialize());
        Assert.Null(settings.ToKeyMap().Resolve(EditorKey));
    }

    [Fact]
    public void CommitToはツールと割り当てが変わったときだけ変化を伝える()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);

        var unchanged = draft.CommitTo(settings, quickAccess);
        Assert.False(unchanged.ExternalToolsChanged);
        Assert.False(unchanged.KeyBindingsChanged);

        draft.RemoveTool(DefaultExternalTools.ViewerId);
        draft.KeyBindings[SpareKey] = new BuiltinTarget(CommandId.Rename);
        var changed = draft.CommitTo(settings, quickAccess);
        Assert.True(changed.ExternalToolsChanged);
        Assert.True(changed.KeyBindingsChanged);
    }

    [Fact]
    public void ファイルビューの設定は確定するまで共有の設定を変えない()
    {
        var settings = new AppSettings();
        var draft = SettingsDraft.From(settings, settings.ToKeyMap(), settings.ToTheme(), settings.ToQuickAccess());
        draft.FileViews = draft.FileViews with { List = draft.FileViews.List with { InPanelDragDrop = true } };
        Assert.False(settings.FileViews.List.InPanelDragDrop);
        draft.CommitTo(settings, settings.ToQuickAccess());
        Assert.True(settings.FileViews.List.InPanelDragDrop);
    }

    [Fact]
    public void 開いている間に別のウィンドウの見出しで変えた列は確定しても消えない()
    {
        var (settings, keyMap, quickAccess) = Baseline();
        var draft = SettingsDraft.From(settings, keyMap, Theme.Default, quickAccess);
        // 別のウィンドウの見出しで種類の列を隠した（共有の設定を直接書き換える）
        settings.FileViews = settings.FileViews with
        {
            Details = settings.FileViews.Details with
            {
                Columns = settings.FileViews.Details.Columns.Select(c => c.Column == DetailsColumn.Type ? c with { Visible = false } : c).ToList(),
            },
        };
        // 設定画面ではほかの項目だけ変える
        draft.FileViews = draft.FileViews with { List = draft.FileViews.List with { InPanelDragDrop = true } };

        draft.CommitTo(settings, quickAccess);

        Assert.True(settings.FileViews.List.InPanelDragDrop);
        Assert.False(settings.FileViews.Details.Columns.Single(c => c.Column == DetailsColumn.Type).Visible);
    }
}
