using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows.Forms;
using ReTAC.Domain.Commands;
using ReTAC.Domain.Entries;
using ReTAC.Domain.FileOps;
using ReTAC.Domain.Formatting;
using ReTAC.Domain.Keys;
using ReTAC.Domain.Listing;
using ReTAC.Domain.Navigation;
using Selection = ReTAC.Domain.Selection;
using ReTAC.Domain.Tools;
using ReTAC.Shell;
using SortOrder = ReTAC.Domain.Listing.SortOrder;
using Keys = System.Windows.Forms.Keys;

namespace ReTAC.App;

public sealed class MainForm : Form, IBookmarkHost
{
    private readonly FileListView _list = new() { Dock = DockStyle.Fill };
    private readonly DriveBar _driveBar = new();
    private readonly StatusBar _statusBar = new();
    private KeyMap _keyMap;
    private MenuStrip _menu;
    private readonly AppSettings _settings;
    private readonly FolderHistory _history;
    private readonly QuickAccessList _quickAccess;
    private readonly FileTypeFilter _fileTypes;
    /// <summary>`X` の入力欄が持つ実行履歴（16.10 節）。フォルダ履歴とは別物。</summary>
    private readonly List<string> _commandHistory = [];
    // R-67 / N-01: カレントフォルダ直下だけを監視する。WatchCurrentFolder が背景で作り、移るたびに作り直す
    private FileSystemWatcher? _watcher;
    /// <summary>最後に出した監視の要求の番号。背景で作り終えた監視が古ければ使わずに捨てる。</summary>
    private int _watchGeneration;
    // 連続した通知をまとめる。1 件ごとに開き直すと大量コピー中に描画が追いつかない
    private readonly System.Windows.Forms.Timer _autoRefresh = new() { Interval = 300 };
    private SortOrder _sortOrder;
    private string _currentFolder = "";
    /// <summary>
    /// R-77: このウィンドウでドライブバーを出しているか。_driveBar.Visible は親のフォームが
    /// 表示されていないと false を返すので、状態の判断には使わない。
    /// </summary>
    private bool _driveBarShown;
    // RebuildMenu（キー割り当ての変更）がメニュー全体を作り直すたびに差し替える。readonly にはできない
    private ToolStripMenuItem _driveBarMenuItem;
    /// <summary>R-89: このウィンドウでブックマークバーを出しているか（_driveBarShown と同じ理由でフィールドで持つ）。</summary>
    private bool _bookmarkBarShown;
    private ToolStripMenuItem _bookmarkBarMenuItem;
    /// <summary>
    /// R-107: `B` でバーへフォーカスしている間だけ true。File/Command のブックマークは実行しても
    /// フォーカスを自分では動かさないので、ここが立っていたら実行後にファイルリストへ戻す
    /// （利用者の実機確認により、Space のときだけは戻さずバーに留める。BarButton.IsSpaceActivation で見分ける。
    /// 親フォルダに戻る等を Space で連打できるようにするため）。
    /// バーが実際にフォーカスを失ったら（Esc・他の操作）LostFocus で必ず false に戻るので、立ったままにはならない。
    /// </summary>
    private bool _bookmarkBarKeyboard;
    /// <summary>R-96-2: このウィンドウで左パネルを出しているか。設定はコンストラクタで一度読むだけで、
    /// 以後は他ウィンドウの変更を読まない（表示ビューは _leftPanel.ViewKind、幅は _centralDisplay が持つ）。</summary>
    private bool _leftPanelShown;
    private LeftPanelMenuItems _leftPanelMenuItems;
    private readonly BookmarkBar _bookmarkBar = new();
    /// <summary>R-89 / R-90 / R-91: バー・ブックマークメニュー・展開表示で共通の項目の組み立て。</summary>
    private readonly BookmarkItems _bookmarkItems;
    /// <summary>R-86: このウィンドウでアドレスバーを出しているか（_driveBarShown と同じ理由でフィールドで持つ）。</summary>
    private bool _addressBarShown;
    private ToolStripMenuItem _addressBarMenuItem;
    private readonly AddressBar _addressBar;
    /// <summary>R-86: ドライブバーとアドレスバーの 1 行。</summary>
    private readonly TopRow _topRow;
    /// <summary>R-40: 常駐中は終了操作で最小化するだけにする。完全終了だけがプロセスを終わらせる。</summary>
    private bool _fullExit;
    /// <summary>R-84: 実行中のコマンドの記録。コマンドの外（元に戻す処理を含む）では null で、何も集めない。</summary>
    private UndoRecorder? _recorder;
    /// <summary>R-75-2: マウスボタン3/4/5 を窓全体で受ける。解除は FormClosed で行う。</summary>
    private readonly MouseButtonFilter _mouseButtons;
    /// <summary>R-80: ステータスバーの一段上。検索中だけ出す。</summary>
    private readonly IncrementalSearchBar _search;
    private readonly FileDisplayPanel _fileDisplay;
    /// <summary>R-95: 左右に分かれるのは上部バーとステータスバーの間だけ。</summary>
    private readonly CentralDisplayArea _centralDisplay;
    private readonly LeftPanel _leftPanel = new();
    private readonly DriveTreeView _driveTree = new(NameSpaceTreeRootKind.Drive);
    private readonly DriveTreeView _desktopTree = new(NameSpaceTreeRootKind.Desktop);
    // R-96: Phase 10.2 で中身を持つのは 2 つのツリーだけ。残り2ビューは案内だけの控え
    private readonly BookmarkTreeView _bookmarksView;
    private readonly PreviewView _previewView = new();
    /// <summary>R-97-3: ツリーのキー経由でコマンドを実行している間だけ、そのツリーの選択を対象にする
    /// (CommandTargets)。それ以外は null で、ファイル表示パネルの対象(_list.State)を使う。</summary>
    private DriveTreeView? _treeCommandTarget;

    /// <summary>通常表示だったときのクライアント領域。最小化中に保存しても潰れないようにするため。</summary>
    private Size _normalClientSize;

    public MainForm(Size? clientSize = null, AppSettings? settings = null)
    {
        _settings = settings ?? new AppSettings();
        _search = new IncrementalSearchBar(_list);
        _fileDisplay = new FileDisplayPanel(_list, _search);
        _centralDisplay = new CentralDisplayArea(_fileDisplay, _settings.LeftPanelWidth);
        _keyMap = _settings.ToKeyMap();
        _leftPanel.SetKeyMap(_keyMap);
        _history = _settings.ToFolderHistory();
        _quickAccess = QuickAccessHost.For(_settings);   // Q12: 全ウィンドウで 1 つ
        _addressBar = new AddressBar(_history, _quickAccess, ((IBookmarkHost)this).Enumerate);
        _topRow = new TopRow(_driveBar, _addressBar);
        _bookmarkItems = new BookmarkItems(this, this);
        _bookmarksView = new BookmarkTreeView(_bookmarkItems, _settings.ExpandedBookmarkGroupIds);
        // R-98: 展開状態は最後に変えたウィンドウのものを、次のウィンドウと次回起動の既定として保存する（R-96-2）
        _bookmarksView.ExpandedGroupsChanged += (_, _) =>
        {
            _settings.ExpandedBookmarkGroupIds = [.. _bookmarksView.ExpandedGroupIds];
            SaveSettings();
        };
        _bookmarksView.FocusFileViewRequested += (_, _) => _list.Focus();
        _bookmarksView.CommandKeyRequested += (_, e) => e.Handled = ExecuteBookmarkViewKey(e);
        _bookmarksView.ContextMenuRequested += (bookmark, into, screen) => ShowBookmarkMenu(bookmark, into, screen, onBar: false, closing: null);
        // 行の高さは DPI・フォントで変わる。上部の行が高さを決め直したら、ブックマークバーも揃える
        _topRow.SizeChanged += (_, _) => _bookmarkBar.SetRowHeight(_topRow.RowHeight, _topRow.SideMargin);
        _fileTypes = _settings.ToFileTypeFilter();
        _sortOrder = _settings.ToSortOrder();
        // R-97-2: ツリーのマウス確定はフォーカスを動かさない。Enter は FocusFileViewRequested 側でリストへ戻す
        _driveTree.FolderCommitted += (_, path) => _ = OpenFolderAsync(path, keepFocus: true, fromTree: true);
        _desktopTree.FolderCommitted += (_, path) => _ = OpenFolderAsync(path, keepFocus: true, fromTree: true);
        // R-97: パスを持たない項目を確定してもファイル表示パネルは動かさず、案内だけ出す
        _driveTree.NoPathItemCommitted += (_, _) => _statusBar.ShowMessage(NoPathItemMessage);
        _desktopTree.NoPathItemCommitted += (_, _) => _statusBar.ShowMessage(NoPathItemMessage);
        // R-97-3: ReTAC の割り当てを優先する。既存の OnCommandKey をそのまま通す（ツリー専用の分岐は持たない）
        _driveTree.CommandKeyRequested += (_, e) => e.Handled = ExecuteTreeCommandKey(_driveTree, e.KeyData);
        _desktopTree.CommandKeyRequested += (_, e) => e.Handled = ExecuteTreeCommandKey(_desktopTree, e.KeyData);
        // R-97-3: 右クリックは実フォルダだけシェルメニューの対象(パスが無ければ Path イベントが来ない)。開くだけでは移動しない
        // R-97-3 / §9: ツリーへのドロップも既存の宛先入り転送ダイアログ(TransferDropped)を必ず通す（INV-TREE-DROP-VIA-DIALOG）。
        // R-111-2: 右ボタンでも、メニューの後に同じダイアログを通す
        _driveTree.FilesDropped += (_, e) =>
        {
            if (e.Virtual is { } items) AcceptVirtualDrop(DropReceptacle.DriveTree, items, e.Destination, e.AllowedEffect);   // R-146-1
            else AcceptDrop(DropReceptacle.DriveTree, e.Files, e.Destination, e.AllowedEffect, e.Ctrl, e.Shift);
        };
        _desktopTree.FilesDropped += (_, e) =>
        {
            if (e.Virtual is { } items) AcceptVirtualDrop(DropReceptacle.DesktopTree, items, e.Destination, e.AllowedEffect);   // R-146-1
            else AcceptDrop(DropReceptacle.DesktopTree, e.Files, e.Destination, e.AllowedEffect, e.Ctrl, e.Shift);
        };
        // R-96-2: 上端の選択欄もメニューと同じ入口を通す（表示・保存・ラジオ印の反映を 1 か所にする）
        _leftPanel.ViewRequested += (_, kind) => ExecuteLeftPanelCommand(LeftPanel.CommandOf(kind), fromSelector: true);

        Text = "ReTAC";
        // H-14: Form の既定アイコンは exe のアイコンではないので、埋め込んだ .ico を明示的に渡す
        using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("ReTAC.App.retac.ico"))
        {
            if (s is not null) Icon = new Icon(s);
        }
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = clientSize ?? new Size(_settings.WindowWidth, _settings.WindowHeight);
        // R-60-3: 左や上に置いたモニターでは座標が負になるので、正負では判定しない。-1, -1 は未保存の印。
        // 外したモニターの上だった場合は、どの画面にも掛からないので中央に出す
        var saved = new Point(_settings.WindowX, _settings.WindowY);
        if (clientSize is null && saved != new Point(-1, -1)
            && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(saved, ClientSize))))
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(_settings.WindowX, _settings.WindowY);
        }
        // R-95 / R-100: 左右の内容は中央表示領域へ閉じ込め、上下のバーは全幅のままにする。
        Controls.Add(_centralDisplay);
        Controls.Add(_topRow);
        Controls.Add(_bookmarkBar);
        Controls.Add(_statusBar);
        _statusBar.QueueClicked += (_, _) => ShowToolQueue();
        // Dock.Top は後から足した方が上に来る。メニューはドライブバーより上
        _driveBarShown = _settings.ShowDriveBar;
        _addressBarShown = _settings.ShowAddressBar;
        _bookmarkBarShown = _settings.ShowBookmarkBar;
        // R-96-2: ここで一度だけ設定から写す。CreateMenu がラジオ印を _leftPanel.ViewKind から決めるので先に合わせる
        _leftPanelShown = _settings.ShowLeftPanel;
        _leftPanel.ShowView(_settings.LeftPanelView, LeftPanelViewControl(_settings.LeftPanelView));
        CreateMenu();
        RebuildBookmarkBar();
        _builtDpi = DeviceDpi;
        _bookmarkBar.Visible = _bookmarkBarShown;
        ApplyTopRow();   // ArrangeDocks が _menu を並べるので、メニューを足した後
        if (_leftPanelShown) _centralDisplay.ShowLeft(_leftPanel);

        _list.EntryActivated += (_, entry) => OnActivated(entry);
        _list.ParentRequested += (_, _) => GoParent();
        _list.CursorMoved += (_, _) =>
        {
            RefreshStatus();
            // R-99 / Q31: クリックで決めたときはすぐ、キーボードで動かしたときは止まってから読む
            if (PreviewVisible) _previewView.SetTarget(PreviewTarget.Of(_list.State.Cursor), immediate: MouseButtons != MouseButtons.None);
        };
        _previewView.FocusFileViewRequested += (_, _) => _list.Focus();
        _list.MarksChanged += (_, _) => RefreshStatus();
        _list.Theme = _settings.ToScreenTheme(Program.StartupColorMode, Program.StartupOs);   // 5-1 節・R-108
        ApplyLeftPanelFont(_list.Theme);                         // R-101: 左パネルは一覧とは別のフォント
        _driveBar.SetVisibility(_settings.ToHiddenDrives(), _settings.ShowDesktopButton);   // 16.7 節
        ApplyView();   // R-110 / R-112
        _list.ViewModeWheel += (_, notches) => SetViewMode(FileViewModes.Step(_settings.ViewMode, notches));
        _list.HeaderClicked += (_, column) => { if (HeaderSort.Click(_sortOrder, column) is { } order) ApplySortOrder(order); };
        // R-114 / V6: 列幅と列の表示はアプリ全体で 1 つ。変えたら保存して全ウィンドウへ当てる
        _list.ColumnWidthChanged += (_, change) => ChangeColumnWidths(widths =>
        {
            if (change.Width is { } width) widths[change.Key] = width; else widths.Remove(change.Key);
        });
        _list.ColumnWidthsReset += (_, _) => ChangeColumnWidths(widths => widths.Clear());
        _list.ColumnVisibilityChanged += (_, change) => ChangeFileViews(views => views with
        {
            Details = views.Details with
            {
                Columns = views.Details.Columns.Select(c => c.Column == change.Column ? c with { Visible = change.Visible } : c).ToList(),
            },
        });
        _list.CommandKey += (_, e) => OnCommandKey(e);
        _list.RightClicked += (_, click) => OnRightClick(click);
        // Step5: 左パネルが表示中のときだけ往復する。非表示なら CentralDisplayArea.LeftPanelVisible が false のまま何もしない
        _list.FocusLeftPanelRequested += (_, _) => { if (_centralDisplay.LeftPanelVisible) _leftPanel.CurrentView.Focus(); };
        _driveTree.FocusFileViewRequested += (_, _) => _list.Focus();
        _desktopTree.FocusFileViewRequested += (_, _) => _list.Focus();
        // R-96-2 / R-66: 利用者が境界を動かしたときだけ上がる。狭い窓による一時縮小はここへ来ない
        _centralDisplay.LeftWidthChanged += (_, logical) => { _settings.LeftPanelWidth = logical; SaveSettings(); };
        // R-39-3 の「明示的なドライブ変更」。相対移動とは別経路
        _driveBar.PathSelected += (_, path) => OnDriveChosen(path);
        _driveBar.Cancelled += (_, _) => _list.Focus();
        // R-107: Esc でバーを離れる動きは ToolStrip 自身が持つ（TabStop=false の間、フォーカスを渡す前の
        // コントロールへ自動で戻す）。ここではマウスでボタンを実行した場合に備えてフラグだけ管理する
        _bookmarkBar.LostFocus += (_, _) => _bookmarkBarKeyboard = false;
        // R-32-3: subst は WM_DEVICECHANGE を出さないので、前面に戻ったときにも確かめる
        Activated += (_, _) => _driveBar.RefreshDrives();
        // 入りきらないドライブは既存のモーダルから選ぶ。マウスで押したので「»」の直下に出す
        _driveBar.OverflowClicked += (_, at) => SelectDriveInModal(at);
        _addressBar.JumpRequested += (_, e) => OnAddressJump(e.Text, e.Explorer);
        _addressBar.Cancelled += (_, _) => _list.Focus();
        _addressBar.IconClicked += (_, _) => OpenInExplorer(_currentFolder);
        _addressBar.CopyPathRequested += (_, path) => ClipboardNotice.CopyText(path, TryClipboard, ShowStatusMessage);   // R-146
        _addressBar.OpenInNewWindowRequested += (_, folder) => BeginInvoke(() => OpenInNewWindow(folder));   // R-141
        _addressBar.FilesDropped += (_, drop) => AcceptDrop(DropReceptacle.AddressBar, drop.Files, drop.Destination, drop.Allowed, drop.Ctrl, drop.Shift);
        // ドライブのボタンの右クリックはリストの項目と同じ扱い。移動はしない
        _driveBar.RightClicked += (_, click) => ShowShellContextMenu([click.Path], click.ScreenPoint, offerNewWindow: true);   // R-141: 常に出す
        // R-65 ②③: 落とされたファイルの転送はどちらも同じ経路を通す
        _list.FilesDropped += (_, drop) => AcceptDrop(DropReceptacle.FileList, drop.Files, drop.Destination, drop.Allowed, drop.Ctrl, drop.Shift);
        _driveBar.FilesDropped += (_, drop) => AcceptDrop(DropReceptacle.DriveBar, drop.Files, drop.Path, drop.Allowed, drop.Ctrl, drop.Shift);
        // R-146-1: 書庫の中など、パスを持たない項目。既存のパスの経路とは別の入口を通す
        _list.VirtualDropped += (_, drop) => AcceptVirtualDrop(DropReceptacle.FileList, drop.Items, drop.Destination, drop.Allowed);
        _driveBar.VirtualDropped += (_, drop) => AcceptVirtualDrop(DropReceptacle.DriveBar, drop.Items, drop.Destination, drop.Allowed);
        _addressBar.VirtualDropped += (_, drop) => AcceptVirtualDrop(DropReceptacle.AddressBar, drop.Items, drop.Destination, drop.Allowed);

        _autoRefresh.Tick += (_, _) =>
        {
            // モーダルダイアログの表示中は触らない。
            // R-8: ShowDialog は Win32 の EnableWindow で無効化するだけで、
            // Control.Enabled は true のまま。ウィンドウの状態を直接見る。
            // ここで Stop しないのが要点。待たせるだけにして、閉じた後の Tick で反映する
            if (!IsWindowEnabled(Handle)) return;

            _autoRefresh.Stop();
            Reload();
        };

        _normalClientSize = ClientSize;
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Normal) _normalClientSize = ClientSize;
            UpdatePreview();   // R-99 / Q46: 最小化（常駐を含む）で解放し、戻したら今のカーソルから読み直す
        };

        // R-75-2: マウスボタン3/4/5 は一覧・ドライブバー・ステータスバーのどこで押しても効かせる
        _mouseButtons = new MouseButtonFilter(this, PressMouseButton);
        Application.AddMessageFilter(_mouseButtons);

        // F-05: キューはプロセスで 1 本。どのウィンドウのステータスバーとタスクバーにも出す
        ToolQueueHost.Queue.Changed += OnQueueChanged;
        // タスクバーのボタンはウィンドウを見せた後にできる。HandleCreated の時点では進行バーを付けられない
        Shown += (_, _) => RefreshQueueStatus();

        FormClosed += (_, _) =>
        {
            ToolQueueHost.Queue.Changed -= OnQueueChanged;
            Application.RemoveMessageFilter(_mouseButtons);
            StopWatching();
            _autoRefresh.Dispose();
            _driveTree.Dispose();
            _desktopTree.Dispose();
            _bookmarksView.Dispose();
            _previewView.Shutdown();
            _previewView.Dispose();

            // B-03: ループはどのウィンドウにも紐づいていない（Program.cs）。
            // 最後の 1 枚が閉じたらここでプロセスを終わらせる。
            // 自分自身が OpenForms から外れる順序に依存しないよう「他に居るか」で見る
            if (s_lastActive == this) s_lastActive = null;
            // R-142: 終わる途中の印。これ以降に届いた起動の要求は受け付けない（受けても、開いた窓が残らない）
            if (!Application.OpenForms.OfType<MainForm>().Any(f => f != this)) { IsExiting = true; Application.ExitThread(); }
        };

        FormClosing += (_, e) =>
        {
            // R-40: 常駐中は閉じずに最小化する。作業状態（とりわけマーク）を失わないため。
            // ただし最小化した状態でもう一度閉じられたら、それは本当に終わらせたいということ
            // （卓駆と同じ。タスクバーアイコンから「ウィンドウを閉じる」を 2 回）
            //
            // R-40-7 / B-03: 常駐して残るのは最後の 1 つだけ。ウィンドウが 2 つ以上あるうちは
            // 本当に閉じる。これが無いと「2 つになった後で 1 つに戻る経路」が
            // 「完全に終了」しか無くなる
            if (_settings.Resident && !_fullExit && e.CloseReason == CloseReason.UserClosing
                && WindowState != FormWindowState.Minimized
                && Application.OpenForms.OfType<MainForm>().Count() == 1)
            {
                e.Cancel = true;
                WindowState = FormWindowState.Minimized;   // R-40-5: タスクバーには残す
                return;
            }

            // K-5: 最後の 1 枚が本当に閉じる（プロセスが終わる）ときだけ確かめる。
            // 完全終了は QuitAllCommand で確認済み。Windows の終了は止めない
            if (!_fullExit && e.CloseReason != CloseReason.WindowsShutDown
                && Application.OpenForms.OfType<MainForm>().Count() == 1
                && !ConfirmQueueBeforeExit())
            {
                e.Cancel = true;
                return;
            }
            SaveSettings();
        };
    }

    /// <summary>
    /// 6 章: 応答しないドライブを待つ上限。止まっていた HDD は回り出すまで 10 秒前後かかることがあり、
    /// 5 秒では開けるフォルダに「応答しません」を出していた（実機指摘）。
    /// </summary>
    public static TimeSpan EnumerationTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public FileListView List => _list;
    public DriveBar DriveBar => _driveBar;
    public string CurrentFolder => _currentFolder;

    protected override void WndProc(ref Message m)
    {
        // R-109-3: アップデータからの終了依頼。返事はこのメッセージの中で返し、終了処理（K-5 の確認を含む）は後に回す。
        // ここで確認を出すと SendMessageTimeout に返事が返らず、アップデータを待たせる
        if (m.Msg == QuitForUpdateMessage && QuitForUpdateMessage != 0)
        {
            m.Result = s_quitGate.OnRequest(
                anyWindowDisabled: Application.OpenForms.OfType<MainForm>().Any(f => !IsWindowEnabled(f.Handle)),
                scheduleQuit: () => BeginInvoke(QuitForUpdate));
            return;
        }
        // R-109-3: 終了依頼の様子の問い合わせ。アップデータを閉じた後の見届けで、終わる途中か取りやめたかを答える
        if (m.Msg == QuitForUpdateStateMessage && QuitForUpdateStateMessage != 0)
        {
            m.Result = s_quitGate.OnStateQuery();
            return;
        }

        base.WndProc(ref m);
        // R-32-3: WM_DEVICECHANGE はトップレベルのウィンドウにだけ届く。子コントロールの DriveBar では受けられない。
        // 通知の中身は見ない。ドライブ文字が変わっていなければ RefreshDrives は何もしない
        const int WM_DEVICECHANGE = 0x0219, DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004;
        if (m.Msg == WM_DEVICECHANGE && (int)m.WParam is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE) _driveBar.RefreshDrives();
    }

    private void OnActivated(Entry entry)
    {
        // R-33-2 / R-39-3: 相対移動。ドライブをまたがない
        if (entry.IsParent) { GoParent(); return; }
        if (entry.Kind == EntryKind.Folder) { _ = OpenFolderAsync(entry.FullPath); return; }
        OpenWithAssociation(entry);
    }

    /// <summary>ファイルを開く（0x82DC）。シェルの関連付けに委ねる。</summary>
    private void OpenWithAssociation(Entry entry) => OpenWithAssociation(entry.FullPath);

    /// <summary>R-92: クイックアクセス・ブックマークのファイルも同じ経路で開く。</summary>
    private void OpenWithAssociation(string path)
    {
        try
        {
            // 秀丸などは 260 超のパスを開けない。8.3 名に落として渡す
            Process.Start(new ProcessStartInfo(ToolLauncher.TargetPath(path))
            {
                UseShellExecute = true,
                // R-54-2: 常にカレントフォルダ。260 超では 8.3 名に落ちる（ToolLauncher の注記）
                WorkingDirectory = ToolLauncher.WorkingDirectoryFor(_currentFolder),
            });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            // 6 章: エラーを提示し、ReTAC 本体は継続動作する
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>R-97: パスを持たない項目を確定したときの案内。</summary>
    private const string NoPathItemMessage = "この項目はツリーで展開できますが、ファイル表示パネルには表示できません";

    /// <summary>
    /// R-97-3: ツリーのキー入力を、既存の OnCommandKey(R-12 の 1 経路)へそのまま流す。
    /// 処理中だけ _treeCommandTarget を立てておき、ファイル操作・外部ツールの対象をこのツリーの
    /// 選択に差し替える(CommandTargets)。移動・履歴コマンドは元から _currentFolder/_history だけを
    /// 見ているので、ここを経由しても対象は変わらない。
    /// </summary>
    private bool ExecuteTreeCommandKey(DriveTreeView tree, Keys keyData)
    {
        _treeCommandTarget = tree;
        try
        {
            var args = new KeyEventArgs(keyData);
            OnCommandKey(args);
            return args.Handled;
        }
        finally { _treeCommandTarget = null; }
    }

    /// <summary>R-97-3: ツリーのキー経由で実行中なら、選択中の実フォルダ 1 件(無ければ対象なし)。
    /// そうでなければ null を返し、呼び出し側はファイル表示パネルの対象を使う。</summary>
    private IReadOnlyList<Entry>? TreeOverrideTargets() =>
        TreeCommandTarget.Resolve(_treeCommandTarget is not null, TreeFocusFolderEntry());

    private Entry? TreeFocusFolderEntry()
    {
        if (_treeCommandTarget?.SelectedFolder is not { } folder) return null;
        try
        {
            var info = new DirectoryInfo(folder);
            return Entry.ForFolder(info.FullName, info.Name, info.Attributes, info.LastWriteTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>R-97-3: ファイル操作・クリップボードの対象。ツリーのキー経由でなければ従来どおり _list.State。</summary>
    private IReadOnlyList<Entry> CommandTargets() => TreeOverrideTargets() ?? _list.State.EffectiveTarget();

    // ---- キーマップ経由のコマンド（R-12: 解決の経路はここ 1 つ） -----------

    private void OnCommandKey(KeyEventArgs e)
    {
        // 5-3 節の固定キー。キーマップでは変更できない
        switch (e.KeyCode)
        {
            // テンキー 1〜9 が A: 〜 I:（R-32。フォーカス位置に関係なく効く）
            case >= Keys.NumPad1 and <= Keys.NumPad9:
                e.Handled = GoDrive(e.KeyCode - Keys.NumPad0);
                return;
            // ¥（JIS では VK_OEM_5）でルートへ
            case Keys.Oem5 or Keys.OemBackslash:
                e.Handled = GoRoot();
                return;
            // R-25 / R-39: 修飾キーなしの BackSpace は親フォルダへ。ツリーから来たときも、R-97-3 のとおり
            // ツリーの選択ではなくファイル表示パネルの今のフォルダの親へ移る。ファイルリストと同じ判定を使う
            case Keys.Back when FixedKeys.IsGoParent((ushort)e.KeyCode, e.Shift, e.Control, e.Alt):
                e.Handled = GoParentCommand();
                return;
            // アプリケーションキー。マークがあればマーク集合、無ければカーソルの 1 件が対象。
            // R-97-3: ツリーから来たときは処理しない。NSTC 自身がツリーの選択項目にシェルメニューを出す
            case Keys.Apps when _treeCommandTarget is null:
                e.Handled = ShowShellContextMenu(_list.PointToScreen(_list.PopupAnchor()));
                return;
        }

        if (e.Control)
        {
            // R-25: Ctrl+C / X / V は標準の切り取り・コピー・貼り付け（T6-16）。キー割り当てでは変えられない
            switch (e.KeyCode)
            {
                case Keys.C: e.Handled = ClipboardPut(cut: false); return;
                case Keys.X: e.Handled = ClipboardPut(cut: true); return;
                case Keys.V: e.Handled = Recording(ClipboardPaste); return;
                // R-83: Ctrl+Z は元に戻す。Windows 全体で標準の編集キーなので割り当てでは変えられない
                case Keys.Z: e.Handled = UndoLast(); return;
            }
            // Ctrl+Shift・Ctrl+Alt の枠は無い（F-06）
            if (e.Shift || e.Alt) return;
        }
        else if (e.Alt)
        {
            return;
        }

        var binding = new KeyBinding((ushort)e.KeyCode, Shift: e.Shift && !e.Control, Ctrl: e.Control);
        if (_keyMap.Resolve(binding) is not { } target)
        {
            // 卓駆: Shift+英字でその頭文字の項目へ。キーマップに無いときだけ効く
            // R-97-3: ツリーから来たときは、未割り当ての Shift+英字をツリーの頭文字検索へ渡す（Handled にしない）
            if (!e.Control && e.Shift && e.KeyCode is >= Keys.A and <= Keys.Z && _treeCommandTarget is null) e.Handled = JumpToInitial((char)e.KeyCode);
            return;
        }
        e.Handled = Execute(target, e.KeyCode);
    }

    /// <summary>
    /// R-75-2: マウスボタンの押下。キーと同じく <see cref="KeyMap.Resolve"/> の 1 経路で解決する（R-12）。
    /// R-75: カーソルは動かさない。対象はキーを押したときと同じ（マークがあればマーク集合、
    /// 無ければカーソル位置の 1 件）。クリックした場所は対象の決定に使わない。
    /// </summary>
    /// <returns>割り当てがあって実行したら true。false ならメッセージをそのまま流す</returns>
    private bool PressMouseButton(ushort virtualKey)
    {
        if (_keyMap.Resolve(new KeyBinding(virtualKey)) is not { } target) return false;
        return Execute(target, (Keys)virtualKey);
    }

    /// <summary>R-82: 1 回のコマンドを 1 件の記録にする。入れ子になったら外側だけが積む。</summary>
    private bool Recording(Func<bool> command)
    {
        if (_recorder is not null) return command();
        _recorder = new UndoRecorder();
        try { return command(); }
        finally
        {
            _recorder.Commit(UndoHost.History);
            _recorder = null;
        }
    }

    /// <summary>
    /// R-82: 最新の記録を戻す。R-85: 変わった項目は戻さない。
    /// INV-UNDO-NO-DATA-LOSS: 消す方向はごみ箱へ送る。例外は空のフォルダの削除だけ。
    /// </summary>
    private bool UndoLast()
    {
        var history = UndoHost.History;
        if (history.Peek() is not { } record)
        {
            MessageBox.Show(this, "元に戻せる操作はありません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }

        var checkedItems = record.Items
            .Select(item => (Item: item, Problem: UndoCheck.Check(record.KindOf(item), item, UndoRecorder.Stamp, UndoRecorder.IsEmptyFolder)))
            .ToList();
        var ok = checkedItems.Where(c => c.Problem == UndoProblem.None).Select(c => c.Item).ToList();
        var bad = checkedItems.Where(c => c.Problem != UndoProblem.None).ToList();
        var title = UndoText.Describe(record);

        if (record.Items.Count > 0 && ok.Count == 0)
        {
            MessageBox.Show(this, $"{title}は、変わっているため元に戻せません。\n\n{Problems(bad)}",
                "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            history.Pop();   // 何度押しても戻せないので除く
            return true;
        }

        var text = $"{title}を元に戻しますか。\n\n{Plan(record, ok)}";
        if (bad.Count > 0)
            text += $"\n\n次の項目は変わっているため戻しません。\n{Problems(bad)}\n\n変わっていない {ok.Count} 件だけ戻しますか。";
        if (ok.Any(i => record.KindOf(i) == UndoKind.Move && i.Overwrote))
            text += "\n\n移動で上書きされた宛先のファイルは戻りません。";

        var answer = MessageBox.Show(this, text, "元に戻す",
            bad.Count > 0 ? MessageBoxButtons.YesNo : MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer is not (DialogResult.OK or DialogResult.Yes)) return true;

        // 実行の結果にかかわらず除く。失敗は OS のダイアログで知らされている
        history.Pop();

        foreach (var folder in record.RemovedFolders)
        {
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // _recorder は null のまま（戻す処理は記録しない）
        RunOperation(silentOverwrite: false, operation =>
        {
            // 実行した順の逆に戻す（ドロップのコピー → 移動は、移動 → コピー）
            foreach (var (kind, item) in record.Steps(ok))
            {
                switch (kind)
                {
                    case UndoKind.Rename:
                        operation.Rename(item.After, Path.GetFileName(item.Before!));
                        break;
                    case UndoKind.Move:
                        var parent = Path.GetDirectoryName(item.Before!)!;
                        Directory.CreateDirectory(parent);
                        var name = Path.GetFileName(item.Before!);
                        operation.Move(item.After, parent,
                            string.Equals(name, Path.GetFileName(item.After), StringComparison.Ordinal) ? null : name);
                        break;
                    default:
                        operation.Delete(item.After);   // コピー・作成はごみ箱へ
                        break;
                }
            }
        });

        // 作ったフォルダは、空になったものだけを深い順に消す
        foreach (var folder in record.CreatedFolders.Reverse())
        {
            try { if (UndoRecorder.IsEmptyFolder(folder)) Directory.Delete(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // マークは名前で引き継ぐ（既存の再表示の規則）。カーソルは動かさない
        Reload();
        return true;

        static string Problems(IEnumerable<(UndoItem Item, UndoProblem Problem)> items) =>
            Lines(items.Select(c => $"{Path.GetFileName(c.Item.After)}（{UndoText.Reason(c.Problem)}）"));

        static string Plan(UndoRecord record, IReadOnlyList<UndoItem> items)
        {
            var back = items.Where(i => record.KindOf(i) is UndoKind.Rename or UndoKind.Move).ToList();
            var trash = items.Except(back).ToList();
            var parts = new List<string>();
            if (back.Count > 0) parts.Add(Lines(back.Select(i => $"{i.After} → {i.Before}")));
            if (trash.Count > 0) parts.Add("ごみ箱へ送る項目:\n" + Lines(trash.Select(i => i.After)));
            return string.Join("\n\n", parts);
        }

        static string Lines(IEnumerable<string> lines)
        {
            var list = lines.ToList();
            var shown = string.Join("\n", list.Take(5));
            return list.Count > 5 ? $"{shown}\nほか {list.Count - 5} 件" : shown;
        }
    }

    /// <summary>F-06: キーやメニューが指す先を実行する。種類を足したらここに 1 行足す。</summary>
    private bool Execute(CommandTarget target, Keys key) => target switch
    {
        BuiltinTarget builtin => Execute(builtin.Command, key),
        ToolTarget tool => LaunchTool(tool.ToolId),
        _ => false,
    };

    private bool Execute(CommandId command, Keys key) => command switch
    {
        CommandId.GoRoot => GoRoot(),
        // 数字キー 1〜9 が A: 〜 I:（0x831F）
        CommandId.DriveByNumberKey => GoDrive(key - Keys.D0),
        // ドライブの選択（0x82F3）。表示中はバーにフォーカスを移し、非表示ならモーダルで選ばせる（R-77）。
        // 入りきらずに「»」があるときもモーダル。今のドライブが「»」の下に隠れていると、フォーカスが見えない
        CommandId.SelectDrive => _driveBarShown && !_driveBar.Clipped ? _driveBar.EnterKeyboardSelection(_currentFolder) : SelectDriveInModal(),
        CommandId.ToggleDriveBar => ToggleDriveBar(),
        CommandId.ToggleAddressBar => ToggleAddressBar(),
        CommandId.ToggleBookmarkBar => ToggleBookmarkBar(),
        CommandId.FocusBookmarkBar => FocusBookmarkBar(),
        CommandId.ShowDriveTree => ExecuteLeftPanelCommand(CommandId.ShowDriveTree),
        CommandId.ShowDesktopTree => ExecuteLeftPanelCommand(CommandId.ShowDesktopTree),
        CommandId.ShowBookmarksView => ExecuteLeftPanelCommand(CommandId.ShowBookmarksView),
        CommandId.ShowPreview => ExecuteLeftPanelCommand(CommandId.ShowPreview),
        CommandId.ToggleLeftPanel => ExecuteLeftPanelCommand(CommandId.ToggleLeftPanel),
        CommandId.BookmarkAddCurrentFolder => AddBookmark(BookmarkPath.ForRealPath(BookmarkKind.Folder, _currentFolder)),   // R-147
        CommandId.BookmarkAddCursorItem => AddBookmark(CursorBookmark()),
        CommandId.BookmarkManage => ShowBookmarkManager(),
        CommandId.FolderHistory => ShowFolderHistory(),
        CommandId.QuickAccess => ShowQuickAccess(),
        // R-87: 表示中はアドレスバーで編集を始め、非表示ならダイアログ（ドライブバーの R-77 と同じ考え方）
        CommandId.DirectJump => _addressBarShown ? _addressBar.BeginEdit() : DirectJumpInDialog(),
        CommandId.SortSettings => ShowSortSettings(),
        CommandId.FileTypeSettings => ShowFileTypeSettings(),
        CommandId.ShowPopupMenu => ShowCommandPopup(),
        CommandId.ExternalToolQueue => ShowToolQueue(),
        CommandId.OpenSettings => ShowSettings(SettingsPage.Environment),
        CommandId.ExternalToolSettings => ShowSettings(SettingsPage.ExternalTool),
        CommandId.EnvironmentSettings => ShowSettings(SettingsPage.Environment),
        CommandId.About => ShowAbout(),
        CommandId.OpenGitHub => OpenGitHub(),
        CommandId.CheckForUpdate => CheckForUpdate(),
        CommandId.ExportMacroBuildPrompt => ExportMacroBuildPrompt(),
        CommandId.CopyMacroBuildPrompt => CopyMacroBuildPrompt(),
        CommandId.ColorAndFontSettings => ShowSettings(SettingsPage.ColorFont),
        CommandId.KeyAssignSettings => ShowSettings(SettingsPage.KeyAssign),
        CommandId.VisibleDriveSettings => ShowSettings(SettingsPage.DriveVisibility),
        CommandId.FileViewSettings => ShowSettings(SettingsPage.FileView),
        _ when ViewModeCommands.Target(command) is { } mode => SetViewMode(mode),
        CommandId.RunCommandLine => RunCommandLine(),
        CommandId.CopyToFolder => Recording(() => Transfer(moving: false)),
        CommandId.MoveToFolder => Recording(() => Transfer(moving: true)),
        CommandId.Delete => DeleteTargets(),
        CommandId.Rename => Recording(RenameTargets),
        CommandId.ChangeAttributes => ChangeAttributes(),
        CommandId.CreateFolder => Recording(CreateFolder),
        CommandId.CreateShortcut => Recording(CreateShortcuts),
        CommandId.CopyFileName => ShowNameFormatPopup(),
        // R-15: ポップアップを経由せず 1 形式だけをキーに割り当てるための 3 つ
        CommandId.CopyFileNameWithPath => CopyNamesCommand(NameFormat.PathAndName),
        CommandId.CopyFileNameOnly => CopyNamesCommand(NameFormat.NameOnly),
        CommandId.CopyFileNameWithPathSlash => CopyNamesCommand(NameFormat.SlashPath),
        CommandId.MarkByWildcard => MarkByWildcard(),
        CommandId.ShowProperties => ShowProperties(),
        CommandId.ConcatFiles => Recording(ConcatFiles),
        CommandId.ClipboardCopy => ClipboardPut(cut: false),
        CommandId.ClipboardCut => ClipboardPut(cut: true),
        CommandId.ClipboardPaste => Recording(ClipboardPaste),
        CommandId.ToggleAllMarks => MarkCommand(state => state.ToggleAllMarks()),
        CommandId.InvertMarks => MarkCommand(state => state.InvertMarks()),
        CommandId.MarkBySameExtension => MarkCommand(state => state.MarkBySameExtension()),
        CommandId.GoParent => GoParentCommand(),
        CommandId.GoDesktop => GoDesktop(),
        CommandId.OpenFile => OpenCursor(),
        CommandId.Quit => QuitCommand(),
        CommandId.QuitAll => QuitAllCommand(),
        CommandId.NewWindow => NewWindowCommand(),
        CommandId.OpenCursorFolderInNewWindow => OpenCursorFolderInNewWindowCommand(),
        CommandId.ShowContextMenu => ShowShellContextMenu(_list.PointToScreen(_list.PopupAnchor())),
        CommandId.ShowFolderBackgroundMenu => ShowFolderBackgroundMenu(_list.PointToScreen(_list.PopupAnchor())),
        CommandId.Refresh => RefreshByHand(),
        CommandId.QuickAccessSettings => ShowSettings(SettingsPage.QuickAccess),
        CommandId.QuickAccessAdd => AddCurrentToQuickAccess(),
        CommandId.GoBack => GoHistory(_history.Step(-1, _currentFolder), record: false),
        CommandId.GoForward => GoHistory(_history.Step(1, _currentFolder), record: false),
        CommandId.IncrementalSearch => OpenIncrementalSearch(),
        CommandId.Undo => UndoLast(),
        _ => false,
    };

    /// <summary>R-80: 検索バーを出す。</summary>
    private bool OpenIncrementalSearch()
    {
        return _search.Open();
    }

    /// <summary>
    /// R-80 / R-86: Dock の外側・内側は追加した順ではなく、その時点の子の添字で決まる（添字が大きいほど外側）。
    /// 隠したまま作った部品は、表示のときに WinForms が並びを詰め替えることがある（検索バーが
    /// ステータスバーより外側へ移り、最下段に出ていた）。部品を出すたびにここで並びを決め直す。
    /// 上から メニュー → 上部の行 → ブックマークバー → 中央表示領域 → ステータスバー。
    /// </summary>
    private void ArrangeDocks()
    {
        Control[] order = [_centralDisplay, _bookmarkBar, _topRow, _menu, _statusBar];
        for (var i = 0; i < order.Length; i++) Controls.SetChildIndex(order[i], i);
    }

    /// <summary>`H`（0x82FD）。過去 16 回分をカーソル位置のポップアップに出す（N-06）。</summary>
    private bool ShowFolderHistory()
    {
        // 履歴には出ていったフォルダが積まれる。先頭は「さっきまでいた場所」
        var items = _history.Recent
            .Select(path => (path, (Action)(() => GoHistory(path))))
            .ToList();

        // 卓駆はこのポップアップにだけ「履歴のクリア」を置いている
        NumberedPopup.Show(_list, _list.PopupAnchor(), items, "（履歴がありません）",
            footer: [("履歴のクリア(&E)", () => _history.Clear())]);
        return true;
    }

    /// <summary>「フォルダ ＞ フォルダ履歴」サブメニュー（R-104-1）。新しい順・最大 16 件（FolderHistory.Capacity）。</summary>
    private IReadOnlyList<ToolStripItem> FolderHistoryMenuItems()
    {
        if (_history.Recent.Count == 0)
            return [new ToolStripMenuItem("（履歴なし）") { Enabled = false }];

        return _history.Recent.Select(path =>
        {
            var item = new ToolStripMenuItem(path.Replace("&", "&&"));
            item.Click += (_, _) => GoHistory(path);
            return item;
        }).ToList();
    }

    /// <summary>ソートの設定（`S` / 0x8300）。選び直したら並べ直して即座に反映する。</summary>
    private bool ShowSortSettings()
    {
        using var dialog = new SortDialog(_sortOrder);
        if (dialog.ShowDialog(this) != DialogResult.OK) return true;
        return ApplySortOrder(dialog.Result);
    }

    /// <summary>ソートの設定ダイアログの OK と、並べ替えサブメニューのラジオが共有する反映処理（R-104-1）。</summary>
    private bool ApplySortOrder(SortOrder order)
    {
        _sortOrder = order;
        SaveSettings();   // V-13: 設定画面の変更はその場で JSON に落とす（異常終了で失わない）
        ApplyView();      // R-114: 見出しの ▲▼ を今のソートに合わせる（ソートはウィンドウごと）
        return Reload(revealCursor: true);   // R-123: 並べ替えたあとは、カーソルの項目を見せる（今までの動作のまま）
    }

    /// <summary>
    /// R-112-4 / INV-VIEWMODE-APP-WIDE: 表示モードを変える唯一の処理。「表示」メニュー・モードごとのコマンド・Ctrl+ホイールがここを通る。
    /// 全ウィンドウへ即時に当てて保存する（V-07）。同じモードなら何もしない（保存もしない）。
    /// </summary>
    internal bool SetViewMode(FileViewMode mode)
    {
        mode = FileViewModes.Normalize(mode);
        if (mode == _settings.ViewMode) return true;
        _settings.ViewMode = mode;
        ApplyViewToAll();
        ApplyView();   // テストなどで OpenForms に載っていないとき
        SaveSettings();
        return true;
    }

    /// <summary>今の表示モード・系統の設定・列幅・ソートをファイルリストへ当てる。</summary>
    private void ApplyView() => _list.SetView(_settings.ViewMode, _settings.FileViews, _settings.DetailsColumnWidths, _sortOrder);

    private void ChangeColumnWidths(Action<Dictionary<string, int?>> change)
    {
        var widths = new Dictionary<string, int?>(_settings.DetailsColumnWidths);
        change(widths);
        _settings.DetailsColumnWidths = Domain.Listing.DetailsColumnWidths.Normalize(widths);
        ApplyViewToAll();
        ApplyView();
        SaveSettings();
    }

    private void ChangeFileViews(Func<FileViewSettings, FileViewSettings> change)
    {
        _settings.FileViews = change(_settings.FileViews);
        ApplyViewToAll();
        ApplyView();
        SaveSettings();
    }

    private static void ApplyViewToAll()
    {
        foreach (var window in Application.OpenForms.OfType<MainForm>().ToList()) window.ApplyView();
    }

    internal FileListView FileList => _list;

    /// <summary>「表示 ＞ 並べ替え」サブメニュー（R-104-1）。開くたびに今の設定でラジオの印を作り直す。</summary>
    private IReadOnlyList<ToolStripItem> SortMenuItems()
    {
        // ソートキー 5 個と並べ方 4 個は 2 つのグループだが、同じサブメニューに入るので
        // RadioToolStripMenuItem からは 1 つの Owner を共有する（グループをまたいで排他を掛けてしまう）。
        // 実害が無いのは、Checked を初期化子で設定する時点ではまだ Owner が無く
        // （OnCheckedChanged の排他処理は Owner が付いてから効く）、この一覧を DropDownItems に
        // 足した後は誰も .Checked を書き換えないため。次に排他が効くのは開き直して作り直したときで、
        // そのときは新しい RadioToolStripMenuItem に一から Checked を設定するので問題にならない。
        List<ToolStripItem> items =
        [
            SortKeyRadio("名前でソート(&N)", SortKey.Name),
            SortKeyRadio("拡張子でソート(&X)", SortKey.Extension),
            SortKeyRadio("時刻でソート(&T)", SortKey.Date),
            SortKeyRadio("ファイルサイズでソート(&S)", SortKey.Size),
            SortKeyRadio("ソートはしない(&U)", SortKey.None),
            new ToolStripSeparator(),
            SortMethodRadio("昇順で並べる(&P)", SortDirection.Ascending, ComparisonMode.Strict),
            SortMethodRadio("降順で並べる(&D)", SortDirection.Descending, ComparisonMode.Strict),
            SortMethodRadio("自然な昇順で並べる(&A)", SortDirection.Ascending, ComparisonMode.Natural),
            SortMethodRadio("自然な降順で並べる(&E)", SortDirection.Descending, ComparisonMode.Natural),
        ];
        return items;

        ToolStripMenuItem SortKeyRadio(string text, SortKey key)
        {
            var item = new RadioToolStripMenuItem(text) { Checked = _sortOrder.Key == key };
            item.Click += (_, _) => ApplySortOrder(_sortOrder with { Key = key });
            return item;
        }

        ToolStripMenuItem SortMethodRadio(string text, SortDirection direction, ComparisonMode mode)
        {
            var item = new RadioToolStripMenuItem(text) { Checked = _sortOrder.Direction == direction && _sortOrder.Mode == mode };
            item.Click += (_, _) => ApplySortOrder(_sortOrder with { Direction = direction, Mode = mode });
            return item;
        }
    }

    /// <summary>
    /// 外部ツールの起動（F-03）。入力を集める → 値を求める → 確認する → 起動する。
    /// R-59: 種別を問わず渡す。判定して拒否したり警告したりしない。
    /// </summary>
    private bool LaunchTool(int toolId)
    {
        _ = LaunchToolAsync(toolId);
        return true;
    }

    private async Task LaunchToolAsync(int toolId)
    {
        // fire-and-forget なので、想定外の例外は Application.ThreadException に届かない。ここで知らせる（V-03）
        try
        {
            await RunToolAsync(toolId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsDisposed) Program.ShowUnexpected(this, ex);
            else ErrorLog.Write(ex, "ui");
        }
    }

    private async Task RunToolAsync(int toolId)
    {
        // B-05: 未設定のツールは何もしない。案内もエラーも出さない
        if (_settings.ExternalTools.FirstOrDefault(t => t.Id == toolId) is not { } tool
            || string.IsNullOrWhiteSpace(tool.Path)) return;

        var template = ArgumentTemplate.Parse(tool.Arguments);
        if (!template.IsValid)
        {
            // 設定ダイアログは誤りを保存させないが、設定ファイルは手で直せる（R-55）
            MessageBox.Show(this,
                $"「{tool.Name}」の引数に誤りがあります。{Environment.NewLine}{string.Join(Environment.NewLine, template.Errors.Select(e => e.Message))}",
                "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // 押した時点の対象で起動する。入力の間にカーソルやマークが動いても変わらない
        var targets = (TreeOverrideTargets() ?? LaunchPlanner.TargetsFor(_list.State)).ToArray();
        var cursor = _list.State.Cursor;
        var folder = _currentFolder;

        var context = new MacroContext(targets, cursor, folder);
        PromptInput? prompt = null;
        if (template.HasPrompt)
        {
            // R-130: 定義の無い ${prompt} は、ツールの名前のテキスト 1 つ
            // R-130: 空の定義は定義なしと同じ
            var definition = tool.Prompt is { } custom && !custom.IsEmpty() ? custom : PromptDefinition.Simple(tool.Name);
            if (PromptDefinitionRules.Validate(definition) is { Count: > 0 } problems)
            {
                // 設定画面は誤りを保存させないが、設定ファイルは手で直せる（R-55）
                MessageBox.Show(this,
                    $"「{tool.Name}」の入力ダイアログの設定に誤りがあります。{Environment.NewLine}{string.Join(Environment.NewLine, problems.Select(p => p.Message))}",
                    "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // R-131: 全項目を 1 つのダイアログで 1 回だけ聞く。このウィンドウだけを止める（他の ReTAC ウィンドウは入力の間も操作できる）
            var initial = PromptAnswerRules.Initial(definition, context, Environment.GetEnvironmentVariable);
            if (initial.Values is null)
            {
                MessageBox.Show(this, initial.Error, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using var dialog = new PromptDialog(definition, tool.Name, _history, _quickAccess, context, initial.Values);
            if (await OwnerModal.ShowAsync(this, dialog) != DialogResult.OK) return;   // キャンセルしたら起動しない
            prompt = new PromptInput(definition, dialog.Resolved);
            foreach (var path in dialog.HistoryFolders) _history.Remember(path);    // R-131 / N-02
            // 履歴と前回の値は、このダイアログを OK した時点で確定する。あとの起動の確認で中止しても残す
            // R-132: 開いている間に定義が変わっていなければ、前回の値を残す（ファイルへは終了するときに書く）
            if (PromptAnswerRules.RememberIn(_settings.ExternalTools, tool.Id, definition, dialog.Values, Environment.GetEnvironmentVariable) is { } remembered)
                _settings.ExternalTools = remembered;
        }

        // 値を求めるのは「待つことがある処理」として扱う（将来 git の値を取る）。UI を止めない
        var requests = await Task.Run(() =>
            LaunchPlanner.Plan(tool, template, targets, cursor, folder, prompt, ToolLauncher.TargetPath));
        if (requests.Count == 0 || IsDisposed) return;
        if (!await ConfirmLaunchAsync(tool, requests)) return;

        if (tool.LaunchPerItem)
        {
            // F-05: 前の 1 件の終了を待ってから次を起動する（変換系の CPU・git の index.lock の奪い合いを避ける）
            ToolQueueHost.Queue.Enqueue(requests);
            return;
        }
        foreach (var request in requests) await ToolLauncher.StartAsync(this, request);
    }

    /// <summary>F-03: 「実行前に確認する」と、実際に 10 回以上起動するときの確認（R-56-3）を 1 回にまとめる。</summary>
    private async Task<bool> ConfirmLaunchAsync(ExternalTool tool, IReadOnlyList<LaunchRequest> requests)
    {
        var many = LaunchPlanner.NeedsManyConfirmation(tool, requests.Count);
        if (!tool.ConfirmBeforeRun && !many) return true;

        var nl = Environment.NewLine;
        var message = tool.LaunchPerItem
            ? $"「{tool.Name}」を {requests.Count} 回起動します。よろしいですか。{nl}{nl}1 件目:{nl}{requests[0].DisplayCommandLine()}"
            : $"「{tool.Name}」を起動します。よろしいですか。{nl}{nl}{requests[0].DisplayCommandLine()}";
        using var dialog = new ConfirmDialog(message);
        return await OwnerModal.ShowAsync(this, dialog) == DialogResult.OK;
    }

    // ---- ファイル操作（段6） ----------------------------------------------

    /// <summary>
    /// `C`（コピー・0x82DE）と `M`（移動・0x82E0）を選ぶダイアログ。
    /// R-41: 宛先の確定と複写条件の判定は自前、転送は OS（IFileOperation）に委ねる。
    /// </summary>
    private bool Transfer(bool moving)
    {
        TransferCore(moving);
        return true;   // コマンドの戻り値は「キーを処理したか」。取り消しても処理はした
    }

    /// <summary>
    /// 転送のダイアログの後を続けてよいか。コマンドの戻り値（キーを処理したか）とは別物なので分けて持つ。
    /// ドロップでコピーと移動が混ざるとき、コピーを取り消したら移動のダイアログを出さない（R-93）。
    /// </summary>
    private enum TransferStep { Proceed, Cancelled }

    /// <param name="sources">対象のパス。null ならファイルリストの対象（R-10）。ドロップ（R-93）では落とされた項目</param>
    /// <param name="preset">宛先の初期値。R-46-4 の例外で、ドロップで宛先が決まっているときだけ入れる</param>
    private TransferStep TransferCore(bool moving, IReadOnlyList<string>? sources = null, string preset = "")
    {
        var targets = sources is null ? CommandTargets() : [];   // R-10
        IReadOnlyList<string> paths = sources ?? [.. targets.Select(t => t.FullPath)];
        if (paths.Count == 0) return TransferStep.Proceed;

        var what = paths.Count == 1 ? DisplayName(paths[0]) : $"{paths.Count} 個の項目";
        var verb = moving ? "移動" : "コピー";
        // R-7: ダイアログを開いている間に移動が終わりうるので、基準は始めたときのフォルダ
        var folder = _currentFolder;

        string destination;
        bool differentialOnly;
        while (true)
        {
            using var dialog = new PathInputDialog(
                $"ファイルの{verb}",
                heading: $"{what} の{verb}先は？",
                preset: preset,                              // R-46-4: 宛先はプリセットしない（ドロップだけ例外。R-93）
                _history, _quickAccess, folder,
                acceptText: "OK",
                hints: ["Shift+Enter:フォルダ参照   ↑:フォルダ履歴   ↓:クイックアクセス"],
                // R-41-6: 差分の主経路。衝突のたびに問う方式より優先する。
                // R-51: 移動のダイアログはコピーと同一仕様（文言だけが違う）
                optionText: DifferentialOptionAvailable(virtualSource: false) ? DifferentialOptionText : null);

            if (dialog.ShowDialog(this) != DialogResult.OK) return TransferStep.Cancelled;

            if (dialog.Path.Length == 0)
            {
                // R-63 / R-63-2: 空欄はコピーならリネームコピー、移動ならエラー。
                // ドロップ（R-93）の空欄は宛先を消したということなので、コピーでも入力に戻す
                if (moving || sources is not null)
                {
                    MessageBox.Show(this, $"{verb}先を指定してください。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    continue;
                }
                return RenameCopy(paths);
            }

            // R-61: 相対パスはカレントフォルダ基準で解決する
            if (PathResolver.Resolve(folder, dialog.Path, Environment.GetEnvironmentVariable) is { } resolved)
            {
                destination = resolved;
                differentialOnly = dialog.OptionChecked;
                break;
            }
            MessageBox.Show(this, $"{dialog.Path} は宛先として解決できません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        if (!Directory.Exists(destination))
        {
            // R-62: 存在しない宛先はエラーにせず対処を選ばせる
            switch (AskMissingDestination(destination, moving))
            {
                case MissingDestination.CreateFolder:
                    var missing = UndoRecorder.MissingLevels(destination);
                    try { Directory.CreateDirectory(destination); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return TransferStep.Cancelled;
                    }
                    foreach (var level in missing) _recorder?.AddCreatedFolder(level);
                    break;
                case MissingDestination.RenameCopy:
                    // 外から落とした項目でも選択肢を減らさない（R-62）。複写先はその項目のあるフォルダ
                    return RenameCopy(paths, Path.GetFileName(destination));
                default:
                    return TransferStep.Cancelled;
            }
        }

        // N-02: 移動の履歴とコピー先の履歴は共通のひとつ。
        // 次に同じ宛先へ送るとき、↑ の先頭で拾えることに価値がある
        _history.Remember(destination);

        var completed = ExecuteTransfer(paths, destination, moving, differentialOnly);

        // R-42: コピーはマークを保持し、移動は元が消えるのでマークも消える。
        // ただし中断・失敗したときは元が残っているので、やり直せるようマークも残す。
        // ドロップ（sources あり）ではマークを動かさない（A-01）
        if (moving && completed && sources is null && StillIn(folder)) { _list.State.ClearMarks(); RefreshStatus(); }
        Reload();
        // 中断・失敗したら、ドロップの続き（移動のダイアログ）は出さない
        return completed ? TransferStep.Proceed : TransferStep.Cancelled;
    }

    /// <summary>ダイアログに出す名前。ドライブのルートは名前が無いのでパスそのもの。</summary>
    private static string DisplayName(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    private enum MissingDestination { CreateFolder, RenameCopy, Cancel }

    /// <summary>
    /// R-62: 「フォルダを新しく作成する」（既定）か「別の名前に変えて複写する」か。
    /// 移動に別名複写は無い（R-63-2）。R-146-1: 書庫の中の項目も、複写先が書庫の中になり書き込めないので出さない。
    /// 出しておいて選ばれても何も起きない、という状態にはしない
    /// </summary>
    private const string DifferentialOptionText = "複写先にある同名の古いファイルのみ置き換える(&X)";

    /// <summary>
    /// R-41-6: 差分の選択肢をダイアログに出すか。書庫の中の項目は Windows のコピーに任せ、衝突は Windows の確認画面で決めるので出さない（R-146-1）。
    /// </summary>
    internal static bool DifferentialOptionAvailable(bool virtualSource) => !virtualSource;

    internal static string[] MissingDestinationChoices(bool moving, bool renameAllowed) =>
        moving || !renameAllowed
            ? ["フォルダを新しく作成する(&C)"]
            : ["フォルダを新しく作成する(&C)", "別の名前に変えて複写する(&R)"];

    private MissingDestination AskMissingDestination(string destination, bool moving, bool renameAllowed = true)
    {
        using var dialog = new ChoiceDialog(
            "指定のパスが見つかりません",
            $"{destination} は存在しません。どうしますか。",
            MissingDestinationChoices(moving, renameAllowed));
        return dialog.ShowDialog(this) != DialogResult.OK
            ? MissingDestination.Cancel
            : dialog.SelectedIndex == 0 ? MissingDestination.CreateFolder : MissingDestination.RenameCopy;
    }

    /// <summary>
    /// R-63: 同一フォルダ内での別名複製。元の名前をプリセットして全選択する（R-46）。
    /// 複写先は項目ごとに<b>その項目があるフォルダ</b>。ファイルリストの項目なら今のフォルダ、
    /// ドロップ（R-93）で外から来た項目なら元のフォルダになる。
    /// </summary>
    private TransferStep RenameCopy(IReadOnlyList<string> sources, string? presetName = null)
    {
        foreach (var source in sources)
        {
            // ドライブのルートは親が無く、同じフォルダへ複写できない
            if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source)) is not { Length: > 0 } folder) continue;
            var name = DisplayName(source);
            using var dialog = new TextInputDialog(
                "名前を変えて複写", $"{name} の新しい名前は？", presetName ?? name,
                validate: value =>
                {
                    if (FileNameRules.Validate(value) is { } invalid) return invalid;
                    var candidate = Path.Combine(folder, value);
                    return File.Exists(candidate) || Directory.Exists(candidate)
                        ? $"{value} は既に存在します。別の名前を入力してください。"
                        : null;
                });
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                Reload();   // それまでに複写した分を見せる
                return TransferStep.Cancelled;
            }

            RunOperation(silentOverwrite: false, operation => operation.Copy(source, folder, dialog.Value));
        }
        Reload();
        return TransferStep.Proceed;
    }

    /// <summary>
    /// R-41-4: 転送すべき対象だけを OS に渡す。
    /// <b>コピー・移動・ドロップ・貼り付けのすべてがここを通る。</b>
    /// 経路によって衝突の扱いが変わると利用者が予測できないため、入口は 1 つにする。
    /// </summary>
    /// <returns>すべて転送できたら true。中断・失敗なら false。</returns>
    private bool ExecuteTransfer(IReadOnlyList<string> sources, string destination, bool moving, bool differentialOnly)
    {
        // R-125: 短い名前（8.3）のままだと、OS が通知する長いパスと計画のパスが一致せず、宛先の検査と上書きの印が効かない
        (sources, destination) = TransferExecution.LongPaths(sources, destination);

        // 宛先が転送元そのもの、あるいはその配下なら送らない。
        // 規則は DropRules が持っていたがドロップ経路にしか効いておらず、
        // C / M の宛先欄と Ctrl+V は素通りしていた。入口はここ 1 つなので全経路に効く（V-05）
        var usable = sources.Where(s => !TransferGuards.IsInsideOrSame(destination, s)).ToList();
        if (usable.Count < sources.Count)
            MessageBox.Show(this, "転送先が転送元の中にあるため、その項目は送りません。",
                "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        if (usable.Count == 0) return false;
        sources = usable;

        // R-41-4: 衝突の判定は必ず自前でやる。OS の衝突解決 UI に丸投げしない。
        // 移動もコピーと同じ道を通す（R-51: 差異は文言のみ）
        var timing = TransferTiming.Start();
        CopyPlan plan;
        try
        {
            if (differentialOnly)
            {
                plan = CopyPlanner.Build(sources, destination, CopyCondition.NewerOnly, ScanProgress(), moving);
            }
            else
            {
                // 衝突のたびに問う（R-41-5）。「以降全て」を押されたらそれ以降は問わない（R-50）。
                // ただし名前の変更から戻ってきた衝突（Retry）は問い直す。入力した名前がまた当たったのに黙って同じ判断を
                // 当てると、入力した名前が意図せず上書きされたり飛ばされたりする（R-41-7）
                CopyCondition? applyToAll = null;
                var cancelled = false;
                plan = CopyPlanner.Build(sources, destination, conflict =>
                {
                    if (cancelled) return CopyCondition.Skip;
                    if (applyToAll is { } fixedCondition && !conflict.Retry) return fixedCondition;

                    using var conflictDialog = new ConflictDialog(conflict, conflict.Retry ? CopyCondition.RenameCopy : ConflictResolver.Default);
                    if (conflictDialog.ShowDialog(this) != DialogResult.OK) { cancelled = true; return CopyCondition.Skip; }
                    if (conflictDialog.ApplyToAll) applyToAll = conflictDialog.Condition;
                    return conflictDialog.Condition;
                }, conflict =>
                {
                    // R-41-7: 入力された名前は同名ファイルの処理に戻る。ファイルがある名前はそこで問うのでここでは拒否しない。
                    // 同名ファイルの処理が示せるのはファイルどうしの衝突だけなので、フォルダがある名前だけここで差し戻す（R-48）
                    var (folder, name) = (Path.GetDirectoryName(conflict.Destination)!, Path.GetFileName(conflict.Destination));
                    using var nameDialog = new TextInputDialog(
                        "名前を変更し複写", $"{name} の新しい名前は？", name,
                        validate: value =>
                        {
                            if (FileNameRules.Validate(value) is { } invalid) return invalid;
                            return Directory.Exists(Path.Combine(folder, value))
                                ? $"{value} は既に存在します。別の名前を入力してください。"
                                : null;
                        });
                    return nameDialog.ShowDialog(this) == DialogResult.OK ? nameDialog.Value : null;   // 取り消しは同名ファイルの処理に戻る
                }, ScanProgress(), moving);
                if (cancelled) return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 転送元・宛先を読めない（権限・切断）。起こりうる失敗なので、普通のエラーとして知らせる（6 章）。
            // 受け止めないと「想定外の例外」として異常終了の記録（R-126）に載り、場所の案内まで付く
            RefreshStatus();   // R-125: メッセージを出している間に「調べています」を残さない
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        finally
        {
            RefreshStatus();   // R-125: 「調べています」を消す。衝突の確認でキャンセルしたとき・読めなかったときにも残さない
        }
        timing?.Mark("plan");

        var verb = moving ? "移動" : "コピー";
        // 複写条件で全件が対象外になるのは差分更新では普通のこと。ダイアログは出さず、ステータスバーで知らせる（R-129）
        // 同じ名前の空のフォルダをまとめた計画は、項目が無くてもフォルダを作る（同じパスが 2 件ある）
        if (plan.Items.Count == 0 && plan.Folders.DistinctBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).Count() == plan.Folders.Count)
        {
            _statusBar.ShowMessage($"{verb}する項目はありませんでした", CompletionHoldMilliseconds);
            return true;
        }

        long? firstItem = null;
        var done = 0;
        string? changed = null;
        // 判定済みなので OS には衝突を問わせない（R-41-4）
        var completed = RunOperation(silentOverwrite: true, operation =>
        {
            changed = TransferExecution.Register(plan, moving, operation, _recorder);
            timing?.Mark("register");
        }, operation =>
        {
            (firstItem, changed) = (operation.FirstItemMilliseconds, changed ?? operation.ChangedDestination);
            done = operation.Results.Count;   // フォルダごと渡した中身も 1 件ずつ数える（OS の確認の件数と同じ数え方）
            timing?.Mark("execute");
        });
        timing?.Mark("record");   // 転送のあと、結果を元に戻すの記録へ入れる時間（項目ごとに宛先を問い合わせる）
        timing?.Write($"{(moving ? "move" : "copy")} items={plan.Items.Count} folders={plan.Folders.Count} first-item={firstItem?.ToString() ?? "-"}ms");

        TransferExecution.Finish(plan, moving, changed, f => _recorder?.AddRemovedFolder(f));

        if (changed is null)
        {
            // R-129: OS の進捗は終わると黙って閉じるので、終わったことを知らせる。失敗・中止は OS か上のダイアログが知らせている
            if (completed) _statusBar.ShowMessage($"{done:N0} 個の項目を{verb}しました", CompletionHoldMilliseconds);
            return completed;
        }
        // R-125: 計画の後に宛先が変わっていた。複写条件の判断が当てはまらないので、上書きせずに中止したことを知らせる。
        // もう一度実行すれば、変わった宛先は衝突として複写条件の判定を通る
        MessageBox.Show(this, "転送先が変わったため、中止しました。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    /// <summary>R-129: 転送の後の再表示（非同期）で消えないよう、完了の知らせを残す時間。</summary>
    private const int CompletionHoldMilliseconds = 5000;

    /// <summary>
    /// R-125: 転送の計画を作っている間、ステータスバーに「調べています」を出す。走査は画面のスレッドで行うので、
    /// 自分で描かせる（Update）。0.2 秒より細かくは描き直さない。
    /// </summary>
    private Action<int> ScanProgress()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        return folders =>
        {
            if (watch.ElapsedMilliseconds < 200) return;
            watch.Restart();
            _statusBar.ShowMessage($"調べています（{folders} フォルダ）");
            ((Control)_statusBar).Update();   // StatusBar には同名の Update(state, folder) があるので、Control の Update を呼ぶ
        };
    }

    /// <summary>`D`（削除・0x82DF）。R-19: ごみ箱経由。確認は Windows 標準（R-44）。</summary>
    private bool DeleteTargets()
    {
        var targets = CommandTargets();
        if (targets.Count == 0) return true;
        var folder = _currentFolder;

        var deleted = RunOperation(silentOverwrite: false, operation =>
        {
            foreach (var target in targets) operation.Delete(target.FullPath);
        });

        // 中断・失敗したときは消えていないので、マークを残してやり直せるようにする
        if (deleted && StillIn(folder)) { _list.State.ClearMarks(); RefreshStatus(); }
        Reload();
        return true;
    }

    /// <summary>
    /// シェルのファイル操作を組み立てて実行する。
    /// <b>生成・組み立て・実行・エラー表示をすべてここに閉じる。</b>
    ///
    /// 呼び出し元ごとに try/catch を書く形にしていたところ、4 経路のうち 2 つ
    /// （改名・別名複写）で書き漏らしており、対象が消えていると
    /// <see cref="ShellFileOperation"/> の <c>IOException</c> が未処理例外になって
    /// プロセスごと落ちていた。常駐が保っているマークが消えるので、経路を 1 本にする（V-02）。
    /// </summary>
    /// <param name="silentOverwrite">複写条件を自前で判定済みか（R-41-4）</param>
    /// <param name="build">操作を積む。ここで投げた例外もまとめて受ける</param>
    /// <returns>すべて実行できたら true。中断・失敗なら false（呼び出し側はマークを外さない）。</returns>
    private bool RunOperation(bool silentOverwrite, Action<ShellFileOperation> build, Action<ShellFileOperation>? finished = null)
    {
        // 転送中に自動更新が何度も走らないよう、終わってから 1 回だけ開き直す
        StopWatching();
        // R-109-3: 実行中はアップデータからの終了依頼を断る。Execute はシェルの進捗の中でメッセージを回すので、
        // 転送の途中で依頼が届きうる
        using var running = s_quitGate.BeginOperation();
        // R-84: Execute が例外を投げても、それまでに成功した分は _recorder に集める。
        // try の外で宣言し、catch でも同じインスタンスを参照できるようにする
        ShellFileOperation? operation = null;
        try
        {
            operation = new ShellFileOperation(Handle, silentOverwrite);
            build(operation);
            var completed = operation.Execute();
            finished?.Invoke(operation);
            _recorder?.AddResults(operation.Results);
            return completed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // R-125: 例外でも、変わっていた宛先を呼び出し側へ渡す（渡さないと、中止したのに移動の後片付けが走りうる）
            if (operation is not null) finished?.Invoke(operation);
            if (operation is not null) _recorder?.AddResults(operation.Results);
            // 6 章: エラーを提示し、ReTAC 本体は継続動作する
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        finally { operation?.Dispose(); WatchCurrentFolder(); }
    }

    /// <summary>
    /// `N`（名前の変更・0x82E1）。R-45: 複数対象は 1 件ずつ。キャンセルで以降を打ち切り、
    /// <b>確定済みの分は元に戻さない</b>。R-46-2: 拡張子を含めた名前全体をプリセットして全選択。
    /// </summary>
    private bool RenameTargets()
    {
        string? renamed = null;
        var folder = _currentFolder;
        // A-01: 改名でマークを失わない。付け替えた名前へマークを移す
        var state = _list.State;
        var marks = state.Marks.Select(i => state.Entries[i].Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var target in CommandTargets())
        {
            using var dialog = new TextInputDialog(
                target.Kind == EntryKind.Folder ? "フォルダ名の変更" : "ファイル名の変更",
                $"{target.Name} の新しい名前は？",
                target.Name,
                validate: value =>
                {
                    if (FileNameRules.Validate(value) is { } invalid) return invalid;
                    // 変わっていないなら差し戻す。黙って進むと変更したつもりのまま次へ行ってしまう
                    if (string.Equals(value, target.Name, StringComparison.Ordinal))
                        return "名前が変わっていません。別の名前を入力してください。";
                    // 大文字小文字だけの変更は同じファイルなので衝突ではない
                    if (string.Equals(value, target.Name, StringComparison.OrdinalIgnoreCase)) return null;
                    // R-10: ツリーから変えるときは一覧と別のフォルダの項目なので、項目の親で重なりを見る
                    var candidate = Path.Combine(Path.GetDirectoryName(target.FullPath) ?? folder, value);
                    return File.Exists(candidate) || Directory.Exists(candidate)
                        ? $"{value} は既に存在します。別の名前を入力してください。"
                        : null;
                });

            if (dialog.ShowDialog(this) != DialogResult.OK) break;   // R-45: 以降も打ち切る

            // 失敗した分は元の名前のまま
            if (!RunOperation(silentOverwrite: false,
                              operation => operation.Rename(target.FullPath, dialog.Value))) continue;
            if (marks.Remove(target.Name)) marks.Add(dialog.Value);
            renamed = dialog.Value;
        }

        // 名前が変わるとソート順の位置も変わる。カーソルは新しい名前に付いていく（卓駆と同じ）
        if (StillIn(folder)) Reload(renamed, marks);
        else Reload();
        return true;
    }

    /// <summary>`A`（属性変更・0x82E2）。R-49: 属性とタイムスタンプは独立。R-50: 「以降全て」。</summary>
    private bool ChangeAttributes()
    {
        var targets = CommandTargets();
        if (targets.Count == 0) return true;

        var containsFolder = targets.Any(t => t.Kind == EntryKind.Folder);
        AttributeDialog? shared = null;

        try
        {
            foreach (var target in targets)
            {
                var dialog = shared;
                if (dialog is null)
                {
                    dialog = new AttributeDialog(target.Name, target.Attributes, target.LastWriteTime,
                        containsFolder, allowApplyToAll: targets.Count > 1);
                    if (dialog.ShowDialog(this) != DialogResult.OK) { dialog.Dispose(); break; }
                    if (dialog.ApplyToAll) shared = dialog;
                }

                try
                {
                    ApplyAttributes(target.FullPath, dialog, Directory.Exists(target.FullPath));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // R-41-3: その場で提示する。まとめて最後に報告はしない
                    MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                if (!ReferenceEquals(dialog, shared)) dialog.Dispose();
            }
        }
        finally
        {
            shared?.Dispose();
        }

        Reload();
        return true;
    }

    private static void ApplyAttributes(string path, AttributeDialog dialog, bool isFolder)
    {
        if (dialog.ChangeAttributes)
            File.SetAttributes(path, isFolder ? dialog.Attributes | FileAttributes.Directory : dialog.Attributes);

        if (dialog.ChangeTimestamp)
        {
            if (isFolder) Directory.SetLastWriteTime(path, dialog.Timestamp);
            else File.SetLastWriteTime(path, dialog.Timestamp);
        }

        if (!isFolder || !dialog.IncludeSubfolders) return;

        // ジャンクションの先は「サブフォルダ」ではない。辿ると選んでいないフォルダの
        // ファイルまで書き換え、上位を指すリンクなら StackOverflowException で落ちる。
        // CopyPlanner が同じ判定を通るのと揃える（V-01）
        if (!TransferGuards.CanDescend(path)) return;

        // R-49-2: サブフォルダのファイルにも同じ設定を適用する
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
            ApplyAttributes(child, dialog, Directory.Exists(child));
    }

    /// <summary>`K`（フォルダ作成・0x82F8）。R-46-3 でプリセット、R-48 で入力欄に戻す。</summary>
    private bool CreateFolder()
    {
        var preset = _list.State.Cursor is { IsParent: false } cursor ? cursor.Name : "";
        var folder = _currentFolder;   // R-7: ダイアログの間に移動が終わっても、始めたフォルダに作る

        using var dialog = new TextInputDialog(
            "フォルダの作成", "新しく作成するフォルダの名前は？", preset,
            validate: value =>
            {
                if (FileNameRules.Validate(value) is { } invalid) return invalid;
                var candidate = Path.Combine(folder, value);
                return File.Exists(candidate) || Directory.Exists(candidate)
                    ? $"{value} は既に存在します。別の名前を入力してください。"
                    : null;
            });

        if (dialog.ShowDialog(this) != DialogResult.OK) return true;

        var created = Path.Combine(folder, dialog.Value);
        var missing = UndoRecorder.MissingLevels(created);
        try
        {
            Directory.CreateDirectory(created);
            // 作ったフォルダを履歴に入れる（卓駆と同じ）。作った直後は
            // そこへ移るかコピー先に指定することが多く、N-02 で履歴は宛先欄と共通
            _history.Remember(created);
            // R-84: K で作ったフォルダは「作成」。a\b と打って a も無かった場合は a だけを記録する。
            // 段ごとに記録すると、a をごみ箱へ送った後に a\b が見つからず、戻す処理がエラーになる
            if (missing.Count > 0) _recorder?.AddCreated(missing[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Reload();
        return true;
    }

    /// <summary>`O`（ショートカットの作成・0x82F1）。R-58 の 3 オプション。複数対象は連続作成。</summary>
    private bool CreateShortcuts()
    {
        var targets = CommandTargets();
        if (targets.Count == 0) return true;

        var start = _currentFolder;
        using var dialog = new ShortcutDialog();
        if (dialog.ShowDialog(this) != DialogResult.OK) return true;

        var folder = dialog.OnDesktop
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : start;

        WriteShortcuts(dialog, folder, targets.Select(t => t.FullPath).ToList());
        return true;
    }

    /// <summary>R-58 / R-111-3: ショートカットを作って「元に戻す」の記録に入れる。作業フォルダはリンク元のフォルダ。</summary>
    private void WriteShortcuts(ShortcutDialog dialog, string folder, IReadOnlyList<string> sources)
    {
        foreach (var source in sources)
        {
            var (name, sourceFolder) = ShortcutSource.Of(source);
            var path = Path.Combine(folder, dialog.NameFor(name));
            var existed = File.Exists(path);
            try
            {
                ShellObjects.CreateShortcut(path, source, sourceFolder ?? folder);
                if (!existed) _recorder?.AddCreated(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            }
        }
        Reload();
    }

    /// <summary>
    /// R-111-3: 右ボタンのメニューの「ショートカットをここに作成」。ダイアログはドロップの処理を終えてから開く
    /// （ドラッグ元を待たせない。TransferDropped と同じ）。中身全体を 1 件の記録にする（INV-UNDO-ONE-RECORD-PER-COMMAND）。
    /// </summary>
    private void CreateShortcutsAt(IReadOnlyList<string> sources, string folder) => BeginInvoke(() => Recording(() =>
    {
        Activate();   // ダイアログがドロップ元の窓の後ろに隠れないように
        using var dialog = new ShortcutDialog(folder);
        if (dialog.ShowDialog(this) == DialogResult.OK) WriteShortcuts(dialog, folder, sources);
        return true;
    }));

    /// <summary>`I`（ファイル名をコピー・0x831B）。R-57: カーソル位置に形式選択のポップアップ。</summary>
    private bool ShowNameFormatPopup()
    {
        var targets = CommandTargets();
        if (targets.Count == 0) return true;

        List<(string, Action)> items =
        [
            ("パス＋名前", () => CopyNames(targets, NameFormat.PathAndName)),
            ("名前のみ", () => CopyNames(targets, NameFormat.NameOnly)),
            ("/ 区切りのパス", () => CopyNames(targets, NameFormat.SlashPath)),
        ];
        NumberedPopup.Show(_list, _list.PopupAnchor(), items);
        return true;
    }

    /// <summary>
    /// クリップボードは他プロセスが掴んでいると CLIPBRD_E_CANT_OPEN を投げる。
    /// Windows では日常的に起きるので、落とさず知らせるだけにする。
    /// </summary>
    private bool TryClipboard(Action action)
    {
        try { action(); return true; }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "クリップボードを他のアプリが使用中です。少し待ってからやり直してください。",
                "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    /// <summary>形式を選ばせずに直接コピーする（キー割り当て用）。</summary>
    private bool CopyNamesCommand(NameFormat format)
    {
        CopyNames(CommandTargets(), format);
        return true;
    }

    /// <summary>ワイルドカードで選択（0x8326）。今あるマークは解除せずに足す。</summary>
    private bool MarkByWildcard()
    {
        var preset = _list.State.Cursor is { IsParent: false, Extension.Length: > 0 } cursor ? $"*{cursor.Extension}" : "*.*";
        var folder = _currentFolder;
        using var dialog = new TextInputDialog(
            "ワイルドカードで選択", "選択する名前のパターンは？", preset,
            validate: value => value.Length == 0 ? "パターンを入力してください。" : null);

        if (dialog.ShowDialog(this) != DialogResult.OK) return true;
        // ダイアログの間に別のフォルダへ移っていたら、そのフォルダの項目にはマークしない
        if (!StillIn(folder)) { Reload(); return true; }
        return MarkCommand(state => state.MarkByWildcard(dialog.Value));
    }

    /// <summary>R-57-2: 複数対象は改行区切りでまとめてクリップボードへ。R-146: 入れられたら知らせる。</summary>
    private void CopyNames(IReadOnlyList<Entry> targets, NameFormat format) =>
        ClipboardNotice.CopyText(NameFormats.Format(targets, format), TryClipboard, ShowStatusMessage);

    /// <summary>`R`（プロパティ・0x82F2）。R-56-2: 実効対象すべてを一度に開く（10 件以上は確認。R-56-3）。</summary>
    private bool ShowProperties()
    {
        var targets = TreeOverrideTargets() ?? LaunchTargets.For(_list.State);
        if (targets.Count == 0 || !ConfirmManyWindows(targets.Count)) return true;

        foreach (var target in targets)
        {
            try { ShellObjects.ShowProperties(Handle, target.FullPath); }
            catch (IOException ex)
            {
                MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            }
        }
        return true;
    }

    /// <summary>ファイルの連結（0x82E4）。R-35: 連結順を並べ替えられること。</summary>
    private bool ConcatFiles()
    {
        var targets = CommandTargets().Where(t => t.Kind == EntryKind.File).ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "連結するファイルがありません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }

        return ConcatFiles(targets, _currentFolder);
    }

    /// <summary>入力し直しでも、対象と基準のフォルダは始めたときのもの（R-7）。</summary>
    private bool ConcatFiles(List<Entry> targets, string folder)
    {
        using var dialog = new ConcatDialog(targets, _history, folder);
        if (dialog.ShowDialog(this) != DialogResult.OK) return true;

        if (PathResolver.Resolve(folder, dialog.Destination, Environment.GetEnvironmentVariable) is not { } destination)
        {
            MessageBox.Show(this, "連結先を解決できません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return ConcatFiles(targets, folder);
        }

        var existed = File.Exists(destination);
        try
        {
            FileConcat.Concat([.. dialog.Sources.Select(e => e.FullPath)], destination,
                dialog.CutEof, dialog.AppendNewLine);
            _history.Remember(Path.GetDirectoryName(destination) ?? folder);
            if (!existed) _recorder?.AddCreated(destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Reload();
        return true;
    }

    /// <summary>マーク集合を変える操作。メニューからも `G` からも同じ経路を通す。</summary>
    /// <summary>Shift+英字の頭出し。該当が無ければカーソルは動かない（エラーも出さない）。</summary>
    private bool JumpToInitial(char letter)
    {
        var index = _list.State.IndexOfNextStartingWith(letter);
        if (index >= 0) _list.MoveCursorTo(index);
        return true;
    }

    private bool MarkCommand(Action<Selection.ListState> change)
    {
        change(_list.State);
        _list.Invalidate();
        RefreshStatus();
        return true;
    }

    private bool GoParentCommand()
    {
        GoParent();
        return true;
    }

    /// <summary>R-32-2: デスクトップフォルダへ移動する。</summary>
    private bool GoDesktop()
    {
        _ = OpenFolderAsync(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        return true;
    }

    /// <summary>メニューの「開く」。カーソル位置の項目を Enter と同じ規則で開く。</summary>
    private bool OpenCursor()
    {
        if (_list.State.Cursor is { } cursor) OnActivated(cursor);
        return true;
    }

    /// <summary>
    /// `Q`（ReTAC の終了・0x831A）。R-40: 常駐が有効ならプロセスを終わらせず最小化する。
    /// <b>目的は起動速度ではなく作業状態の保持</b>であり、`Q` の誤爆でマークを失わないこと（R-40-2）。
    /// </summary>
    private bool QuitCommand()
    {
        Close();
        return true;
    }

    /// <summary>R-40-4: 常駐していても明示的に終了する手段（全ての ReTAC を終了・0x814E）。</summary>
    private bool QuitAllCommand()
    {
        QuitAll();
        return true;
    }

    /// <summary>R-40-4 の本体。K-5 の確認で取りやめたら false。</summary>
    private bool QuitAll()
    {
        if (!ConfirmQueueBeforeExit()) return false;

        // 確認は出さない。卓駆も出さず、常駐の状態は次の起動で復元されるので失うものがない
        // R-40-7 の「最後の 1 つだけ残す」は完全終了には適用しない。全部閉じる
        foreach (var form in Application.OpenForms.OfType<MainForm>().ToList()) form._fullExit = true;
        IsExiting = true;   // R-142: 完全終了の途中も、起動の要求を受け付けない
        Application.Exit();
        return true;
    }

    /// <summary>
    /// R-109-3: アップデータからの終了依頼を受け付けた後の処理。常駐の設定に関係なく、R-40-4 と同じく全部閉じる。
    /// K-5 の確認で取りやめたら受け付けの印を戻し、次の依頼をまた受け付けられるようにする。
    /// </summary>
    private void QuitForUpdate() => s_quitGate.OnQuitFinished(QuitAll());

    /// <summary>R-109-3: 終了依頼のメッセージ。RegisterWindowMessage が失敗したら 0 で、そのときは受け付けない。</summary>
    private static readonly int QuitForUpdateMessage = (int)RegisterWindowMessage(UpdateProtocol.MessageName);

    /// <summary>R-109-3: 終了依頼の様子の問い合わせのメッセージ。</summary>
    private static readonly int QuitForUpdateStateMessage = (int)RegisterWindowMessage(UpdateProtocol.StateMessageName);

    /// <summary>
    /// R-109-3: 終了依頼の受け口。どのウィンドウが受けてもプロセス全体への依頼なので、プロセスで 1 つ。
    /// 受け付けの印と、実行中のファイル操作の数（全ウィンドウ共通）を持つ。
    /// </summary>
    internal static readonly QuitForUpdateGate s_quitGate = new();

    /// <summary>R-142: プロセスが終わる途中（最後の窓が閉じて ExitThread する・完全終了）。立ったら戻らない。</summary>
    internal static bool IsExiting { get; private set; }

    /// <summary>R-142: 最後に使ったウィンドウ。引数なしで渡された起動・開けないパスの通知の宛先。</summary>
    private static MainForm? s_lastActive;

    /// <summary>R-142: 保存できなかった知らせを出したか（続けて出さない）。</summary>
    private static bool s_blockedNotified;

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        s_lastActive = this;
    }

    /// <summary>
    /// R-142: 動いている側が、渡された起動の要求を実行する（UI スレッドで、窓を作って開き始めるところまで同期で済ませる）。
    /// ファイルシステムには触らない（存在は送る側が確かめ済み）。窓が 1 枚も無ければ例外にして、受け付けた扱いにしない。
    /// </summary>
    internal static void Receive(StartupRequest request)
    {
        var plan = SingleInstanceHost.Plan(request);
        var last = s_lastActive is { IsDisposed: false } active ? active
            : Application.OpenForms.OfType<MainForm>().LastOrDefault()
              ?? throw new InvalidOperationException("ReTAC のウィンドウがありません");
        if (plan.Kind == ReceiveKind.OpenNew) last.OpenInNewWindow(plan.Folder!, plan.SelectName).Raise();
        else
        {
            last.Raise();
            if (plan.Message is { } message) last.ShowStatusMessage(message);
        }
    }

    /// <summary>R-142: 最小化（常駐を含む）していたら元に戻して、前に出す。</summary>
    private void Raise()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>メニューとブックマークバーを組んだときの DPI。</summary>
    private int _builtDpi;

    /// <summary>
    /// R-66-5: ウィンドウの大きさは、Windows が計算した比例の値を使う。
    /// 既定では、AutoScaleMode を持たないフォームは「今の大きさのまま」と答え、中身だけが大きくなる。
    /// </summary>
    protected override bool OnGetDpiScaledSize(int deviceDpiOld, int deviceDpiNew, ref Size desiredSize) => false;

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        // 知らせの途中では、子の DPI がそろっていない。開いているメニューをその処理の中で捨てないためにも、後に回す
        BeginInvoke(ApplyDpi);
    }

    protected override void OnLoad(EventArgs e)
    {
        ApplyDpi();   // 起動後に拡大率が変わっていると、DPI は窓ができたときに決まり、変更の知らせは来ない
        base.OnLoad(e);
    }

    /// <summary>R-66 / R-66-5: 組んだときの大きさを持ち続けるもの（メニュー・ブックマークのアイコン）を今の DPI で組み直す。ほかの部品は自分で直す。</summary>
    private void ApplyDpi()
    {
        if (IsDisposed || _builtDpi == DeviceDpi) return;   // 続けて変わったときは、最後の 1 回だけ
        foreach (var item in _menu.Items.OfType<ToolStripMenuItem>()) item.HideDropDown();
        _leftPanel.RebuildSelectorMenu();   // キーの表記は、次の RebuildMenu が入れ直す
        RebuildMenu();
        _bookmarkBar.Font = Rendering.DpiFont.Menu(DeviceDpi);
        RebuildBookmarkBar();
        _bookmarkBar.SetRowHeight(_topRow.RowHeight, _topRow.SideMargin);   // 上部の行の高さが変わらなくても、余白は変わる
        // 表示していないビューは、このウィンドウの子ではないので知らせが届かない
        foreach (var kind in Enum.GetValues<LeftPanelViewKind>())
            if (LeftPanelViewControl(kind) is var view && view.DeviceDpi != DeviceDpi) DpiMessages.Send(view, DeviceDpi);
        _builtDpi = DeviceDpi;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // R-109-3: アップデータが送り先を見分ける目印。ダイアログには付けない
        SetProp(Handle, UpdateProtocol.WindowPropName, 1);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        RemoveProp(Handle, UpdateProtocol.WindowPropName);
        base.OnHandleDestroyed(e);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool SetProp(IntPtr window, string name, IntPtr data);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr window, string name);

    /// <summary>
    /// K-5: 外部ツールキューに待ちが残ったままプロセスを終えるときの確認。動いている 1 件は止めない
    /// （書きかけのファイルが残らないように。「終了後もウィンドウを閉じない」のコンソールもそのまま残る）。
    /// </summary>
    private bool ConfirmQueueBeforeExit()
    {
        var waiting = ToolQueueHost.Queue.WaitingCount;
        if (waiting == 0) return true;

        var answer = MessageBox.Show(this,
            $"外部ツールキューに残り {waiting} 件あります。取りやめて終了しますか。{Environment.NewLine}（動いている 1 件は止めません）",
            "ReTAC", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer != DialogResult.OK) return false;

        ToolQueueHost.Queue.CancelWaiting();
        return true;
    }

    /// <summary>R-36 / R-60: 新しいウィンドウ。各ウィンドウが独立した状態を持つ。</summary>
    private bool NewWindowCommand()
    {
        OpenInNewWindow(_currentFolder);
        return true;
    }

    /// <summary>R-141-1: カーソルがフォルダのときだけ、そのフォルダを新しいウィンドウで開く（マークは見ない）。</summary>
    private bool OpenCursorFolderInNewWindowCommand()
    {
        if (_list.State.Cursor is not { } cursor || !OpenInNewWindowApplies([cursor])) return false;
        OpenInNewWindow(cursor.FullPath);
        return true;
    }

    /// <summary>R-141: 右クリックメニューの項目名。MainForm・AddressBar が同じ文言を使う。</summary>
    internal const string OpenInNewWindowText = "新しいReTACで開く(&U)";

    /// <summary>
    /// R-141: 同じプロセスに新しいウィンドウを作り、そのフォルダを開く（ウィンドウの作り方はこれ 1 つ）。
    /// 開けないフォルダの扱いは新しいウィンドウの OpenFolderAsync に任せる。selectName があればそのファイルにカーソルを置く。
    /// </summary>
    internal MainForm OpenInNewWindow(string folder, string? selectName = null)
    {
        var window = new MainForm(settings: _settings);
        window.Show();
        _ = window.OpenFolderAsync(folder, selectName);
        return window;
    }

    /// <summary>R-141: 右クリックの対象がフォルダ 1 件のときだけ「新しいReTACで開く」を出す（親フォルダの項目・ファイル・複数は出さない）。</summary>
    internal static bool OpenInNewWindowApplies(IReadOnlyList<Entry> targets) =>
        targets is [{ Kind: EntryKind.Folder, IsParent: false }];

    /// <summary>
    /// R-60-3: 完全終了時に保存するのはカレントフォルダ・ソート・表示ファイルタイプ・
    /// ウィンドウの位置とサイズまで。<b>カーソル位置とマークは保存しない</b>
    /// （それらは常駐によって保たれるものであって、ファイルに残すものではない）。
    /// </summary>
    private void SaveSettings()
    {
        _settings.LastFolder = _currentFolder;

        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.WindowX = bounds.X;
        _settings.WindowY = bounds.Y;

        // 最小化中の ClientSize はほぼ 0。そのまま保存すると次の起動で潰れたウィンドウが出る。
        // 通常表示だったときの大きさを控えておいて、それを書く
        _settings.WindowWidth = _normalClientSize.Width;
        _settings.WindowHeight = _normalClientSize.Height;

        _settings.SortKey = _sortOrder.Key;
        _settings.SortDirection = _sortOrder.Direction;
        _settings.SortMode = _sortOrder.Mode;

        _settings.ShowFolders = _fileTypes.Folders;
        _settings.ShowPrograms = _fileTypes.Programs;
        _settings.ShowAssociated = _fileTypes.Associated;
        _settings.ShowArchives = _fileTypes.Archives;
        _settings.ShowOthers = _fileTypes.Others;
        _settings.ShowSystemFiles = _fileTypes.SystemFiles;
        _settings.ShowHiddenFiles = _fileTypes.HiddenFiles;

        _settings.QuickAccess = [.. _quickAccess.Items];
        _settings.QuickAccessShowTitles = _quickAccess.ShowTitles;
        _settings.QuickAccessFixMissing = _quickAccess.FixMissingAutomatically;
        _settings.FolderHistory = [.. _history.Recent];

        try
        {
            // R-55-3: 実行ディレクトリに書けない場合は逃がし、初回に一度だけ知らせる
            var result = _settings.Save();
            if (result == SaveResult.MovedToFallback)
                MessageBox.Show(this,
                    $"実行ディレクトリに書き込めないため、設定を次の場所に保存しました。{Environment.NewLine}{AppSettings.FallbackPath}",
                    "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else if (result == SaveResult.Blocked && !s_blockedNotified)
            {
                // R-142: 別の ReTAC が同じ設定ファイルを使っている。続けて出さない（1 回だけ）
                s_blockedNotified = true;
                MessageBox.Show(this, "設定を保存できませんでした（別の ReTAC が同じ設定ファイルを使っています）",
                    "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 保存できなくても終了は妨げない
        }
    }

    /// <summary>R-39-3 の「明示的なドライブ変更」。ドライブバーと、非表示時のモーダル（R-77）の共通の出口。</summary>
    private void OnDriveChosen(string path)
    {
        _list.Focus();
        // ドライブのボタンはルートを指す。数字キーと同じく、前にいた場所へ戻す
        _ = FolderEnumerator.IsDriveRoot(path) ? OpenLastFolderOnAsync(path) : OpenFolderAsync(path);
    }

    /// <summary>
    /// R-77: ドライブバーの表示切り替え。効くのはこのウィンドウだけ（NewWindow のウィンドウは設定を共有するが、
    /// 表示するドライブの設定と同じく、ほかのウィンドウには及ぼさない）。
    /// 設定の値ではなく、このウィンドウの表示を反転する。設定を反転すると、ウィンドウごとの表示と
    /// 食い違ったときに押しても表示が変わらない。
    /// </summary>
    private bool ToggleDriveBar()
    {
        _driveBarShown = !_driveBarShown;
        _driveBarMenuItem.Checked = _driveBarShown;
        _settings.ShowDriveBar = _driveBarShown;
        ApplyTopRow();
        SaveSettings();   // V-13
        return true;
    }

    /// <summary>R-86: アドレスバーの表示切り替え。ドライブバー（R-77）と同じく、このウィンドウの表示を反転する。</summary>
    private bool ToggleAddressBar()
    {
        _addressBarShown = !_addressBarShown;
        _addressBarMenuItem.Checked = _addressBarShown;
        _settings.ShowAddressBar = _addressBarShown;
        ApplyTopRow();
        SaveSettings();   // V-13
        return true;
    }

    /// <summary>R-89: ブックマークバーの表示切り替え。ドライブバー（R-77）と同じく、このウィンドウの表示を反転する。</summary>
    private bool ToggleBookmarkBar()
    {
        _bookmarkBarShown = !_bookmarkBarShown;
        _bookmarkBarMenuItem.Checked = _bookmarkBarShown;
        _settings.ShowBookmarkBar = _bookmarkBarShown;
        _bookmarkBar.Visible = _bookmarkBarShown;
        ArrangeDocks();
        SaveSettings();   // V-13
        return true;
    }

    /// <summary>
    /// R-107: バーが非表示・空（案内の文だけ）なら何もしない（Q17。ドライブバーの R-77 とは違う扱い）。
    /// そうでなければ先頭のボタンを選んだ状態でバーへフォーカスする。
    /// </summary>
    private bool FocusBookmarkBar()
    {
        if (!BookmarkRules.CanFocusBar(_bookmarkBarShown, _settings.Bookmarks.Bar.Count)) return true;
        // EnterKeyboardSelection が失敗したとき（例えば項目が 0 件）にフラグだけ立ったままにしない
        return _bookmarkBarKeyboard = _bookmarkBar.EnterKeyboardSelection();
    }

    /// <summary>R-96-2: 5コマンドの入口。判定は LeftPanelCommands（純粋関数）へ出し、ここは副作用だけを持つ。</summary>
    /// <summary>
    /// R-98 / Q63: ブックマークビューのキー。割り当てが左パネルの 5 コマンドのときだけ実行する。
    /// ファイル操作コマンドは通さない（ビューには対象のファイルが無い）。それ以外は頭文字検索など TreeView 標準に任せる。
    /// </summary>
    private bool ExecuteBookmarkViewKey(KeyEventArgs e) =>
        !e.Alt
        && _keyMap.Resolve(new KeyBinding((ushort)e.KeyCode, Shift: e.Shift && !e.Control, Ctrl: e.Control)) is BuiltinTarget { Command: var command }
        && LeftPanelCommands.IsLeftPanelCommand(command)
        && ExecuteLeftPanelCommand(command);

    private bool ExecuteLeftPanelCommand(CommandId command, bool fromSelector = false)
    {
        var result = LeftPanelCommands.Apply(command, _leftPanelShown, _leftPanel.ViewKind, fromSelector);
        if (result.Changed) ApplyLeftPanelState(result.Shown, result.View);
        return true;
    }

    /// <summary>
    /// R-96-2: 左パネルの表示・ビュー・メニュー・設定保存・フォーカスの往復をまとめて反映する。
    /// フォーカスは「隠す直前に左側にいたか」だけで判断する。ファイル側にいたときは何もしないことで
    /// 「ファイル側にいればファイル側のまま」を満たす。
    /// </summary>
    private void ApplyLeftPanelState(bool shown, LeftPanelViewKind view)
    {
        var wasInLeft = _centralDisplay.LeftPanelVisible && _leftPanel.ContainsFocus;

        if (view != _leftPanel.ViewKind) _leftPanel.ShowView(view, LeftPanelViewControl(view));
        if (shown) _centralDisplay.ShowLeft(_leftPanel); else _centralDisplay.HideLeft();

        _leftPanelShown = shown;
        _settings.ShowLeftPanel = shown;
        _settings.LeftPanelView = view;
        // Q10: 表示中かどうかのチェックは親項目に付ける（ドライブバー・アドレスバー・ブックマークバーと同じ見え方）
        _leftPanelMenuItems.Root.Checked = shown;
        // R-96: 非表示中も最後のビューへラジオ印を残す（Views は RadioToolStripMenuItem で相互排他）
        _leftPanelMenuItems.Views[view].Checked = true;
        SaveSettings();   // V-13

        if (shown && wasInLeft) _leftPanel.CurrentView.Focus();
        else if (!shown && wasInLeft) _list.Focus();
        UpdatePreview();
    }

    /// <summary>R-99: プレビューが見えているか。別ビュー・左パネル非表示・最小化では見えない。</summary>
    private bool PreviewVisible => _leftPanelShown && _leftPanel.ViewKind == LeftPanelViewKind.Preview
                                   && WindowState != FormWindowState.Minimized;

    /// <summary>R-99: 見えていれば今のカーソルをすぐ読み、見えなければハンドラーを解放してファイルを離す。</summary>
    private void UpdatePreview()
    {
        if (PreviewVisible) _previewView.SetTarget(PreviewTarget.Of(_list.State.Cursor), immediate: true);
        else _previewView.Unload();
    }

    /// <summary>R-96: Phase 10.2 で中身を持つのは 2 つのツリーだけ。残りは案内だけの控えを使い回す。</summary>
    private Control LeftPanelViewControl(LeftPanelViewKind kind) => kind switch
    {
        LeftPanelViewKind.DriveTree => _driveTree,
        LeftPanelViewKind.DesktopTree => _desktopTree,
        LeftPanelViewKind.Bookmarks => _bookmarksView,
        LeftPanelViewKind.Preview => _previewView,
        _ => _driveTree,
    };

    /// <summary>R-89: カーソル位置の 1 件。親フォルダ項目（とカーソルが無いとき）は今のフォルダ。</summary>
    private Bookmark CursorBookmark() => _list.State.Cursor is { IsParent: false } entry
        ? BookmarkPath.ForRealPath(entry.Kind == EntryKind.Folder ? BookmarkKind.Folder : BookmarkKind.File, entry.FullPath)   // R-147
        : BookmarkPath.ForRealPath(BookmarkKind.Folder, _currentFolder);

    /// <summary>
    /// R-89: バーの末尾（after を渡せばその後ろ、into を渡せばその並びの末尾）に足す。設定の変更なので「元に戻す」の記録には入れない。
    /// into は R-98 のブックマークビューで固定ルートを右クリックしたとき。
    /// </summary>
    private bool AddBookmark(Bookmark bookmark, Bookmark? after = null, List<Bookmark>? into = null)
    {
        if (after is not null && BookmarkRules.Locate(_settings.Bookmarks, after) is var (list, index)) list.Insert(index + 1, bookmark);
        else (into ?? _settings.Bookmarks.Bar).Add(bookmark);
        BookmarkChanged();
        return true;
    }

    /// <summary>R-89: キャンセルを持たないので、閉じ方によらず保存して全ウィンドウのバーを作り直す（V-13）。</summary>
    private bool ShowBookmarkManager()
    {
        using (var dialog = new BookmarkDialog(_settings, _quickAccess, _currentFolder)) dialog.ShowDialog(this);
        BookmarkChanged();
        return true;
    }

    private void BookmarkChanged()
    {
        SaveSettings();   // V-13
        RebuildBookmarkBars();
    }

    private void RebuildBookmarkBar()
    {
        _bookmarkBar.Rebuild(_settings.Bookmarks.Bar, _settings.BookmarkBarStyle, _bookmarkItems);
        _bookmarksView.Rebuild();   // R-98: 共有のブックマークなので、ビューもバーと一緒に全ウィンドウで作り直す
    }

    /// <summary>Q12: ブックマークは全ウィンドウで共有しているので、変えたら全ウィンドウのバーを作り直す。</summary>
    private static void RebuildBookmarkBars()
    {
        foreach (var window in Application.OpenForms.OfType<MainForm>().ToList()) window.RebuildBookmarkBar();
    }

    /// <summary>R-90: 「ブックマーク」メニュー。開くたびに組み直す。バーを隠していても、ここからすべてのブックマークに届く。</summary>
    private ToolStripMenuItem BookmarkMenu()
    {
        var menu = new ToolStripMenuItem("ブックマーク(&B)");
        menu.DropDownItems.Add(BookmarkItems.Placeholder(""));   // 項目が無いと開けない
        ToolStripExtras.EnableWheel(menu.DropDown);
        // 最上位に並ぶのは「その他のブックマーク」。バー・グループと同じく、ここでも並べ替え・出し入れができる（R-89）。
        // 受けるのはその項目の範囲だけ。空のときは落とせない（空の行を常に出すと、使わない人には邪魔になる）
        BookmarkDropZone.Attach(menu.DropDown, _settings.Bookmarks.Other, this, vertical: true);
        menu.DropDownOpening += (_, _) =>
        {
            BookmarkItems.Clear(menu.DropDownItems);
            var manage = new ToolStripMenuItem("ブックマークを管理(&M)...");
            manage.Click += (_, _) => Execute(new BuiltinTarget(CommandId.BookmarkManage), Keys.None);
            var add = new ToolStripMenuItem("現在のフォルダを追加(&A)");
            add.Click += (_, _) => Execute(new BuiltinTarget(CommandId.BookmarkAddCurrentFolder), Keys.None);
            // R-12-2: バーの右クリックからは届くが、メニューバー側に直接の項目が無かった
            var addCursor = new ToolStripMenuItem("カーソル位置の項目を追加(&I)");
            addCursor.Click += (_, _) => Execute(new BuiltinTarget(CommandId.BookmarkAddCursorItem), Keys.None);
            var bar = new ToolStripMenuItem("ブックマークバー");
            bar.DropDownItems.AddRange(_settings.Bookmarks.Bar.Count == 0
                ? [BookmarkItems.EmptySlot()]
                : _bookmarkItems.MenuItems(_settings.Bookmarks.Bar));
            MenuSpacing.Apply(bar.DropDownItems, DeviceDpi);   // グループのメニューと同じ行間・ホイールにそろえる
            ToolStripExtras.EnableWheel(bar.DropDown);
            BookmarkDropZone.Attach(bar.DropDown, _settings.Bookmarks.Bar, this, vertical: true);
            // R-107: 「ブックマークバーへ移動」の直接の項目は置かない。バーへフォーカスして項目をたどるのと、
            // この「ブックマークバー」の中身をたどるのは同じ機能（並びも項目も同じ）なので、そこから届く（R-12-2）
            menu.DropDownItems.AddRange([manage, add, addCursor, new ToolStripSeparator(), bar]);
            if (_settings.Bookmarks.Other.Count > 0)
            {
                menu.DropDownItems.Add(new ToolStripSeparator());
                menu.DropDownItems.AddRange(_bookmarkItems.MenuItems(_settings.Bookmarks.Other));
            }
            MenuSpacing.Apply(menu.DropDownItems, DeviceDpi);   // R-88
        };
        return menu;
    }

    // ---- IBookmarkHost（R-89 / R-91）: バー・メニュー・展開表示の項目を押したとき -----------

    // R-98 / Q52: ブックマークビューから実行したときはフォーカスをビューに残す
    void IBookmarkHost.JumpTo(string folder) => _ = OpenFolderAsync(folder, keepFocus: _bookmarksView.ContainsFocus);

    void IBookmarkHost.OpenFile(string path)
    {
        // R-107: 実行が焦点を動かすことがある（別の窓を前面に出す等）ので、判定は実行前に取っておく。
        // Space は連打できるようバーに留める（利用者の実機確認による決定）ので、戻さない
        var returnToList = _bookmarkBarKeyboard && !BarButton.IsSpaceActivation;
        OpenWithAssociation(path);
        if (returnToList) _list.Focus();
    }

    void IBookmarkHost.Execute(CommandTarget target)
    {
        var returnToList = _bookmarkBarKeyboard && !BarButton.IsSpaceActivation;
        Execute(target, Keys.None);
        if (returnToList) _list.Focus();
    }

    void IBookmarkHost.BookmarkMissing(Bookmark bookmark)
    {
        // R-89: クイックアクセスと同じ「消えた項目を自動で取り除く」に従う
        if (_quickAccess.FixMissingAutomatically && BookmarkRules.Remove(_settings.Bookmarks, bookmark))
        {
            BookmarkChanged();
            return;
        }
        MessageBox.Show(this, $"{BookmarkPath.Display(bookmark)} は見つかりません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // R-147: 保存した式から実パスを作れない項目。取り除かない（別の PC では使えるかもしれない。編集・削除は使える）
    void IBookmarkHost.BookmarkUnusable(Bookmark bookmark)
    {
        var notice = BookmarkPath.Notice(bookmark, Environment.GetEnvironmentVariable) ?? $"{BookmarkPath.Display(bookmark)} は見つかりません。";
        var legacy = PathExpression.Read(bookmark.Target) is null;
        MessageBox.Show(this, notice, "ReTAC", MessageBoxButtons.OK, legacy ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    void IBookmarkHost.PathMissing(string path) =>
        MessageBox.Show(this, $"{path} は見つかりません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    string IBookmarkHost.LabelOf(CommandTarget target) => CommandLabels.Of(target, _settings.ExternalTools);

    string IBookmarkHost.KeyOf(CommandTarget target) =>
        _keyMap.Bindings
            // R-75-1: マウスのボタンは設定ファイル用の表記（XButton1）になり、利用者には読めないので出さない
            .Where(b => Equals(b.Value, target) && b.Key.VirtualKey is not (Vk.MButton or Vk.XButton1 or Vk.XButton2))
            .Select(b => KeySlots.Label(b.Key))
            .OrderBy(label => label.Length)
            .FirstOrDefault() ?? "";

    string? IBookmarkHost.IconPathOf(CommandTarget target) =>
        target is ToolTarget tool && _settings.ExternalTools.FirstOrDefault(t => t.Id == tool.ToolId) is { } t
            ? ToolPath.IconPath(t.Path, Environment.GetEnvironmentVariable)   // R-147: 保存した式のまま ShellIcons へ渡さない
            : null;

    IReadOnlyList<Entry> IBookmarkHost.Enumerate(string folder) => FolderEnumerator.Enumerate(folder, _sortOrder, Include);

    /// <summary>
    /// R-89: バー・ブックマークメニュー・展開表示の右クリック。開いているメニューを閉じずに出す（WinForms の ContextMenuStrip は閉じてしまう）。
    /// フォルダ・ファイルはエクスプローラーのメニューの先頭に ReTAC の項目を差し込み、それ以外は ReTAC の項目だけで出す。
    /// </summary>
    void IBookmarkHost.ShowContextMenu(ToolStripItem? item, Point screen) =>
        // R-106-1: 「アイコンだけ表示」を出すのは、右クリックした項目がバーに直接置いたボタンのときだけ。
        // グループの中・ブックマークメニューの項目は Owner がそのドロップダウンで、バー（ToolStrip）そのものではない
        ShowBookmarkMenu(item?.Tag, into: null, screen, onBar: item?.Owner is BookmarkBar, closing: () =>
        {
            // 選んだ後は開いているメニューを親まで閉じる。ダイアログを出す前・バーを作り直す前に閉じておく
            var top = item;
            while (top?.Owner is ToolStripDropDown { OwnerItem: { } parent }) top = parent;
            (top as ToolStripDropDownItem)?.HideDropDown();
        });

    /// <summary>
    /// R-89 / R-98: ブックマークの右クリックメニューの中身。tag は Bookmark / Entry / null（空いた所）。
    /// into は追加系の行で足す並び（R-98 のビューの固定ルート）。null ならバー。
    /// onBar は右クリックした項目がバーに直接置いたボタンかどうか（R-106-1。「アイコンだけ表示」の出し分けに使う）。
    /// closing は取り消し以外で、選んだ処理の前に呼ぶ。
    /// </summary>
    internal void ShowBookmarkMenu(object? tag, List<Bookmark>? into, Point screen, bool onBar, Action? closing)
    {
        var rows = new List<(string Text, Action? Run, bool Checked)>();
        void Add(string text, Action? run, bool @checked = false) => rows.Add((text, run, @checked));
        var bookmark = tag as Bookmark;
        string[] shellPaths = [];
        switch (tag)
        {
            case Bookmark b:
                // R-147: 使えない項目はジャンプ・シェルのメニューの対象にしない（編集・削除は使える）
                var real = BookmarkPath.Resolve(b, Environment.GetEnvironmentVariable);
                if (b.Kind == BookmarkKind.Folder)
                    Add("このフォルダへジャンプ(&J)", () => { if (real is not null) _ = OpenFolderAsync(real); else ((IBookmarkHost)this).BookmarkUnusable(b); });
                Add("ブックマークを編集(&E)...", () => EditBookmark(b));
                if (onBar) Add("アイコンだけ表示(&L)", () => ToggleIconOnly(b), b.IconOnly);
                Add("ブックマークを削除(&X)", () => { if (BookmarkRules.Remove(_settings.Bookmarks, b)) BookmarkChanged(); });
                if (b.Kind != BookmarkKind.Group) Add("クイックアクセスにも追加(&Q)", () => AddToQuickAccess(b));
                if (real is not null) shellPaths = [real];
                break;
            case Entry entry:
                // 展開表示の中身はブックマークではないので、ジャンプとエクスプローラーのメニューだけ
                if (entry.Kind == EntryKind.Folder) Add("このフォルダへジャンプ(&J)", () => _ = OpenFolderAsync(entry.FullPath));
                shellPaths = [entry.FullPath];
                break;
        }
        if (tag is not Entry)
        {
            // 足した項目は右クリックした項目の後ろへ（空いた所なら末尾）。
            // アクセスキーはエクスプローラーのメニューでよく使われる字（O V F H W A S N T C D R P）を避ける（実機指摘）
            if (rows.Count > 0) Add("", null);
            Add("現在のフォルダを追加(&K)", () => AddBookmark(BookmarkPath.ForRealPath(BookmarkKind.Folder, _currentFolder), bookmark, into));   // R-147
            Add("カーソル位置の項目を追加(&I)", () => AddBookmark(CursorBookmark(), bookmark, into));
            Add("コマンドを追加(&M)...", () => AddCommandBookmark(bookmark, into));
            Add("グループを追加(&G)...", () => AddGroupBookmark(bookmark, into));
            Add("", null);
            Add("ブックマークを管理(&B)...", () => Execute(new BuiltinTarget(CommandId.BookmarkManage), Keys.None));
        }

        // R-141: シェルのメニューが出るフォルダ（ブックマークのフォルダ・展開の中のフォルダ）だけ
        var newWindowFolder = tag switch
        {
            Bookmark { Kind: BookmarkKind.Folder } f => BookmarkPath.Resolve(f, Environment.GetEnvironmentVariable),   // R-147: 使えない項目は null
            Entry { Kind: EntryKind.Folder } e => e.FullPath,
            _ => null,
        };
        var texts = rows.Select(r => r.Text).ToList();
        var checkedFlags = rows.Select(r => r.Checked).ToList();
        var result = SafeShellMenu.Run(this, () => shellPaths.Length > 0
            ? ShellContextMenu.ShowWithItems(Handle, shellPaths, screen.X, screen.Y, texts, checkedFlags,
                newWindowFolder is null ? null : OpenInNewWindowText)   // R-141: フォルダだけ。添字は texts.Count
            : ShellContextMenu.ShowItems(Handle, screen.X, screen.Y, texts, checkedFlags));
        if (result.Outcome == ContextMenuOutcome.Cancelled) return;   // 取り消しなら元のメニューは開いたまま

        closing?.Invoke();
        // 選んだ処理は後に回す。ここは右クリックした項目の MouseUp の中なので、その場で削除してバーを作り直すと、
        // 処理中の項目ごと捨てることになり、閉じたメニューの跡がファイルリストに残った（実機指摘）
        if (result.Outcome == ContextMenuOutcome.AppItem && result.AppItem == rows.Count && newWindowFolder is not null)
            BeginInvoke(() => OpenInNewWindow(newWindowFolder));
        else if (result.Outcome == ContextMenuOutcome.AppItem && rows[result.AppItem].Run is { } run) BeginInvoke(run);
    }

    BookmarkSet IBookmarkHost.Bookmarks => _settings.Bookmarks;

    // ドロップを受けたメニューもバーの作り直しで捨てるので、ドロップの処理を抜けてから作り直す
    void IBookmarkHost.BookmarksChanged() => BeginInvoke(BookmarkChanged);

    void IBookmarkHost.ShowStatus(string text) => _statusBar.ShowMessage(text);

    /// <summary>R-26-2: 起動引数が開けなかったことなど、起動直後に出す知らせ。</summary>
    internal void ShowStatusMessage(string text) => _statusBar.ShowMessage(text);

    // ブックマークのフォルダとその中のメニューの両方がここを通る
    void IBookmarkHost.TransferDropped(string[] files, string destination, DragDropEffects allowed, bool ctrl, bool shift, BookmarkDropMode mode) =>
        AcceptDrop(DropReceptacle.BookmarkFolder, files, destination, allowed, ctrl, shift, mode);

    void IBookmarkHost.TransferVirtual(VirtualItems items, string destination, DragDropEffects allowed) =>
        AcceptVirtualDrop(DropReceptacle.BookmarkFolder, items, destination, allowed);

    /// <summary>
    /// R-111-2 / INV-RIGHT-DROP-SAME-ROUTE: ReTAC の受け口に落とされたファイルを、受け口ごとの経路へ渡す。
    /// 右ボタンなら、ドロップの処理の中で同期してメニューを出し、選んだ操作を修飾キーに読み替えて、左ボタンと同じ経路へ渡す。
    /// 右ボタンのドロップでは、受け口がドラッグ元へ None を返す（ReTAC が自分で転送するので、元のファイルを消させない。T6）。
    /// 修飾キーは受け口がドロップの時点で読んで渡す（後に回すと利用者はキーを離している）。
    /// </summary>
    private void AcceptDrop(DropReceptacle receptacle, string[] files, string destination, DragDropEffects allowed, bool ctrl, bool shift,
        BookmarkDropMode mode = BookmarkDropMode.Standard)
    {
        if (files.Length == 0) return;
        var plan = DropRouting.Plan(receptacle, ShellDrag.InProgress, DragButtonState.Right);
        if (plan.ShowMenu)
        {
            if (DropRouting.Menu(files[0], destination, allowed.HasFlag(DragDropEffects.Copy), allowed.HasFlag(DragDropEffects.Move),
                    allowed.HasFlag(DragDropEffects.Link)) is not { } model) return;
            var choice = DropMenu.Show(Handle, model, Cursor.Position);
            if (choice == DropChoice.Cancel) return;
            if (choice == DropChoice.Link) { CreateShortcutsAt(files, destination); return; }
            (ctrl, shift, mode) = AfterMenu(choice);
        }
        if (plan.Route == DropRoute.Dialog) TransferDropped(files, destination, allowed, ctrl, shift, mode);
        else DropInto(destination, files, allowed, ctrl, shift);
    }

    /// <summary>
    /// R-146-1: 書庫の中など、パスを持たない項目が落とされた。右ボタンのメニューまではドロップの中で済ませ、
    /// Windows のコピーで宛先へ渡す処理を後に回す（ドラッグ元を待たせない）。items の解放（識別子のメモリだけ。ファイルは消さない）はここが引き受ける。
    /// </summary>
    private void AcceptVirtualDrop(DropReceptacle receptacle, VirtualItems items, string destination, DragDropEffects allowed)
    {
        var handedOver = false;
        try
        {
            var copyAllowed = allowed.HasFlag(DragDropEffects.Copy);
            var plan = DropRouting.Plan(receptacle, fromReTAC: false, DragButtonState.Right);
            // S1: コピーだけ。メニューでも移動・ショートカットは選べない
            if (DropRules.DecideVirtual(copyAllowed) == DropAction.None
                || plan.ShowMenu && (DropRouting.VirtualMenu(copyAllowed) is not { } model || DropMenu.Show(Handle, model, Cursor.Position) != DropChoice.Copy))
                return;   // finally が解放する
            BeginInvoke(() =>
            {
                try
                {
                    Activate();   // パスワードの画面・ダイアログがドロップ元の窓の後ろに隠れないように
                    if (plan.Route == DropRoute.Dialog) CopyFromArchiveViaDialog(items, destination);
                    else CopyFromArchive(items, destination);
                }
                finally { items.Dispose(); }
            });
            handedOver = true;   // BeginInvoke に渡した後は、渡した先が解放する
        }
        finally { if (!handedOver) items.Dispose(); }   // メニューの表示や BeginInvoke が例外でも解放する
    }

    /// <summary>書庫の項目のコピーの段階。Preparing は操作の作成と項目の登録、Running は Execute（Windows の画面が出る）。</summary>
    internal enum ArchiveCopyPhase { Preparing, Running }

    /// <summary>
    /// R-146-1: ReTAC が警告を出すか。Windows の画面が出る前の失敗（Preparing）だけ出す。
    /// 実行中（Running）の失敗は、中止・パスワード・一部成功の後の失敗を含め、Windows が画面で知らせるので出さない。
    /// 一部成功の後の失敗は、例外からは区別が付かないので Running として同じに扱う。
    /// </summary>
    internal static bool ShouldWarnArchiveCopy(ArchiveCopyPhase phase, Exception ex) =>
        phase == ArchiveCopyPhase.Preparing && IsArchiveCopyFailure(ex);

    /// <summary>
    /// R-146-1: 書庫の中の項目を、Windows のコピーで宛先へ直接コピーする。ReTAC はここで何も消さず、移さない。
    /// 衝突・進捗・パスワードの入力は Windows の画面（silentOverwrite: false。noUi にしない）。
    /// 元に戻すの記録には載せない（RunOperation を使わない。R-84）。完了の知らせ（R-129）も出さない。
    /// </summary>
    private void CopyFromArchive(VirtualItems items, string destination)
    {
        string? warning;
        using (var running = s_quitGate.BeginOperation())   // R-109-3: コピーの途中でアップデータの終了依頼を受けない
        {
            ShellFileOperation? operation = null;
            try
            {
                warning = RunArchiveCopy(() =>
                {
                    operation = ShellFileOperation.ForArchiveCopy(Handle);   // S2: 衝突は Windows の確認画面
                    foreach (var item in items.Items) operation.CopyIdList(item.IdList, destination);   // 安全: 書庫の項目を宛先へ複製するだけ。宛先の既存のファイルは Windows の確認画面を経る。ReTAC は何も消さない
                    return operation.Execute;
                });
            }
            finally
            {
                // どの経路でも解放する（Unadvise と COM の解放）。解放の失敗は Windows の処理の後始末なので、ReTAC の警告は出さない（R-146-1）
                try { operation?.Dispose(); }
                catch (Exception ex) when (IsArchiveCopyFailure(ex)) { }
            }
        }
        if (warning is not null) MessageBox.Show(this, warning, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Reload();
    }

    private static bool IsArchiveCopyFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException;

    /// <summary>
    /// R-146-1: 準備（操作の作成と項目の登録）と実行を分けて行い、ReTAC が出す警告の文を返す（無ければ null）。
    /// 準備の失敗だけ警告する。実行（prepare が返した execute）の失敗は Windows が画面で知らせるので返さない。
    /// 利用者の中止は execute が false を返すだけで、例外にならない。これも警告しない。
    /// </summary>
    internal static string? RunArchiveCopy(Func<Func<bool>> prepare)
    {
        var phase = ArchiveCopyPhase.Preparing;
        try
        {
            var execute = prepare();
            phase = ArchiveCopyPhase.Running;   // ここから先は Windows の画面が失敗を知らせる
            execute();
            return null;
        }
        catch (Exception ex) when (IsArchiveCopyFailure(ex))
        {
            return ShouldWarnArchiveCopy(phase, ex) ? ex.Message : null;   // できた分は宛先に残りうる
        }
    }

    /// <summary>
    /// R-146-1: 宛先入りのダイアログを経る受け口（R-93 / R-97-3）。宛先の初期値は入れるが、差分の選択肢は出さない。
    /// 宛先が無いときの選択肢は「フォルダを新しく作成する」だけ。作ったフォルダは元に戻すの記録に載せない。
    /// </summary>
    private void CopyFromArchiveViaDialog(VirtualItems items, string preset)
    {
        var what = items.Items.Count == 1 ? items.Items[0].Name : $"{items.Items.Count} 個の項目";
        var folder = _currentFolder;
        while (true)
        {
            using var dialog = new PathInputDialog(
                "ファイルのコピー",
                heading: $"{what} のコピー先は？",
                preset: preset,
                _history, _quickAccess, folder,
                acceptText: "OK",
                hints: ["Shift+Enter:フォルダ参照   ↑:フォルダ履歴   ↓:クイックアクセス"],
                optionText: DifferentialOptionAvailable(virtualSource: true) ? DifferentialOptionText : null);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            if (dialog.Path.Length == 0)
            {
                MessageBox.Show(this, "コピー先を指定してください。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                continue;
            }
            if (PathResolver.Resolve(folder, dialog.Path, Environment.GetEnvironmentVariable) is not { } destination)
            {
                MessageBox.Show(this, $"{dialog.Path} は宛先として解決できません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                continue;
            }
            if (!Directory.Exists(destination))
            {
                if (AskMissingDestination(destination, moving: false, renameAllowed: false) != MissingDestination.CreateFolder) return;
                try { Directory.CreateDirectory(destination); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            _history.Remember(destination);
            CopyFromArchive(items, destination);
            return;
        }
    }

    /// <summary>R-111-2 / R-140: 右ボタンのメニューで選んだ操作は修飾キーに読み替え、フォルダの指定は戻す（選んだ操作に従う）。</summary>
    internal static (bool Ctrl, bool Shift, BookmarkDropMode Mode) AfterMenu(DropChoice choice)
    {
        var (ctrl, shift) = DropRouting.ModifiersFor(choice);
        return (ctrl, shift, BookmarkDropMode.Standard);
    }

    /// <summary>
    /// R-93: ブックマークのフォルダ・パンくずの段へ落とされた。宛先を入れたコピー／移動のダイアログを、コピー → 移動の順に出す。
    /// 振り分けは DragDrop のイベントの中（ここ）で済ませる。修飾キーは呼び出し側がドロップの時点で読んで渡す。
    /// ダイアログは BeginInvoke で後に回す（ドロップ元のエクスプローラーを待たせない。メニューやバーの作り直しとも衝突しない）。
    /// </summary>
    private void TransferDropped(string[] files, string destination, DragDropEffects allowed, bool ctrl, bool shift, BookmarkDropMode mode)
    {
        var (copies, moves) = DropRules.SplitFixed(mode, files, destination, ctrl, shift,
            copyAllowed: allowed.HasFlag(DragDropEffects.Copy), moveAllowed: allowed.HasFlag(DragDropEffects.Move));
        if (copies.Count == 0 && moves.Count == 0) return;

        // R-84: 後に回した処理は DropInto の包みの外になるので、中身全体をここで 1 件の記録にする。
        // コピーを終えた後で移動を取り消しても、コピーの分は同じ記録に残り Ctrl+Z 1 回で戻る
        BeginInvoke(() => Recording(() =>
        {
            Activate();   // ダイアログがドロップ元の窓の後ろに隠れないように
            if (copies.Count > 0 && TransferCore(moving: false, copies, destination) == TransferStep.Cancelled) return true;
            if (moves.Count > 0) TransferCore(moving: true, moves, destination);
            return true;
        }));
    }

    private void EditBookmark(Bookmark bookmark)
    {
        using var dialog = new BookmarkEntryDialog(bookmark, _currentFolder, _settings.ExternalTools, ((IBookmarkHost)this).LabelOf);
        if (dialog.ShowDialog(this) == DialogResult.OK) ReplaceBookmark(bookmark, dialog.Bookmark);
    }

    /// <summary>R-106-1: 右クリックの「アイコンだけ表示」。編集画面を経由せず、その場で切り替えて保存する。</summary>
    private void ToggleIconOnly(Bookmark bookmark) => ReplaceBookmark(bookmark, bookmark with { IconOnly = !bookmark.IconOnly });

    /// <summary>置き換えて保存し全ウィンドウのバーを作り直す、共通の経路（EditBookmark / ToggleIconOnly で使う）。</summary>
    private void ReplaceBookmark(Bookmark original, Bookmark replacement)
    {
        // 開いている間に別の窓で消されていたら何もしない
        if (BookmarkRules.Locate(_settings.Bookmarks, original) is not var (list, index)) return;
        list[index] = replacement;
        BookmarkChanged();
    }

    private void AddCommandBookmark(Bookmark? after, List<Bookmark>? into)
    {
        if (CommandPickerDialog.Pick(this, _settings.ExternalTools) is not { } target) return;
        // R-106-2: 名前は空でも登録できるが、編集しやすいようコマンドの名前を初期値として入れる
        AddBookmark(new Bookmark(CommandLabels.Of(target, _settings.ExternalTools), BookmarkKind.Command, target.Serialize()), after, into);
    }

    private void AddGroupBookmark(Bookmark? after, List<Bookmark>? into)
    {
        using var dialog = new BookmarkEntryDialog(new Bookmark("", BookmarkKind.Group, Children: []), _currentFolder,
                                                   _settings.ExternalTools, ((IBookmarkHost)this).LabelOf, isEdit: false);
        if (dialog.ShowDialog(this) == DialogResult.OK) AddBookmark(dialog.Bookmark, after, into);
    }

    private void AddToQuickAccess(Bookmark bookmark)
    {
        // R-147: 保存した値をそのまま写す。使えない値・旧設定の値は追加しない
        var (entry, error) = QuickAccessPath.FromBookmark(bookmark, Environment.GetEnvironmentVariable);
        if (entry is null)
        {
            MessageBox.Show(this, error, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_quickAccess.Add(entry))
        {
            MessageBox.Show(this, "クイックアクセスに登録済みです。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        SaveSettings();   // V-13
    }

    private void ApplyTopRow()
    {
        _topRow.SetParts(_driveBarShown, _addressBarShown);
        _bookmarkBar.SetRowHeight(_topRow.RowHeight, _topRow.SideMargin);   // 上部の行を隠しても揃える
        ArrangeDocks();
    }

    /// <summary>R-87: アドレスバーの Enter / Ctrl+Enter。見つからなければダイアログのように出し直さず、入力を残す。</summary>
    private void OnAddressJump(string text, bool explorer)
    {
        if (JumpInput.Decide(_currentFolder, text, Directory.Exists, File.Exists, Environment.GetEnvironmentVariable) is not { } target)
        {
            _addressBar.ShowNotFound();
            _statusBar.ShowMessage($"{text} は見つかりません");
            return;
        }
        _addressBar.EndEdit();
        JumpTo(target, explorer);
        // エクスプローラーで開いたときは OpenFolderAsync を通らないので、ここでリストへ戻す。
        // フォルダへ移ったときは OpenFolderAsync の末尾がリストへ戻す
        if (explorer) _list.Focus();
    }

    private bool SelectDriveInModal(Point? below = null)
    {
        var path = DriveSelectForm.Pick(this, _list, _settings.ToHiddenDrives(), _settings.ShowDesktopButton, _currentFolder, below);
        _list.Focus();
        if (path is not null) OnDriveChosen(path);
        return true;
    }

    /// <summary>「フォルダ ＞ ドライブの選択」サブメニュー（R-104-1）。表示・行き先はドライブバーのボタンと同じ計算を使い回す。</summary>
    private IReadOnlyList<ToolStripItem> DriveMenuItems()
    {
        return _driveBar.Entries().Select(entry =>
        {
            var text = entry.DriveLetter is { } letter ? $"&{letter}:" : entry.Label.Replace("&", "&&");
            var item = new ToolStripMenuItem(text);
            item.Click += (_, _) => OnDriveChosen(entry.Path);
            return item;
        }).ToList();
    }

    /// <summary>
    /// ドロップされたファイルをフォルダへ入れる（T8-2 / T8-3）。
    /// コピーか移動かは Windows の作法に合わせて <see cref="DropRules"/> が決める。
    /// </summary>
    private void DropInto(string destinationFolder, string[] files, DragDropEffects allowed, bool ctrl, bool shift) => _ = Recording(() =>
    {
        // 衝突すると確認ダイアログを出す。ドロップ元（エクスプローラー）が前面のままだと
        // ダイアログがその後ろに隠れて、固まったように見える
        Activate();

        // R-78: 表示（DropFeedback）と同じく、ドラッグ元が許す効果に合わせる。
        // 修飾キーは受け口がドロップの時点で読んだ値か、右ボタンのメニューで選んだ操作（R-111-2）。ここで ModifierKeys を読むと、メニューの選択が効かない
        var (copies, moves) = DropRules.Split(files, destinationFolder, ctrl, shift,
            copyAllowed: allowed.HasFlag(DragDropEffects.Copy), moveAllowed: allowed.HasFlag(DragDropEffects.Move));
        if (copies.Count == 0 && moves.Count == 0) return true;

        // 衝突の扱いは C / M と同じにする（R-41-4）。ドロップだからと OS の
        // 置換確認に落ちると、同じ「移動」なのに経路で挙動が変わってしまう。
        // A-01: ドロップしてもマークは動かさない
        if (copies.Count > 0) ExecuteTransfer(copies, destinationFolder, moving: false, differentialOnly: false);
        if (moves.Count > 0) ExecuteTransfer(moves, destinationFolder, moving: true, differentialOnly: false);

        Reload();
        return true;
    });

    /// <summary>
    /// クリップボードへ（`Ctrl+C` / `Ctrl+X`・0xE122 / 0xE123）。
    /// エクスプローラーと相互にやり取りできるよう、シェルと同じ形式で入れる。
    /// </summary>
    private bool ClipboardPut(bool cut)
    {
        var targets = CommandTargets();
        if (targets.Count == 0) return true;

        var paths = new System.Collections.Specialized.StringCollection();
        foreach (var target in targets) paths.Add(target.FullPath);

        var data = new DataObject();
        data.SetFileDropList(paths);
        // 切り取りか複写かは "Preferred DropEffect" で伝えるのがシェルの作法
        var effect = BitConverter.GetBytes((int)(cut ? DragDropEffects.Move : DragDropEffects.Copy));
        data.SetData("Preferred DropEffect", new MemoryStream(effect));
        TryClipboard(() => Clipboard.SetDataObject(data, copy: true));
        return true;
    }

    /// <summary>クリップボードから貼り付け（`Ctrl+V`・0xE125）。貼り付け先は常にカレントフォルダ。</summary>
    private bool ClipboardPaste()
    {
        IDataObject? data = null;
        if (!TryClipboard(() => data = Clipboard.GetDataObject())) return true;
        if (data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            // R-146-1: エクスプローラーでコピー・切り取りした書庫の中の項目。切り取りでもコピーにし、エクスプローラーへは何も伝えない（S1）
            if (DropData.CaptureVirtual(data) is { } items)
                using (items) CopyFromArchive(items, _currentFolder);
            return true;
        }

        var cut = data.GetData("Preferred DropEffect") is MemoryStream stream
                  && stream.Length >= 4
                  && (BitConverter.ToInt32(stream.ToArray(), 0) & (int)DragDropEffects.Move) != 0;

        // ReTAC の中で貼り付ける以上、C / M と同じ動きを期待される（R-41-4）
        ExecuteTransfer(paths, _currentFolder, moving: cut, differentialOnly: false);

        Reload();
        return true;
    }

    /// <summary>
    /// 右クリックの振り分け。
    /// 選択済みの項目の上ならシェルのメニュー、選択されていない名前の上なら `G` のポップアップ、
    /// 行頭アイコンの上なら選択してからシェルのメニュー。
    /// </summary>
    private void OnRightClick(FileListView.RightClick click)
    {
        var state = _list.State;

        // 項目の上でない（親フォルダ項目・余白）ときだけ ReTAC のコマンド一覧を出す
        if (click.Index < 0 || state.Entries[click.Index].IsParent)
        {
            // R-79: マウスで開いたので、右クリックした位置に出す
            // R-81: Shift 付きならエクスプローラーの背景のメニュー（「新規作成」を含む）
            if (click.Shift) ShowFolderBackgroundMenu(click.ScreenPoint);
            else ShowCommandPopup(_list.PointToClient(click.ScreenPoint));
            return;
        }

        // エクスプローラーと同じく、右クリックした項目にカーソルを移す。
        // 何に対するメニューなのかが目で分かる。マークは動かさない（左クリックだけ）
        _list.MoveCursorTo(click.Index);
        RefreshStatus();

        // 項目の上なら、マークの有無に関わらずシェルのメニュー
        var targets = state.Marks.Count > 0
            ? state.EffectiveTarget().Select(e => e.FullPath).ToList()   // R-10
            : [state.Entries[click.Index].FullPath];

        ShowShellContextMenu(targets, click.ScreenPoint, OpenInNewWindowApplies(state.Marks.Count > 0
            ? state.EffectiveTarget().ToList() : [state.Entries[click.Index]]));
    }

    /// <summary>シェルのコンテキストメニュー（0x8328）。書庫の圧縮・解凍はここから WinRAR へ委譲する。</summary>
    private bool ShowShellContextMenu(Point screenPoint) =>
        ShowShellContextMenu(_list.State.EffectiveTarget().Select(e => e.FullPath).ToList(), screenPoint,
            OpenInNewWindowApplies(_list.State.EffectiveTarget().ToList()));

    /// <param name="offerNewWindow">R-141: 「新しいReTACで開く」を出す。選ばれたら targets[0] を新しいウィンドウで開く</param>
    private bool ShowShellContextMenu(IReadOnlyList<string> targets, Point screenPoint, bool offerNewWindow = false)
    {
        if (targets.Count == 0) return false;

        var result = SafeShellMenu.Run(this, () => ShellContextMenu.Show(Handle, targets, screenPoint.X, screenPoint.Y,
            offerNewWindow ? OpenInNewWindowText : null));   // V-04
        if (offerNewWindow && result.Outcome == ContextMenuOutcome.AppItem) OpenInNewWindow(targets[0]);

        // メニューから削除・改名が行われることがあるので開き直す（自動更新でも拾えるが確実に）
        Reload();
        return true;
    }

    /// <summary>
    /// R-81: 今いるフォルダの背景のメニュー。作成で項目がちょうど 1 つ増えたら、そこにカーソルを合わせる。
    /// 名前の変更は開かない（作った直後は OS の既定の名前。変えたいときは N）。
    /// マークは名前で引き継ぐ（OpenFolderAsync に名前だけを渡すとマークが消える）。
    /// </summary>
    private bool ShowFolderBackgroundMenu(Point screenPoint)
    {
        if (_currentFolder.Length == 0) return false;
        var folder = _currentFolder;
        var before = NamesIn(folder);
        var marks = _list.State.Marks
            .Select(i => _list.State.Entries[i].Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        SafeShellMenu.Run(this, () => ShellContextMenu.ShowFolderBackground(Handle, folder, screenPoint.X, screenPoint.Y));   // V-04

        // 作成が非同期で、まだ項目ができていなければ増えた名前は見つからない。
        // そのときは自動更新（R-23）で後から現れるので、カーソルは合わせない
        var after = before is null || !PathEquals(folder, _currentFolder) ? null : NamesIn(folder);
        List<string> added = after is null ? [] : [.. after.Except(before!, StringComparer.OrdinalIgnoreCase)];
        return added.Count == 1 ? Reload(added[0], marks) : Reload();
    }

    /// <summary>フォルダ直下の名前（隠し・システム属性を含む）。読めなければ null。</summary>
    private static HashSet<string>? NamesIn(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder)
                .Select(path => Path.GetFileName(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>名前を指定し実行（`X` / 0x82E9）。作業ディレクトリはカレントフォルダ（R-54-2）。</summary>
    private bool RunCommandLine()
    {
        // R-46-4: カーソル位置のエントリ名をプリセット。親フォルダ項目なら空のまま
        var preset = _list.State.Cursor is { IsParent: false } cursor ? cursor.Name : "";

        var folder = _currentFolder;   // R-7: ダイアログの間に移動が終わっても、始めたフォルダで実行する
        using var dialog = new RunDialog(preset, _commandHistory);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.CommandLine.Length == 0) return true;

        var commandLine = dialog.CommandLine;
        try
        {
            // UseShellExecute: パスの通ったコマンド名も、拡張子つきのファイル名も同じように扱える
            Process.Start(new ProcessStartInfo(commandLine)
            {
                UseShellExecute = true,
                WorkingDirectory = folder,
                WindowStyle = dialog.WindowStyle,
            });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return true;
        }

        _commandHistory.Remove(commandLine);
        _commandHistory.Insert(0, commandLine);
        return true;
    }

    /// <summary>R-56-3: 10 件以上を一度に開くときは実行前に確認する。</summary>
    private bool ConfirmManyWindows(int count)
    {
        if (!LaunchTargets.NeedsConfirmation(count)) return true;
        return MessageBox.Show(this, $"{count} 個のウィンドウが開きます。よろしいですか。",
            "ReTAC", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
    }

    /// <summary>R-102-3: 設定画面は ReTAC 全体で 1 つ。2 つ開くと、後の確定が先の確定を消し、外部ツールの番号も重なる。</summary>
    private static SettingsDialog? s_settings;

    /// <summary>統合した設定画面（R-102-2）。6 つの旧コマンドと、新しい「設定」「ファイルビューの設定」コマンドの共通の入口。</summary>
    private bool ShowSettings(SettingsPage page)
    {
        if (s_settings is { Owner: { } owner })
        {
            if (owner.WindowState == FormWindowState.Minimized) owner.WindowState = FormWindowState.Normal;
            SetForegroundWindow(GetLastActivePopup(owner.Handle));   // 設定画面から開いたダイアログがあれば、それを前に出す
            return true;
        }
        // R-108: _list.Theme は OS の色で解決済み。それを渡すと OS の色が独自の配色として保存される
        var draft = SettingsDraft.From(_settings, _keyMap, _settings.ToTheme(), _quickAccess);
        using var dialog = new SettingsDialog(draft, page, _currentFolder, ApplySettings, _history, _quickAccess);
        s_settings = dialog;
        try { dialog.ShowDialog(this); }
        finally { s_settings = null; }
        return true;
    }

    /// <summary>
    /// 下書きの確定（R-102-3）。実体への書き込みは <see cref="SettingsDraft.CommitTo"/> がまとめて行うので、
    /// ここは画面への反映（配色・フォント・ドライブバー・キーマップ）と保存・メニューの作り直しだけを行う。
    /// </summary>
    private bool ApplySettings(SettingsDraft draft)
    {
        var result = draft.CommitTo(_settings, _quickAccess);

        // 行の高さと列幅はフォントから再計算される（R-66-3）。モードの切り替えは再起動で反映する（R-108）。
        // 確定後の設定から作るので、8 色は起動時の側の組だけが画面に出る（R-108-2）
        _list.Theme = _settings.ToScreenTheme(Program.StartupColorMode, Program.StartupOs);
        ApplyLeftPanelFont(draft.Theme);   // R-101
        _driveBar.SetVisibility(draft.HiddenDrives, draft.ShowDesktopButton);
        // R-36: 複数ウィンドウが同じ AppSettings を共有している。この窓の _keyMap は
        // 他の窓での変更を反映していない古いものかもしれないので、保存前の設定から作り直す
        _keyMap = _settings.ToKeyMap();
        // R-110 / R-112: ファイルビューの設定は全ウィンドウで共有している。表示中の系統の値を当てる
        ApplyViewToAll();
        ApplyView();

        SaveSettings();   // V-13
        if (result.ExternalToolsChanged || result.KeyBindingsChanged) RebuildMenus();
        return true;
    }

    /// <summary>
    /// 外部ツールの一覧はウィンドウ間で共有している（同じ AppSettings）。全ウィンドウのメニューを作り直す。
    /// キーマップはウィンドウごとに持つので、保存済みの設定から読み直す。読み直さないと、削除したツールの割り当てが
    /// 他のウィンドウに残り、そのウィンドウでキー割り当てを OK したときに設定ファイルへ書き戻される（F-01）。
    /// </summary>
    private static void RebuildMenus()
    {
        foreach (var window in Application.OpenForms.OfType<MainForm>().ToList())
        {
            window._keyMap = window._settings.ToKeyMap();
            window.RebuildMenu();
            window.RebuildBookmarkBar();   // ツールチップのキー・ツールの名前
        }
    }

    private void RebuildMenu()
    {
        Controls.Remove(_menu);
        _menu.Dispose();
        CreateMenu();
        _leftPanel.SetKeyMap(_keyMap);
        ArrangeDocks();
    }

    /// <summary>メニューを作る 1 か所（コンストラクタとキー割り当て・外部ツールの変更後）。</summary>
    [MemberNotNull(nameof(_menu), nameof(_driveBarMenuItem), nameof(_addressBarMenuItem), nameof(_bookmarkBarMenuItem), nameof(_leftPanelMenuItems))]
    private void CreateMenu()
    {
        var dynamicContent = new MenuDynamicContent(
            SortMenuItems, FileTypeMenuItems, QuickAccessMenuItems, FolderHistoryMenuItems,
            () => _history.Clear(), DriveMenuItems);
        _menu = MenuBar.Create(target => Execute(target, Keys.None), _keyMap, _settings.ExternalTools, dynamicContent,
            out _driveBarMenuItem, out _addressBarMenuItem, out _bookmarkBarMenuItem, out _leftPanelMenuItems, UndoDescription);
        _driveBarMenuItem.Checked = _driveBarShown;
        _addressBarMenuItem.Checked = _addressBarShown;
        _bookmarkBarMenuItem.Checked = _bookmarkBarShown;
        // R-112-4: 表示モードのラジオは開くたびに今の値で付け直す（別のウィンドウで変えても合う）。
        // 見出しの文字（アクセスキー）を変えても外れないよう、中のコマンドで探す
        var fileViewPanel = _menu.Items.Cast<ToolStripMenuItem>().SelectMany(top => top.DropDownItems.OfType<ToolStripMenuItem>())
            .First(item => item.DropDownItems.OfType<ToolStripMenuItem>().Any(child => child.Tag is CommandId.ViewList));
        fileViewPanel.DropDownOpening += (_, _) =>
        {
            foreach (var item in fileViewPanel.DropDownItems.OfType<RadioToolStripMenuItem>())
                if (item.Tag is CommandId command && ViewModeCommands.Target(command) is { } mode)
                    item.Checked = mode == _settings.ViewMode;
        };
        // R-141-1: 「ファイル」を開くたびに、カーソルがフォルダかで灰色を決める
        var fileMenu = _menu.Items.Cast<ToolStripMenuItem>()
            .First(top => top.DropDownItems.OfType<ToolStripMenuItem>().Any(child => child.Tag is CommandId.OpenCursorFolderInNewWindow));
        fileMenu.DropDownOpening += (_, _) =>
            fileMenu.DropDownItems.OfType<ToolStripMenuItem>().First(child => child.Tag is CommandId.OpenCursorFolderInNewWindow).Enabled =
                _list.State.Cursor is { } cursor && OpenInNewWindowApplies([cursor]);
        // R-96-2: RebuildMenu は項目を作り直すので、このウィンドウの状態を毎回このメニューへ映す
        _leftPanelMenuItems.Root.Checked = _leftPanelShown;
        _leftPanelMenuItems.Views[_leftPanel.ViewKind].Checked = true;
        // R-90: 「ツール」の前に「ブックマーク」。中身は MainForm の状態（ブックマーク・今のフォルダ）に依るのでここで足す
        var tools = _menu.Items.Cast<ToolStripItem>().First(item => item.Text == "ツール(&T)");
        _menu.Items.Insert(_menu.Items.IndexOf(tools), BookmarkMenu());
        // メニューバーの項目は既定で「»」に回らない（Overflow.Never）。狭いウィンドウでも届くようにする（実機指摘）
        foreach (ToolStripItem item in _menu.Items) item.Overflow = ToolStripItemOverflow.AsNeeded;
        Controls.Add(_menu);
        MainMenuStrip = _menu;
    }

    /// <summary>R-82: 「編集」メニューの「元に戻す」に出す、最新の記録の説明。無ければ null</summary>
    private static string? UndoDescription() => UndoHost.History.Peek() is { } record ? UndoText.Describe(record) : null;

    /// <summary>R-101: 左パネルのフォントを、欄と 4 つのビューすべてに配る。
    /// 表示していないビューは _leftPanel の子ではないので、親からの継承では届かない。
    /// 行の高さは LeftPanel の選択欄・プレビューのファイル名欄が FontChanged で測り直す（R-96 / R-66）。</summary>
    private void ApplyLeftPanelFont(Rendering.Theme theme)
    {
        LeftPanel.ApplyFont(_leftPanel, theme);
        foreach (var kind in Enum.GetValues<LeftPanelViewKind>())
            LeftPanel.ApplyFont(LeftPanelViewControl(kind), theme);
    }

    /// <summary>バージョン情報（0xE140）。アイコンと版を出すだけ。</summary>
    private bool ShowAbout()
    {
        using var dialog = new AboutDialog();
        dialog.ShowDialog(this);
        return true;
    }

    /// <summary>表示するファイルタイプの設定（0x82FF）。16.4 節の 7 項目。</summary>
    private bool ShowFileTypeSettings()
    {
        using var dialog = new FileTypeDialog(_fileTypes);
        if (dialog.ShowDialog(this) != DialogResult.OK) return true;
        return ApplyFileTypeChange();
    }

    /// <summary>表示するファイルタイプの設定ダイアログの OK と、サブメニューのチェックが共有する反映処理（R-104-1）。
    /// _fileTypes 自体は呼び出し側が先に書き換えてから呼ぶ。</summary>
    private bool ApplyFileTypeChange()
    {
        SaveSettings();   // V-13
        return Reload();
    }

    /// <summary>「表示 ＞ 表示するファイルタイプ」サブメニュー（R-104-1）。開くたびに今の設定でチェックを作り直す。</summary>
    private IReadOnlyList<ToolStripItem> FileTypeMenuItems()
    {
        return
        [
            FileTypeCheck("フォルダ(&D)", () => _fileTypes.Folders, v => _fileTypes.Folders = v),
            FileTypeCheck("プログラム(&P)", () => _fileTypes.Programs, v => _fileTypes.Programs = v),
            FileTypeCheck("関連付けファイル(&A)", () => _fileTypes.Associated, v => _fileTypes.Associated = v),
            FileTypeCheck("書庫ファイル(&R)", () => _fileTypes.Archives, v => _fileTypes.Archives = v),
            FileTypeCheck("その他のファイル(&O)", () => _fileTypes.Others, v => _fileTypes.Others = v),
            FileTypeCheck("システムファイル(&S)", () => _fileTypes.SystemFiles, v => _fileTypes.SystemFiles = v),
            FileTypeCheck("隠しファイル(&H)", () => _fileTypes.HiddenFiles, v => _fileTypes.HiddenFiles = v),
        ];

        ToolStripMenuItem FileTypeCheck(string text, Func<bool> get, Action<bool> set)
        {
            var item = new ToolStripMenuItem(text) { Checked = get() };
            item.Click += (_, _) => { set(!get()); ApplyFileTypeChange(); };
            return item;
        }
    }

    /// <summary>
    /// `G`（ポップアップメニュー・0x831C / R-38）。既定構成は 5-5 節。
    /// 書庫 2 項目・同じ拡張子で絞込み（S-19）・ファイル情報（スコープ外）を除く。
    /// よく使う設定はここからも開けるようにする（メニューバーの「設定(&amp;O)」が正規の入口）。
    /// </summary>
    /// <param name="anchor">
    /// R-79: 出す位置（リストのクライアント座標）。右クリックで開いたときはその位置、
    /// 省略したら（キー・メニューバー・マウスボタンの割り当て）カーソル行の直下（N-06）
    /// </param>
    private bool ShowCommandPopup(Point? anchor = null)
    {
        var at = anchor ?? _list.PopupAnchor();
        List<(string, Action)> items =
        [
            ("全選択＆選択解除", () => { _list.State.ToggleAllMarks(); _list.Invalidate(); RefreshStatus(); }),
            ("同じ拡張子を選択", () => { _list.State.MarkBySameExtension(); _list.Invalidate(); RefreshStatus(); }),
            ("", () => { }),
            // F-08: 固定の項目の番号がツールの数でずれないよう、ツールはサブメニューにまとめる
            // R-79: 2 段目も 1 段目と同じ位置に出す。後から開くので、位置は引数で引き継ぐ
            ("外部ツール ▶", () => BeginInvoke(() => ShowToolPopup(at))),
            ("", () => { }),
            ("ファイルの連結...", () => Recording(ConcatFiles)),
            ("", () => { }),
            ("ソートの設定...", () => ShowSortSettings()),
            ("表示するファイルタイプの設定...", () => ShowFileTypeSettings()),
            ("外部ツールの設定...", () => ShowSettings(SettingsPage.ExternalTool)),
        ];
        NumberedPopup.Show(_list, at, items);
        return true;
    }

    /// <summary>
    /// F-08: `G` の「外部ツール ▶」。「ポップアップに表示する」が ON のツールを登録順に、1〜9 の番号付きで並べる。
    /// 呼び出し元のポップアップが閉じ切ってから開くので BeginInvoke で呼ぶ。
    /// </summary>
    private void ShowToolPopup(Point at)
    {
        var items = _settings.ExternalTools
            .Where(t => t.ShowInPopup)
            .Select(t => (t.Name, (Action)(() => LaunchTool(t.Id))))
            .ToList();
        NumberedPopup.Show(_list, at, items);
    }

    /// <summary>F-05: 外部ツールキューの進行状況のウィンドウ（確実な入口）。</summary>
    private bool ShowToolQueue()
    {
        ExternalToolQueueForm.ShowFor(this);
        return true;
    }

    /// <summary>キューの通知は裏のスレッドから来る（S-07）。UI スレッドへ移す。</summary>
    private void OnQueueChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke((Action)RefreshQueueStatus);
        }
        catch (InvalidOperationException)
        {
            // 閉じる途中でハンドルが無くなった
        }
    }

    private void RefreshQueueStatus()
    {
        if (IsDisposed) return;
        var queue = ToolQueueHost.Queue;
        _statusBar.QueueText = queue.StatusText();
        if (queue.Progress() is { } progress) TaskbarProgress.Set(Handle, progress.Done, progress.Total);
        else TaskbarProgress.Clear(Handle);
    }

    /// <summary>
    /// 再表示（`W` / `F5` / ソート変更 / 自動更新）。
    /// <b>カーソルとマークは名前で引き継ぐ。</b>並べ替えや外からの変更でマークが消えてはならない（R-11）。
    /// </summary>
    /// <param name="cursorName">
    /// 再表示後にカーソルを合わせる名前。改名の直後のように、
    /// 今のカーソルが指す名前が消えている場合だけ渡す
    /// </param>
    /// <param name="marks">付け直すマーク。改名のように名前が変わる操作でだけ渡す</param>
    /// <param name="revealCursor">R-123: その場の再表示でも、カーソルの項目を見える位置へ出す（ソートの変更）</param>
    private bool Reload(string? cursorName = null, IReadOnlySet<string>? marks = null, bool revealCursor = false)
    {
        if (_currentFolder.Length == 0) return false;
        _reloadArgs = (cursorName ?? _reloadArgs?.Cursor, marks ?? _reloadArgs?.Marks, revealCursor || _reloadArgs?.Reveal == true);
        // 利用者の移動の途中なら始めない。移動が開けずに終わったときに、覚えた引数で 1 回行う（R-7）
        if (_nav.BeginReload() is { } ticket) _ = ReloadAsync(ticket);
        return true;
    }

    /// <summary>
    /// `W`・`F5`。監視も付け直す。見ているフォルダが外で名前を変えられ、同じ名前で作り直されると、
    /// 監視は前のフォルダに付いたままで、エラーも届かない（R-23）。
    /// </summary>
    private bool RefreshByHand()
    {
        _watchedFolder = null;   // 今の監視は、次の表示が付け直すまで残す（読めずに終わっても、自動更新は続く）
        return Reload();
    }

    /// <summary>R-7・N-05: 移動と再表示の番号。</summary>
    private readonly NavigationGate _nav = new();

    /// <summary>
    /// まだ画面に出していない再表示の引数（カーソルの名前・マーク・カーソルを見せるか）。後から来た引数なしの再表示では消さない
    /// （名前を変えた直後の移動が開けなくても、新しい名前にカーソルを置く）。どれかの表示が出たら null に戻す。
    /// </summary>
    private (string? Cursor, IReadOnlySet<string>? Marks, bool Reveal)? _reloadArgs;

    private async Task ReloadAsync(int ticket, bool onlyIfChanged = false)
    {
        var start = _currentFolder;
        var (cursorName, marks, revealCursor) = _reloadArgs ?? default;
        var handedOver = false;
        try
        {
            // 6 章: カレントフォルダが消えたら、表示できる階層まで遡る（上限はドライブルート）。
            // N-05: 存在の確認は背景で行う。自動更新のたびに通るので、UI スレッドで確かめると
            // ネットワークやクラウドのフォルダでは返事を待つ間、画面と閉じるボタンまで止まっていた
            var climb = Task.Run(() =>
            {
                var (folder, name) = (start, cursorName);
                while (!Directory.Exists(folder) && FolderEnumerator.ParentOf(folder) is { } parent)
                {
                    name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
                    folder = parent;
                }
                // ドライブごと消えた場合の起動フォルダ復帰は段7
                return Directory.Exists(folder) ? (folder, name) : ((string Folder, string? Name)?)null;
            });
            // 応答しなければ今の表示のまま。待っている間に別のフォルダへ移った・開き直したなら、古い確認の結果は使わない（R-7）
            if (await Task.WhenAny(climb, Task.Delay(EnumerationTimeout)) != climb) return;
            if (IsDisposed || !_nav.IsCurrent(ticket) || !PathEquals(start, _currentFolder)) return;
            if (await climb is not { } result) return;
            var (found, foundName) = result;

            // その場の再表示なら、カーソルとマークは列挙後に読み直す（keepCursor）。
            // 遡った場合は消えたフォルダの名前に合わせ、マークは持ち越さない
            handedOver = true;
            await (foundName is null
                ? OpenFolderAsync(found, record: false, keepCursor: true, revealCursor: revealCursor, ticket: ticket,
                                  onlyIfChanged: onlyIfChanged)
                : OpenFolderAsync(found, foundName, record: false, restoreMarks: marks, ticket: ticket));
        }
        finally { if (!handedOver) _nav.End(ticket, opened: false); }
    }

    /// <summary>開く前に終わった利用者の移動。待っている間に頼まれた再表示があれば行う。</summary>
    private void EndMove(int ticket)
    {
        if (_nav.IsCurrent(ticket)) _history.Abandon();
        if (_nav.End(ticket, opened: false) && !IsDisposed) Reload();
    }

    /// <summary>
    /// ダイレクトジャンプ（`T` / 0x8327）。16.3 節のダイアログ。
    /// `Shift+Enter` でフォルダ参照（N-07）、`Ctrl+Enter`（「開く」）はエクスプローラーで開く（D-08）。
    /// </summary>
    private bool DirectJumpInDialog()
    {
        var folder = _currentFolder;   // R-7: 相対パスの基準は、ダイアログを開いたときのフォルダ
        using var dialog = new PathInputDialog(
            "ダイレクトジャンプ",
            heading: "",
            preset: folder,
            _history,
            _quickAccess,
            folder,
            acceptText: "ジャンプ(&J)",
            secondaryText: "開く(&O)",
            hints:
            [
                "※ Shift + Enter でフォルダを参照できます",
                "※ Ctrl + Enter で [開く] を実行します",
                "※ ジャンプは、指定のフォルダへ移動します",
            ]);

        if (dialog.ShowDialog(this) != DialogResult.OK) return true;

        // R-61 / R-87: 相対パスはカレントフォルダ基準。ファイルのパスはそのフォルダへ移ってカーソルを合わせる
        if (JumpInput.Decide(folder, dialog.Path, Directory.Exists, File.Exists, Environment.GetEnvironmentVariable) is not { } target)
        {
            // R-48: 誤りでも操作は中止せず、入力しなおせるように出し直す
            MessageBox.Show(this, $"{dialog.Path} は見つかりません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return DirectJumpInDialog();
        }
        JumpTo(target, explorer: dialog.SecondaryChosen);
        return true;
    }

    /// <summary>R-87: ダイアログとアドレスバーで共通の移動。「開く」（D-08）はフォルダをエクスプローラーで開く。</summary>
    private void JumpTo(JumpTarget target, bool explorer)
    {
        if (explorer) OpenInExplorer(target.Folder);
        else _ = OpenFolderAsync(target.Folder, target.SelectName);
    }

    /// <summary>
    /// R-109-1: ヘルプ「更新を確認」。インストール先の ReTAC.Updater.exe を、インストール先のフォルダを引数にして起動するだけ。
    /// 版の確認・ダウンロード・ReTAC の終了・置き換えはアップデータが行う。ReTAC は通信しない（INV-NO-INTERNET）。
    /// 引数の形は版をまたぐ約束なので変えない（旧版のアップデータも同じ形で受け取る）。
    /// </summary>
    private bool CheckForUpdate()
    {
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var updater = Path.Combine(folder, "ReTAC.Updater.exe");
        if (!File.Exists(updater))
        {
            MessageBox.Show(this, "アップデータが見つかりません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return true;
        }
        try
        {
            var start = new ProcessStartInfo(updater) { UseShellExecute = false, WorkingDirectory = folder };
            start.ArgumentList.Add(folder);
            Process.Start(start);
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return true;
    }

    /// <summary>R-145-1: ヘルプ「外部ツールのマクロ構築プロンプト」。既定のキーは無い。</summary>
    private bool ExportMacroBuildPrompt()
    {
        MacroBuildPromptActions.Export(this);
        return true;
    }

    /// <summary>R-145-1: メニューからはステータスバーで知らせる。</summary>
    private bool CopyMacroBuildPrompt()
    {
        if (MacroBuildPromptActions.Copy(this)) ShowStatusMessage(MacroBuildPromptActions.CopiedMessage);
        return true;
    }

    /// <summary>R-105: ヘルプ「GitHub のページを開く」。既定のキーは無い。</summary>
    private bool OpenGitHub()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/serick4126/retac/releases") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return true;
    }

    /// <summary>D-08:「開く」＝ 指定フォルダをエクスプローラーで開く。</summary>
    private void OpenInExplorer(string folder)
    {
        try
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>`J`（0x82FC）。カーソル位置に番号付きポップアップを出す（N-06）。</summary>
    private bool ShowQuickAccess()
    {
        var items = _quickAccess.Items
            .Select(entry => (QuickAccessLabel(entry), (Action)(() => GoQuickAccess(entry))))
            .ToList();

        // 設定・追加はキーに割り当てがなく、ReTAC はメニューバーを持たないのでここを入口にする。
        // 番号を振らない footer に置くのは、登録が 9 件を超えても番号を失わないようにするため。
        // 直接選ぶ手段はニーモニック（S / A）が受け持つ
        NumberedPopup.Show(_list, _list.PopupAnchor(), items, footer:
        [
            ("クイックアクセスの設定(&S)...", () => ShowSettings(SettingsPage.QuickAccess)),
            ("このフォルダを追加(&A)", () => AddCurrentToQuickAccess()),
        ]);
        return true;
    }

    /// <summary>「フォルダ ＞ クイックアクセス」サブメニュー（R-104-1）。表示名・動作は `J` のポップアップと同じ。</summary>
    private IReadOnlyList<ToolStripItem> QuickAccessMenuItems()
    {
        if (_quickAccess.Items.Count == 0)
            return [new ToolStripMenuItem("（登録なし）") { Enabled = false }];

        return _quickAccess.Items.Select(entry =>
        {
            var item = new ToolStripMenuItem(QuickAccessLabel(entry).Replace("&", "&&"));
            item.Click += (_, _) => GoQuickAccess(entry);
            return item;
        }).ToList();
    }

    /// <summary>R-92: 題名の無いコマンドは、コマンドの名前（外部ツールはツールの名前）で出す。</summary>
    private string QuickAccessLabel(QuickAccessEntry entry) =>
        entry.Kind == BookmarkKind.Command && (!_quickAccess.ShowTitles || string.IsNullOrWhiteSpace(entry.Title))
            ? CommandLabels.Of(CommandTarget.Parse(entry.Path), _settings.ExternalTools)
            : _quickAccess.LabelOf(entry);

    private void GoQuickAccess(QuickAccessEntry entry)
    {
        // R-92: 種類ごとの動作。ファイルは関連付けで開き、コマンドは実行する
        if (entry.Kind == BookmarkKind.Command)
        {
            if (CommandTarget.Parse(entry.Path) is { } target) Execute(target, Keys.None);
            return;
        }
        // R-147: 保存した式から作った実パスで開く。使えない値・旧設定の値は知らせるだけで、項目は取り除かない
        if (QuickAccessPath.Resolve(entry, Environment.GetEnvironmentVariable) is not { } real)
        {
            MessageBox.Show(this, QuickAccessPath.Notice(entry.Path, Environment.GetEnvironmentVariable), "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        switch (entry.Kind)
        {
            case BookmarkKind.File when File.Exists(real):
                OpenWithAssociation(real);
                return;
            case BookmarkKind.Folder when Directory.Exists(real):
                _ = OpenFolderAsync(real);
                return;
        }

        // 16.2 節の実行時オプション。既定は OFF なので黙って消さずに知らせる
        if (_quickAccess.FixMissingAutomatically)
        {
            _quickAccess.RemoveAt(_quickAccess.Items.ToList().IndexOf(entry));
            return;
        }
        MessageBox.Show(this, $"{real} は見つかりません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>クイックアクセスに追加（0x832C）。カーソルがフォルダならそれを、でなければカレントフォルダを。</summary>
    private bool AddCurrentToQuickAccess()
    {
        var target = _list.State.Cursor is { IsParent: false, Kind: EntryKind.Folder } folder
            ? folder.FullPath
            : _currentFolder;

        using var dialog = new QuickAccessEntryDialog(new QuickAccessEntry("", target), _currentFolder, presetIsRealPath: true);
        if (dialog.ShowDialog(this) != DialogResult.OK) return true;
        if (!_quickAccess.Add(dialog.Entry))
        {
            MessageBox.Show(this, "このフォルダは登録済みです。", "ReTAC",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        SaveSettings();   // V-13
        return true;
    }

    /// <param name="record">F8 / F9 は false。前後の関係を壊さないよう履歴に積み直さない</param>
    private bool GoHistory(string? folder, bool record = true)
    {
        if (folder is null) return false;
        _ = GoHistoryAsync(folder, record);
        return true;
    }

    private async Task GoHistoryAsync(string folder, bool record)
    {
        var ticket = _nav.BeginMove();
        if (record) _history.Abandon();   // 一覧から選んだのは別の移動。F8・F9 の分は使わない
        var handedOver = false;
        try
        {
            // N-05: 履歴のフォルダはネットワークにあることがある。存在の確認は背景で行い、UI スレッドで待たない
            var exists = Task.Run(() => Directory.Exists(folder));
            if (await Task.WhenAny(exists, Task.Delay(EnumerationTimeout)) != exists)
            {
                if (_nav.IsCurrent(ticket))
                    MessageBox.Show(this, $"{folder} が応答しません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (IsDisposed || !_nav.IsCurrent(ticket)) return;   // R-7: 待っている間に別の移動が始まった
            if (!await exists)
            {
                // 存在しないフォルダは履歴から外す
                if (record) _history.Forget(folder);
                else _history.ForgetTarget();   // F8・F9 は前後の並びからも外す
                MessageBox.Show(this, $"{folder} は見つかりません。履歴から削除しました。",
                    "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            handedOver = true;
            await OpenFolderAsync(folder, record: record, ticket: ticket);
        }
        finally { if (!handedOver) EndMove(ticket); }
    }

    /// <summary>R-39-4: カレントドライブのルートへ。他のドライブへは移動しない。</summary>
    private bool GoRoot()
    {
        if (Path.GetPathRoot(_currentFolder) is not { Length: > 0 } root) return false;
        if (!FolderEnumerator.IsDriveRoot(_currentFolder)) _ = OpenFolderAsync(root);
        return true;
    }

    /// <param name="number">1 = A:、9 = I:</param>
    private bool GoDrive(int number)
    {
        if (number is < 1 or > 9) return false;
        // 準備されていないドライブは OpenFolderAsync がエラーを提示する（6 章）
        _ = OpenLastFolderOnAsync($"{(char)('A' + number - 1)}:\\");
        return true;
    }

    /// <summary>
    /// そのドライブで最後にいたフォルダを開く。無ければ、あるいは消えていればルート。
    /// 卓駆はドライブを行き来しても前にいた場所へ戻る。作業の続きがそこにあるため。
    /// </summary>
    private async Task OpenLastFolderOnAsync(string root)
    {
        var ticket = _nav.BeginMove();
        _history.Abandon();
        var handedOver = false;
        try
        {
            var target = root;
            if (_settings.DriveFolders.TryGetValue(root, out var last))
            {
                // N-05: 存在の確認は背景で行う。応答しないネットワークドライブで UI スレッドを止めない
                var exists = Task.Run(() => Directory.Exists(last));
                // 応答しないドライブへは移らない。エラーも出さない（R-32 の運用。ルートを開けなかったときと同じ）
                if (await Task.WhenAny(exists, Task.Delay(EnumerationTimeout)) != exists) return;
                if (IsDisposed || !_nav.IsCurrent(ticket)) return;   // R-7: 待っている間に別の移動が始まった
                if (await exists) target = last;
            }
            handedOver = true;
            await OpenFolderAsync(target, ticket: ticket);
        }
        finally { if (!handedOver) EndMove(ticket); }
    }

    /// <summary>今の一覧が、コマンドを始めたときのフォルダのものか（R-7）。違えばマークやカーソルに触らない。</summary>
    private bool StillIn(string folder) => PathEquals(folder, _currentFolder);

    private static bool PathEquals(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
                      StringComparison.OrdinalIgnoreCase);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    private void GoParent()
    {
        // R-39: ドライブルートでは何も起きない。エラーも警告も出さない
        if (FolderEnumerator.ParentOf(_currentFolder) is not { } parent) return;
        var cameFrom = Path.GetFileName(Path.TrimEndingDirectorySeparator(_currentFolder));
        _ = OpenFolderAsync(parent, cameFrom);
    }

    /// <param name="selectName">R-33: 親へ戻ったとき、直前にいたフォルダの行にカーソルを合わせる。</param>
    /// <param name="record">履歴に積むか。F8 / F9 による移動だけ false（前後の関係を壊さない）</param>
    /// <param name="keepCursor">
    /// 再表示。カーソルとマークは列挙が終わった時点の状態から取り直す。
    /// 呼び出し時点で控えると、待っている間に動いたカーソルを古い位置へ書き戻してしまう
    /// （コンテキストメニューを開いたまま別の項目を右クリックしたときの戻り・ちらつき）
    /// </param>
    /// <param name="keepFocus">R-97-2: ツリーのマウス確定。フォーカスをツリーに残す</param>
    /// <param name="fromTree">
    /// R-97-5: ツリーで確定した移動。ツリーは位置を合わせない。ツリーの側で確定を覚えておくと、開けなかった移動の印が残り、
    /// 後で別の経路から同じフォルダへ移ったときに取り違えるので、この要求に付けて同期まで運ぶ
    /// </param>
    /// <param name="revealCursor">
    /// R-123: その場の再表示（keepCursor）でも、カーソルの項目を見える位置へ出す。ソートの変更が渡す
    /// （並べ替えると全部の位置が変わるので、見ていた所ではなくカーソルを基準にする）
    /// </param>
    public async Task OpenFolderAsync(string folder, string? selectName = null, bool record = true,
                                      IReadOnlySet<string>? restoreMarks = null, bool keepCursor = false,
                                      bool keepFocus = false, bool revealCursor = false, bool fromTree = false,
                                      int? ticket = null, bool onlyIfChanged = false)
    {
        // R-7: 遅いドライブの列挙が終わる前に次の要求が来ることがある。
        // 古い方の結果を反映すると、表示とカレントフォルダ・監視先が食い違う。番号が無ければ利用者の移動
        if (ticket is null) _history.Abandon();
        var number = ticket ?? _nav.BeginMove();
        var opened = false;
        try
        {
            opened = await OpenTicketAsync(number, folder, selectName, record, restoreMarks,
                                           keepCursor, keepFocus, revealCursor, fromTree, onlyIfChanged);
        }
        finally
        {
            if (!opened && _nav.IsCurrent(number)) _history.Abandon();
            if (_nav.End(number, opened) && !IsDisposed) Reload();
        }
    }

    /// <returns>画面に出したら true</returns>
    private async Task<bool> OpenTicketAsync(int ticket, string folder, string? selectName, bool record,
        IReadOnlySet<string>? restoreMarks, bool keepCursor, bool keepFocus, bool revealCursor, bool fromTree,
        bool onlyIfChanged)
    {
        // ドライブの切り替えは、開けなければ移動しないことで分かる。エラーは出さない（R-32 の運用）
        var quiet = FolderEnumerator.IsDriveRoot(folder);
        IReadOnlyList<Entry> entries;
        try
        {
            // R-23: 列挙とソートで UI スレッドを占有しない
            var enumeration = Task.Run(() => FolderEnumerator.Enumerate(folder, _sortOrder, Include));
            // 待つのをやめた後に切断などで失敗しても、誰も結果を見ない。ここで受け止めないと、異常終了の記録に載る（R-126）
            _ = ErrorLog.IgnoreFileSystemFailure(enumeration);

            // 6 章 / N-05: 応答しないネットワークドライブで待ち続けない。
            // ponytail: ファイルシステム I/O は中断できないので、待つのをやめるだけで
            // 走っているタスクは放置する。取り消しが要るなら列挙側を分割するしかない
            if (await Task.WhenAny(enumeration, Task.Delay(EnumerationTimeout)) != enumeration)
            {
                // 後の移動を選んでいたら、前の失敗は知らせない
                if (!quiet && _nav.IsCurrent(ticket))
                    MessageBox.Show(this, $"{folder} が応答しません。", "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            entries = await enumeration;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 6 章: エラーを提示し、カレントフォルダは変更しない
            if (!quiet && _nav.IsCurrent(ticket))
                MessageBox.Show(this, ex.Message, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        if (!_nav.IsCurrent(ticket)) return false;   // R-7: 待っている間に新しい要求が来た
        // 監視が付いた後の読み直し。中身が同じで、ほかに頼まれた再表示も無ければ、画面には何もしない
        if (onlyIfChanged && _reloadArgs is null && entries.SequenceEqual(_list.State.Entries)) return true;

        if (keepCursor)
        {
            var current = _list.State;
            // B-09 / R-70: カーソルの項目が消えていたら、その上で残っている最も近い項目へ。
            // 名前だけで探すと、見つからないときに先頭（親フォルダ項目）へ飛んでいた
            var index = Selection.CursorRestore.IndexAfterReload(Selection.CursorRestore.NamesFromCursorUpward(current), entries);
            selectName = index < entries.Count && !entries[index].IsParent ? entries[index].Name : null;
            restoreMarks = current.Marks.Select(i => current.Entries[i].Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        // R-123: その場の再表示（keepCursor。自動更新・W・F5・ファイル操作のあと）では、見ている所を動かさない。
        // コマンドがカーソルを置く項目を決めた再表示（名前の変更・新規作成の直後）と、ソートの変更は、カーソルの項目を見せる
        Apply(folder, entries, selectName, record, restoreMarks, revealCursor: !keepCursor || revealCursor, fromTree);
        _reloadArgs = null;   // 覚えた再表示は、この表示で済んだ

        // その場の再表示（keepCursor）ではフォーカスに触らない。
        // 自動更新もこの経路を通るので、`L` でドライブバーへ移った直後に
        // カレントフォルダが変化すると、300ms 後にフォーカスがリストへ戻され、
        // 続けて押したドライブ名の文字（`LI` で I:）が届かなくなっていた（V-06）
        if (!keepCursor && !keepFocus) _list.Focus();
        return true;
    }

    /// <summary>オフスクリーン描画（--shot）用。列挙を同期で行う。</summary>
    public void OpenFolderSync(string folder) =>
        Apply(folder, FolderEnumerator.Enumerate(folder, _sortOrder, Include), null, record: true, restoreMarks: null);

    private void Apply(string folder, IReadOnlyList<Entry> entries, string? selectName, bool record,
                       IReadOnlySet<string>? restoreMarks, bool revealCursor = true, bool fromTree = false)
    {
        // N-02: 移動の履歴とコピー先の履歴は共通のひとつ
        var previous = _currentFolder;
        if (record) _history.Visit(_currentFolder.Length > 0 ? _currentFolder : null, folder);
        else if (_currentFolder.Length > 0) _history.Arrive(_currentFolder);   // F8・F9 の移動が済んだ（再表示では何も起きない）
        _currentFolder = folder;
        Text = $"{folder} - ReTAC";   // X-02: 表示ワイルドカードは持たない
        _addressBar.ShowFolder(folder);

        // そのドライブへ戻ってきたときの着地点として覚えておく
        if (Path.GetPathRoot(folder) is { Length: > 0 } root) _settings.DriveFolders[root] = folder;

        _driveBar.SetCurrentPath(folder);   // 今いるドライブのボタンを凹ませる

        // R-33-2: 下へ移動したときは先頭（親フォルダ項目）
        var cursor = 0;
        if (selectName is not null)
        {
            var found = entries.ToList().FindIndex(e =>
                !e.IsParent && string.Equals(e.Name, selectName, StringComparison.OrdinalIgnoreCase));
            if (found >= 0) cursor = found;
        }

        _list.DropFolder = folder;   // R-78: ドロップの説明に使う
        var sameFolder = PathEquals(previous, folder);
        _list.SetEntries(entries, cursor, keepScroll: sameFolder, revealCursor: revealCursor);
        // R-80: 検索中の再表示は一致を求め直す。別のフォルダへ移ったら、元の位置は意味を失うので確定として閉じる
        if (sameFolder) _search.Rematch();
        else _search.Close(restore: false);
        if (NavigationGate.NeedsNewWatcher(_watchedFolder, folder)) WatchCurrentFolder();
        var treeVisibility = new ShellTreeVisibility(_fileTypes.HiddenFiles, _fileTypes.SystemFiles);
        _driveTree.SyncCurrentFolder(folder, treeVisibility, resetExpansion: false, fromTree);
        _desktopTree.SyncCurrentFolder(folder, treeVisibility, resetExpansion: false, fromTree);

        // 再表示ではマークを名前で戻す（R-11-4 の「フォルダ移動で解除」とは別）
        if (restoreMarks is { Count: > 0 })
        {
            for (var i = 0; i < entries.Count; i++)
                if (restoreMarks.Contains(entries[i].Name)) _list.State.ToggleMark(i);
            RefreshStatus();
        }
    }

    private void ScheduleAutoRefresh()
    {
        _autoRefresh.Stop();
        _autoRefresh.Start();
    }

    /// <summary>カレントフォルダの監視先を移す。監視できないドライブでも動作は続ける。</summary>
    /// <remarks>
    /// N-05: 監視を付ける（フォルダを開いて変更の通知を頼む）のも外す（頼んだ通知を取り消す）も、ネットワークやクラウドの
    /// フォルダでは返事を待たされる。表示のたび（自動更新を含む）に UI スレッドで付け替えていたので、そのたびに画面が止まっていた。
    /// 付け替えは背景で行い、古い監視は捨てるだけにする。
    /// </remarks>
    private void WatchCurrentFolder()
    {
        StopWatching();
        var (folder, generation) = (_currentFolder, _watchGeneration);
        _watchedFolder = folder;
        _ = StartWatchingAsync(folder, generation);
    }

    /// <summary>監視が付いている・作りかけのフォルダ。無いとき・付け直したいときは null（次の表示で付け直す）。</summary>
    private string? _watchedFolder;

    private async Task StartWatchingAsync(string folder, int generation)
    {
        var watcher = await Task.Run(() =>
        {
            FileSystemWatcher? created = null;
            try
            {
                created = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = false,
                    // R-114: 作成日時の列・情報のために、作成日時だけの変化も拾う
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                                 | NotifyFilters.Attributes | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                };
                created.Created += OnWatcherEvent;
                created.Deleted += OnWatcherEvent;
                created.Renamed += OnWatcherEvent;
                created.Changed += OnWatcherEvent;
                created.Error += OnWatcherError;
                created.EnableRaisingEvents = true;
                return created;
            }
            catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                // 監視できないだけで表示は成立する。`W` / `F5` の手動更新が残っている
                created?.Dispose();
                return null;
            }
        });
        if (watcher is null)
        {
            if (generation == _watchGeneration) _watchedFolder = null;   // 次の表示で付け直す
            return;
        }
        // 作っている間に別のフォルダへ移った・転送が始まった・窓が閉じた
        if (IsDisposed || generation != _watchGeneration) { DisposeWatcherInBackground(watcher); return; }
        _watcher = watcher;
        // R-23・R-67: 付くまでの間の変化は通知されないので、1 回だけ読み直す
        if (_nav.BeginReload() is { } ticket) _ = ReloadAsync(ticket, onlyIfChanged: true);
    }

    /// <summary>今の監視を外す。作りかけの監視も、届いたら捨てさせる。</summary>
    private void StopWatching()
    {
        _watchGeneration++;
        _watchedFolder = null;
        if (_watcher is not { } old) return;
        _watcher = null;
        DisposeWatcherInBackground(old);
    }

    // N-05: 通知の取り消しはネットワークの返事を待つことがある
    private static void DisposeWatcherInBackground(FileSystemWatcher watcher) => _ = Task.Run(watcher.Dispose);

    /// <summary>
    /// 監視の通知（背景のスレッド）。R-23: 自動更新は UI スレッドで行う。外した後の監視から遅れて届いた通知は捨てる。
    /// SynchronizingObject を使わないのは、捨てる途中の監視の通知が、閉じた窓へ送られて例外になるため。
    /// </summary>
    private void OnWatcherEvent(object? sender, EventArgs e) => FromWatcher(sender, ScheduleAutoRefresh);

    /// <summary>監視が壊れた（通知があふれた・切断した）。外してから自動更新を予約し、次の表示で付け直す。</summary>
    private void OnWatcherError(object? sender, ErrorEventArgs e) =>
        FromWatcher(sender, () => { StopWatching(); ScheduleAutoRefresh(); });

    private void FromWatcher(object? sender, Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (ReferenceEquals(sender, _watcher)) action(); }); }
        catch (InvalidOperationException) { }   // 閉じる途中でハンドルが消えた
    }

    /// <summary>16.4 節の絞り込み。すべて ON なら判定そのものを省く。</summary>
    private bool Include(Entry entry) =>
        _fileTypes.AcceptsEverything || _fileTypes.Accepts(entry, ShellFileType.HasAssociation(entry.Extension));

    /// <summary>State を直接いじった後（--shot など）に呼ぶ。通常はイベント経由で自動更新される。</summary>
    public void RefreshStatus() => _statusBar.Update(_list.State, _currentFolder);
}
