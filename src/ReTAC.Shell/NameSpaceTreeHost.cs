using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using static ReTAC.Shell.NameSpaceTreeInterop;

namespace ReTAC.Shell;

public readonly record struct ShellTreeVisibility(bool ShowHidden, bool ShowSystem);

[Flags]
public enum ShellTreeHitTest : uint
{
    Nowhere = 0x0001,
    Icon = 0x0002,
    Label = 0x0004,
    Indent = 0x0008,
    Button = 0x0010,
    Right = 0x0020,
    StateIcon = 0x0040,
    Item = 0x0046,
    TabButton = 0x1000,
}

[Flags]
public enum ShellTreeClickType : uint
{
    Left = 0x0001,
    Middle = 0x0002,
    Right = 0x0003,
    ButtonMask = 0x0003,
    DoubleClick = 0x0004,
}

public sealed class ShellTreeSelectionChangedEventArgs(string? path) : EventArgs
{
    public string? Path { get; } = path;
}

public sealed class ShellTreeClickEventArgs(string? path, ShellTreeHitTest hitTest, ShellTreeClickType clickType) : EventArgs
{
    public string? Path { get; } = path;
    public ShellTreeHitTest HitTest { get; } = hitTest;
    public ShellTreeClickType ClickType { get; } = clickType;
}

public sealed class ShellTreeDropEventArgs(
    string[] files, string destination, uint keyState, DragDropEffects allowedEffect) : EventArgs
{
    private const uint MK_CONTROL = 0x0008, MK_SHIFT = 0x0004;

    public string[] Files { get; } = files;
    public string Destination { get; } = destination;
    public uint KeyState { get; } = keyState;
    public DragDropEffects AllowedEffect { get; } = allowedEffect;
    /// <summary>R-146-1: 書庫の中など、パスを持たない項目。Files は空。受け取った側が解放する。</summary>
    public VirtualItems? Virtual { get; init; }
    /// <summary>§9: ドロップ時点の修飾キー(OLE の KeyState は DragEventArgs と同じ MK_* ビット)。</summary>
    public bool Ctrl => (KeyState & MK_CONTROL) != 0;
    public bool Shift => (KeyState & MK_SHIFT) != 0;
}

public sealed class ShellTreeSynchronizationFailedEventArgs(Exception exception) : EventArgs
{
    public Exception Exception { get; } = exception;
}

/// <summary>R-97-3: WM_KEYDOWN の通知。Handled にすると NSTC 既定の処理（頭文字検索等）をさせない。</summary>
public sealed class ShellTreeKeyEventArgs(Keys keyData) : EventArgs
{
    public Keys KeyData { get; } = keyData;
    public bool Handled { get; set; }
}

/// <summary>R-97: Windows Shellの名前空間ツリーを、作成したSTA上で所有する。</summary>
public sealed class NameSpaceTreeHost : IDisposable
{
    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int E_FAIL = unchecked((int)0x80004005);
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    private const uint SICHINT_CANONICAL = 0x10000000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_CHAR = 0x0102;
    private const uint MK_SHIFT = 0x0004, MK_CONTROL = 0x0008;
    private const uint DROPEFFECT_COPY = 1, DROPEFFECT_MOVE = 2, DROPEFFECT_LINK = 4;
    private const int VK_RETURN = 0x0D;
    private const int VK_TAB = 0x09;

    private INameSpaceTreeControl? _tree;
    /// <summary>R-101: 呼び出し側が所有するフォント。ツリーを作り直すたびに当て直す</summary>
    private Font? _font;

    /// <summary>
    /// R-108-1: ダークのときのツリーの背景と文字。null ならライトとして何もしない。
    /// 今の OS の設定ではなく起動時の状態で決めたいので、枠（アプリ側）が起動時に取った色を渡す。
    /// </summary>
    public (Color Background, Color Foreground)? DarkColors { get; init; }
    /// <summary>R-101: WM_SETFONT で渡した HFONT。自分で作ったものなので自分で捨てる</summary>
    private IntPtr _fontHandle;
    private EventSink? _sink;
    private IShellItem? _rootItem;
    private CurrentPathShellItemFilter? _rootFilter;
    private uint _adviseCookie;
    private IntPtr _treeHwnd;
    private int _ownerThreadId;
    private bool _acceptEvents;
    private string? _rootPath;
    private string? _selectedPath;
    private HashSet<string> _pendingExpandedPaths = new(StringComparer.OrdinalIgnoreCase);
    private long _expansionRestoreDeadline;
    private string? _pendingSelectionPath;
    private SynchronizationContext? _ownerContext;
    private bool _selectionContinuationPosted;
    private bool _selectionContinuationRunning;
    private bool _selectionSignalPending;
    private bool _ignoreSelectionEvents;
    private bool _selectingItem;
    private int _selectionVersion;
    /// <summary>
    /// R-97-5: 今の選択の要求を選び終えたら、左端・中央付近へ合わせるか。要求を受けた時点（移動の起点）で決め、
    /// ルートの入れ直しを挟んでも持ち続ける。次の要求が来たら上書きされ、そちらの起点に従う。
    /// </summary>
    private bool _alignOnComplete;
    /// <summary>R-97-5: NSTC が自分で今のフォルダを展開する間、描画を止めている印。null なら止めていない。</summary>
    private object? _redrawHold;
    /// <summary>R-97-5: 位置を合わせる選択の途中、描画を止めている印。null なら止めていない。</summary>
    private object? _selectionHide;
    private TreeViewScroll.Position _heldPosition;
    private int _lifetime;
    private CancellationTokenSource? _selectionFallback;
    /// <summary>
    /// R-97-2: 今の選択で辿り着いた段の数と、今回の辿り直しで何段目にいるか。辿り直しはルートから毎回やるが、
    /// 表示位置の合わせ直し（EnsureItemVisible）と展開の命令は、初めて辿り着いた段にだけ行う。
    /// 見つからないまま辿り直すたびにスクロールするとスクロールバーがちらつき続け、読み込み中の枝へ
    /// 辿り直しのたびに展開を命じ直しても速くはならないため（止まった枝の命じ直しは間隔を空けて別に行う）。
    /// </summary>
    private int _reachedDepth;
    private int _runDepth;
    /// <summary>R-97-2: いちばん深く着いた段へ最後に展開を命じた時刻。0 は命じていない（着いたとき既に開いていた）。</summary>
    private long _expandRequestedAt;
    /// <summary>R-97-2: いちばん深く着いた段への命じ直しを、もう行ったか。段が進んだら（PrepareSelection でも）false に戻す。
    /// 命じ直しは 1 回きりにする（際限なく命じ直すと、止まったままの枝が見張りの期限までスクロールを繰り返す）。</summary>
    private bool _expandReissued;
    private string[] _dropSources = [];
    /// <summary>R-97: デスクトップツリー(PC全体で単一・固定のルート)かどうか。SelectItem の辿り方を変える。</summary>
    private bool _desktopMode;

    public event EventHandler<ShellTreeSelectionChangedEventArgs>? SelectionChanged;
    public event EventHandler<ShellTreeClickEventArgs>? ItemClicked;
    public event EventHandler<ShellTreeDropEventArgs>? FilesDropped;
    public event EventHandler<ShellTreeSynchronizationFailedEventArgs>? SynchronizationFailed;
    /// <summary>R-97-2: Enter キー。選択中の実フォルダを確定する合図（矢印等は既定のツリー処理へ渡すだけで、ここへは来ない）。</summary>
    public event EventHandler? CommitRequested;
    /// <summary>Step5: Tab / Shift+Tab。ツリーへフォーカスがある間はツリー標準のタブ移動をさせず、ファイルビューへ戻す合図にする。</summary>
    public event EventHandler? TabPressed;
    /// <summary>R-97-3: Enter/Tab 以外の WM_KEYDOWN。ReTAC の割り当てを優先させるため、NSTC 既定の処理より先に通知する。</summary>
    public event EventHandler<ShellTreeKeyEventArgs>? KeyPressed;

    public string? SelectedPath => _selectedPath;
    /// <summary>R-97: ツリーで何かは選択されているが、実パスを持たない項目である。</summary>
    public bool HasSelectionWithoutPath { get; private set; }

    public void Create(IntPtr parentHwnd, Rectangle bounds)
    {
        if (parentHwnd == IntPtr.Zero) throw new ArgumentException("親ウィンドウが必要です。", nameof(parentHwnd));
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("名前空間ツリーはSTAスレッドで作成してください。");

        Dispose();
        _lifetime++;
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _ownerContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidNameSpaceTreeControl)
                ?? throw new InvalidOperationException("名前空間ツリーを作成できません。");
            _tree = (INameSpaceTreeControl)Activator.CreateInstance(type)!;
            _sink = new EventSink(this);
            var nativeBounds = new NativeRect(bounds);
            var style = TreeStyle.HasExpandos | TreeStyle.HasLines | TreeStyle.HorizontalScroll
                      | TreeStyle.RootHasExpando | TreeStyle.ShowSelectionAlways | TreeStyle.NoEditLabels | TreeStyle.TabStop
                      | TreeStyle.DisableDragDrop;
            Check(_tree.Initialize(parentHwnd, ref nativeBounds, style), "名前空間ツリーを初期化できません。");
            // R-97-4: InterruptNotifications が無いと、ツリーはシェルを通した変更の知らせしか受け取らない。
            // ReTAC 自身の Directory.CreateDirectory やほかのアプリが作ったフォルダに気づかず、
            // そのフォルダへ移ると枝を辿れないまま選択の見張りが期限切れになる
            // R-97-5: NoSingletonAutoExpand が無いと、開いたフォルダの子が 1 つだけのとき NSTC がその子まで自動で開き、
            // そのスクロールで開いたフォルダが最下段へ動く（ダブルクリック・`>`・初めての子の自動展開のどれでも。実測）。
            // 描画を止める処理は 1 段目の展開で戻すので、続く自動展開の動きは防げない
            var style2 = TreeStyle2.NeverInsertNonEnumerated | TreeStyle2.InterruptNotifications
                       | TreeStyle2.NoSingletonAutoExpand;
            Check(((INameSpaceTreeControl2)_tree).SetControlStyle2(style2, style2),
                "名前空間ツリーの列挙方法を設定できません。");
            var sinkEvents = Marshal.GetComInterfaceForObject(_sink, typeof(INameSpaceTreeControlEvents));
            try { Check(_tree.TreeAdvise(sinkEvents, out _adviseCookie), "名前空間ツリーの通知を購読できません。"); }
            finally { Marshal.Release(sinkEvents); }
            Check(((IOleWindow)_tree).GetWindow(out _treeHwnd), "名前空間ツリーのウィンドウを取得できません。");
            _acceptEvents = true;
            ApplyFont();   // R-101: 作り直しのたびに当て直す。既定のフォントに戻ってしまうため
            ApplyDarkColors();
            SetBounds(bounds);
        }
        catch
        {
            Cleanup();
            throw;
        }
    }

    public void SetBounds(Rectangle bounds)
    {
        VerifyOwner();
        if (_treeHwnd == IntPtr.Zero) throw new InvalidOperationException("名前空間ツリーが作成されていません。");
        if (!SetWindowPos(_treeHwnd, IntPtr.Zero, bounds.X, bounds.Y, Math.Max(0, bounds.Width), Math.Max(0, bounds.Height),
                SWP_NOZORDER | SWP_NOACTIVATE))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "名前空間ツリーをリサイズできません。");
    }

    public void SetRoot(string rootPath, string currentPath, ShellTreeVisibility visibility, bool align)
        => SetRoot(rootPath, currentPath, visibility, null, align);

    private void SetRoot(string rootPath, string currentPath, ShellTreeVisibility visibility,
        IReadOnlySet<string>? expandedPaths, bool align)
    {
        VerifyOwner();
        var normalizedRoot = ShellItemPath.RootOf(rootPath);
        if (!string.Equals(normalizedRoot, ShellItemPath.RootOf(currentPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("現在位置は指定したルート内にありません。", nameof(currentPath));
        ApplyRoot(desktopMode: false, normalizedRoot, () => ShellItemPath.Create(normalizedRoot),
            currentPath, visibility, allowVirtualItems: false, expandedPaths, align);
        ShellTreeDropTap.Install(_treeHwnd); // R-111-2 / T1: 右ボタンのドロップを見分けるため。作り直しのたびに包み直す
    }

    /// <summary>R-97: デスクトップツリーのルート。PC 全体で単一・固定で、ドライブ/UNC共有の変化では作り直さない。</summary>
    public void SetDesktopRoot(string currentPath, ShellTreeVisibility visibility, bool align)
        => SetDesktopRoot(currentPath, visibility, null, align);

    private void SetDesktopRoot(string currentPath, ShellTreeVisibility visibility, IReadOnlySet<string>? expandedPaths,
        bool align)
    {
        VerifyOwner();
        ApplyRoot(desktopMode: true, NameSpaceTreePolicy.DesktopRootMarker, ShellItemPath.CreateDesktopRoot,
            currentPath, visibility, allowVirtualItems: true, expandedPaths, align);
        ShellTreeDropTap.Install(_treeHwnd); // R-111-2 / T1: 右ボタンのドロップを見分けるため。作り直しのたびに包み直す
    }

    /// <summary>SetRoot と SetDesktopRoot の共通部分（ルート項目の生成先だけが違う）。</summary>
    private void ApplyRoot(bool desktopMode, string rootMarker, Func<IShellItem> createRoot, string currentPath,
        ShellTreeVisibility visibility, bool allowVirtualItems, IReadOnlySet<string>? expandedPaths, bool align)
    {
        var tree = RequireTree();
        ReleaseRedrawHold();   // R-97-5: ルートを入れ直す前に。覚えた位置は入れ直した後のツリーでは意味を持たないが、描画は戻す
        _desktopMode = desktopMode;

        var removeHr = tree.RemoveAllRoots();
        if (_rootItem is not null || removeHr != E_INVALIDARG)
            Check(removeHr, "名前空間ツリーのルートを消去できません。");
        Release(ref _rootItem);
        _rootFilter = null;
        _rootPath = null;
        _selectedPath = null;
        PrepareSelection(currentPath, align);

        // 現在位置の祖先が隠し・システム属性でもフィルターへ届くよう、最初の列挙候補には含める。
        // 同じ階層の不要な項目は CurrentPathShellItemFilter が表示設定に従って除外する。
        var enumFlags = EnumFlags.Folders | EnumFlags.IncludeHidden | EnumFlags.IncludeSuperHidden;

        IShellItem? newRoot = createRoot();
        var newFilter = new CurrentPathShellItemFilter(currentPath, visibility, allowVirtualItems);
        try
        {
            var filterPointer = Marshal.GetComInterfaceForObject(newFilter, typeof(IShellItemFilter));
            try
            {
                Check(tree.AppendRoot(newRoot, enumFlags, RootStyle.Expanded, filterPointer),
                    "名前空間ツリーへルートを追加できません。");
            }
            finally { Marshal.Release(filterPointer); }
            _rootItem = newRoot;
            _rootFilter = newFilter;
            newRoot = null;
            _rootPath = rootMarker;
            _pendingExpandedPaths = expandedPaths is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : expandedPaths.Where(newFilter.IncludesBranch).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ContinuePendingSelection();
        }
        catch
        {
            _pendingSelectionPath = null;
            ShowSelection();   // R-97-5: 止めた描画を 1 秒待たせずに戻す
            tree.RemoveAllRoots();
            Release(ref _rootItem);
            _rootFilter = null;
            _rootPath = null;
            _selectedPath = null;
            _pendingExpandedPaths.Clear();
            throw;
        }
        finally { Release(ref newRoot); }
    }

    /// <param name="align">R-97-5: 選び終えたら左端・中央付近へ合わせるか（移動の起点で呼び出し元が決める）</param>
    public void SelectPath(string path, bool align)
    {
        var tree = RequireTree();
        VerifyOwner();
        if (_rootPath is null) throw new InvalidOperationException("先にルートを設定してください。");
        // R-97: デスクトップツリーは PC 全体で単一のルートなので、選択先がドライブ/UNC共有をまたいでもよい。
        if (!_desktopMode && !string.Equals(_rootPath, ShellItemPath.RootOf(path), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("選択先は現在のルート内にありません。", nameof(path));

        var filter = _rootFilter!;
        var previousPath = filter.UpdateCurrentPath(path);
        if (!SamePath(previousPath, path) && ExceptionBranchesChanged(filter, previousPath, path))
        {
            // NSTC には枝の再フィルター API がないため、例外枝が変わる場合だけ展開状態を退避してルートを入れ直す。
            // R-97-5: ツリーからの移動でもここへ来る。入れ直したことを理由に合わせると、クリックした位置から
            // ツリーが勝手に動くので、受け取った align をそのまま渡す
            var expandedPaths = ExpandedPaths(tree);
            if (_desktopMode) SetDesktopRoot(path, filter.Visibility, expandedPaths, align);
            else SetRoot(_rootPath, path, filter.Visibility, expandedPaths, align);
            return;
        }

        // R-97-2: ツリーで選んだフォルダへ移ったときの同期。選び直すと祖先から順に EnsureItemVisible して
        // 選択が最下段付近へスクロールしてしまうので、既に選ばれていれば状態だけ揃えて表示位置は動かさない
        if (CurrentSelectionPath(tree) is { } selected && SamePath(selected, path))
        {
            CompleteSelection(path);
            return;
        }

        BeginSelection(path, align);
    }

    private static string? CurrentSelectionPath(INameSpaceTreeControl tree)
    {
        if (tree.GetSelectedItems(out var selection) < 0 || selection == IntPtr.Zero) return null;
        try { return ShellItemPath.FileSystemPathsOf(selection).FirstOrDefault(); }
        finally { Marshal.Release(selection); }
    }

    /// <summary>
    /// R-97-2: IOleWindow.GetWindow が返すのは外枠の窓で、キーを処理するのはその中の SysTreeView32。
    /// 外枠へ SetFocus してもキーは内側へ届かないので、内側のツリーへ直接フォーカスを置く。
    /// </summary>
    public void Focus()
    {
        VerifyOwner();
        if (_treeHwnd == IntPtr.Zero) return;
        var inner = FindWindowEx(_treeHwnd, IntPtr.Zero, "SysTreeView32", null);
        SetFocus(inner != IntPtr.Zero ? inner : _treeHwnd);
    }

    /// <summary>
    /// R-101: NSTC は WinForms の Control.Font を見ない。中で実際に項目を描く SysTreeView32 へ
    /// WM_SETFONT を送って初めてフォントが変わる。行の高さはツリー自身が新しいフォントから測り直す。
    /// </summary>
    public void SetFont(Font font)
    {
        VerifyOwner();
        _font = font;
        ApplyFont();
    }

    /// <summary>
    /// WM_SETFONT は HFONT を借りるだけで複製しない。ツリーが使っている間は生かしておく必要があるので、
    /// 新しいものを渡してから前のものを捨てる。
    /// 行の高さは NSTC が作成時に決めた値（アイコンに合わせた 20px）のまま固定で、フォントからは測り直さない。
    /// 大きな字を選ぶと上下が切れるので、高さもこちらから送る。
    /// </summary>
    private void ApplyFont()
    {
        if (_treeHwnd == IntPtr.Zero || _font is null) return;
        var inner = FindWindowEx(_treeHwnd, IntPtr.Zero, "SysTreeView32", null);
        var target = inner != IntPtr.Zero ? inner : _treeHwnd;

        var handle = _font.ToHfont();
        SendMessage(target, WM_SETFONT, handle, 1);
        if (_fontHandle != IntPtr.Zero) DeleteObject(_fontHandle);
        _fontHandle = handle;

        // 下限の 20 は 96 DPI でのアイコン 16px + 余白。高 DPI では文字の実測が必ずこれを上回るので効かない
        var height = Math.Max(TextRenderer.MeasureText("Ag", _font).Height + 4, 20);
        SendMessage(target, TVM_SETITEMHEIGHT, height, IntPtr.Zero);
    }

    /// <summary>
    /// R-108-1: アプリがダークのとき、ツリーをファイルリスト・ブックマークビューと同じ色にする。
    /// NSTC は Application.SetColorMode を見ない。DarkMode_Explorer（文書化されていないテーマ名。T5 で利用を決めた）を
    /// 当てても暗くなるのはスクロールバーと矢印だけで、背景は白いまま。色は TVM_SETBKCOLOR / TVM_SETTEXTCOLOR で別に送る。
    /// ライトのときは何もしない（今までの見た目のまま）。モードの切り替えは再起動で反映するので、戻す処理は持たない。
    /// </summary>
    private void ApplyDarkColors()
    {
        if (_treeHwnd == IntPtr.Zero || DarkColors is not var (background, foreground)) return;
        var inner = FindWindowEx(_treeHwnd, IntPtr.Zero, "SysTreeView32", null);
        var target = inner != IntPtr.Zero ? inner : _treeHwnd;

        SetWindowTheme(target, "DarkMode_Explorer", null);
        SendMessage(target, TVM_SETBKCOLOR, IntPtr.Zero, ColorTranslator.ToWin32(background));
        SendMessage(target, TVM_SETTEXTCOLOR, IntPtr.Zero, ColorTranslator.ToWin32(foreground));
    }

    private const uint TVM_SETBKCOLOR = 0x111D;
    private const uint TVM_SETTEXTCOLOR = 0x111E;
    private const uint WM_SETFONT = 0x0030;
    private const uint TVM_SETITEMHEIGHT = 0x111B;

    /// <summary>
    /// R-97-3 / Q83: クライアント座標 clientPoint にある項目の実パス。仮想項目・当たり無しは null。
    /// 自前のドラッグを始めるかどうかの判定に使う(実フォルダだけドラッグ元にする)。
    /// </summary>
    public string? RealFolderAt(Point clientPoint)
    {
        VerifyOwner();
        if (_tree is not { } tree) return null;
        var point = new NativePoint { X = clientPoint.X, Y = clientPoint.Y };
        var hr = ((INameSpaceTreeControl2)tree).HitTest(ref point, out var item);
        if (hr < 0 || item is null) return null;
        try { return ShellItemPath.FileSystemPathOf(item); }
        finally { Marshal.ReleaseComObject(item); }
    }


    /// <summary>現在位置への展開・選択がまだ終わっていないか。</summary>
    public bool SelectionPending => _pendingSelectionPath is not null;

    /// <summary>
    /// R-97-2: 現在位置への展開が最後に 1 段進んだ時刻（Environment.TickCount64）。選択を始めた時刻で初期化する。
    /// 見張りの期限をここから数えるので、中身の多いフォルダを何段も辿る途中でも、進んでいる限り失敗にしない。
    /// </summary>
    public long LastSelectionProgress { get; private set; }

    /// <summary>
    /// R-97-2: 利用者がツリーをキーで操作したら、現在位置への自動の展開・選択は捨てる。残すと、
    /// 利用者が動かした選択を自動の選択が奪い返したり、見張りが「展開の失敗」と取り違えたりする。
    /// OnItemClick はコードからの選択でも届くので、マウスはきっかけにしない（マウスの確定は新しい移動になる）。
    /// </summary>
    private void AbandonPendingSelection()
    {
        if (_pendingSelectionPath is null) return;
        _pendingSelectionPath = null;
        _alignOnComplete = false;
        ShowSelection();
        _pendingExpandedPaths.Clear();
        _selectionVersion++;
        _selectionContinuationPosted = false;
        _selectionSignalPending = false;
        CancelSelectionFallback();
        _ignoreSelectionEvents = false;
    }

    public void CancelPendingSelection()
    {
        _pendingSelectionPath = null;
        _alignOnComplete = false;
        ShowSelection();
        _selectionContinuationPosted = false;
        _selectionSignalPending = false;
        CancelSelectionFallback();
        _ignoreSelectionEvents = true;
        _selectionVersion++;
    }

    public void Dispose()
    {
        if (_tree is null && _sink is null) return;
        VerifyOwner();
        Cleanup();
    }

    private void Cleanup()
    {
        _acceptEvents = false;
        _dropSources = [];
        if (_tree is { } tree)
        {
            try { tree.RemoveAllRoots(); } catch (COMException) { }
            if (_adviseCookie != 0)
            {
                try { tree.TreeUnadvise(_adviseCookie); } catch (COMException) { }
                _adviseCookie = 0;
            }
            _sink?.Detach();
            _sink = null;
            var treeHwnd = _treeHwnd;
            _treeHwnd = IntPtr.Zero;
            if (treeHwnd != IntPtr.Zero && IsWindow(treeHwnd)) DestroyWindow(treeHwnd);
            Release(ref _rootItem);
            Marshal.FinalReleaseComObject(tree);
            _rootFilter = null;
        }
        else
        {
            _sink?.Detach();
            Release(ref _rootItem);
            _rootFilter = null;
        }
        _sink = null;
        _tree = null;
        _rootPath = null;
        _selectedPath = null;
        _pendingExpandedPaths.Clear();
        _pendingSelectionPath = null;
        _alignOnComplete = false;
        _redrawHold = null;   // 窓ごと捨てたので、描画を戻す相手が無い
        _selectionHide = null;
        _ownerContext = null;
        _selectionContinuationPosted = false;
        _selectionContinuationRunning = false;
        _selectionSignalPending = false;
        CancelSelectionFallback();
        _ignoreSelectionEvents = false;
        _selectionVersion++;
        _lifetime++;
        _ownerThreadId = 0;
        if (_fontHandle != IntPtr.Zero) { DeleteObject(_fontHandle); _fontHandle = IntPtr.Zero; }
    }

    private INameSpaceTreeControl RequireTree() =>
        _tree ?? throw new InvalidOperationException("名前空間ツリーが作成されていません。");

    private void VerifyOwner()
    {
        if (_ownerThreadId != 0 && _ownerThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("名前空間ツリーは作成したSTAスレッドで操作してください。");
    }

    private static void Check(int hr, string message)
    {
        if (hr < 0) throw ShellItemPath.Error(hr, message);
    }

    private static void Release(ref IShellItem? item)
    {
        if (item is null) return;
        Marshal.ReleaseComObject(item);
        item = null;
    }

    private void BeginSelection(string path, bool align)
    {
        PrepareSelection(path, align);
        try { ContinuePendingSelection(); }
        catch
        {
            _pendingSelectionPath = null;
            ShowSelection();   // R-97-5: 止めた描画を 1 秒待たせずに戻す
            throw;
        }
    }

    private void PrepareSelection(string path, bool align)
    {
        ReleaseRedrawHold();   // R-97-5: 新しい選択は辿る様子を見せるので、止めたままにしない
        ShowSelection();
        _selectionVersion++;
        _alignOnComplete = align;
        if (align) HideSelection();
        _selectionContinuationPosted = false;
        _selectionSignalPending = false;
        CancelSelectionFallback();
        _pendingSelectionPath = path;
        _reachedDepth = 0;
        _expandRequestedAt = 0;
        _expandReissued = false;
        LastSelectionProgress = Environment.TickCount64;
        _expansionRestoreDeadline = 0;
        _selectedPath = null;
        _ignoreSelectionEvents = true;
    }

    private void ContinuePendingSelection()
    {
        if (_pendingSelectionPath is not { } path || _tree is not { } tree || _rootItem is null) return;
        if (_desktopMode && !NameSpaceTreePolicy.CanAutoSelectInDesktopTree(path))
        {
            // ponytail: UNC 現在位置をマップ済みドライブ文字へ変換しての解決はやらない。This PC 配下は
            // ドライブ文字でしか一致しないため、リトライを続けても原理的に解決しない。選択なしで完了とする。
            CompleteSelection(path);   // R-97-5: 選んだ項目が無いので合わせない
            return;
        }
        if (_selectionContinuationRunning)
        {
            _selectionSignalPending = true;
            return;
        }

        _selectionContinuationPosted = false;
        _selectionContinuationRunning = true;
        _selectionSignalPending = false;
        CancelSelectionFallback();
        bool completed;
        try
        {
            var selected = SelectItem(tree, _rootItem, path);
            completed = selected && (RestorePendingExpansion(tree) || ExpansionRestoreExpired());
        }
        finally { _selectionContinuationRunning = false; }

        if (!completed)
        {
            if (_selectionSignalPending)
            {
                _selectionSignalPending = false;
                ScheduleSelectionContinuation("coalesced-during-continuation");
            }
            else
            {
                // UNC は状態が進んでも最終イベントを出さない場合があるため、イベントが無い時だけ一度遅延確認する。
                ScheduleSelectionFallback();
            }
            return;
        }

        // 辿っている間に別のフォルダが頼まれていたら、その要求を消さずに続きを予約する
        if (!NameSpaceTreePolicy.IsStillWanted(_pendingSelectionPath, path))
        {
            ScheduleSelectionContinuation("superseded-during-continuation");
            return;
        }

        // R-97-5: 途中の段を辿る間のスクロールは今までどおりで、選択と展開の復元を終えたここで 1 回だけ合わせる。
        // 一覧の側から移ったときは今のフォルダも 1 段開く。開かないとサブフォルダが見えず、移った意味が薄い
        // （ツリーからの移動では開かない。クリックした行の下が勝手に広がるのは、エクスプローラーとも違う）
        if (_alignOnComplete)
        {
            ExpandSelectedRow();
            AlignSelection();
        }
        CompleteSelection(path);
    }

    private void CompleteSelection(string path)
    {
        _pendingSelectionPath = null;
        _alignOnComplete = false;
        ShowSelection();
        _selectionVersion++;
        _selectionContinuationPosted = false;
        _selectionSignalPending = false;
        CancelSelectionFallback();
        _ignoreSelectionEvents = false;
        PublishSelection(path, hasSelection: true);
    }

    private void ScheduleSelectionContinuation(string source)
    {
        if (_pendingSelectionPath is null || _ownerContext is null) return;
        CancelSelectionFallback();
        if (_selectionContinuationRunning)
        {
            _selectionSignalPending = true;
            return;
        }
        if (_selectionContinuationPosted) return;
        _selectionContinuationPosted = true;
        var lifetime = _lifetime;
        var selectionVersion = _selectionVersion;
        _ownerContext.Post(_ =>
        {
            if (lifetime != _lifetime || selectionVersion != _selectionVersion) return;
            _selectionContinuationPosted = false;
            if (_pendingSelectionPath is null || _tree is null) return;
            try { ContinuePendingSelection(); }
            catch (Exception ex)
            {
                _pendingSelectionPath = null;
                ShowSelection();   // R-97-5: 止めた描画を 1 秒待たせずに戻す
                _selectionVersion++;
                _selectionContinuationPosted = false;
                SynchronizationFailed?.Invoke(this, new ShellTreeSynchronizationFailedEventArgs(ex));
            }
        }, null);
    }

    private void ScheduleSelectionFallback()
    {
        if (_pendingSelectionPath is null || _selectionFallback is not null || _ownerContext is null) return;
        var cancellation = new CancellationTokenSource();
        _selectionFallback = cancellation;
        var lifetime = _lifetime;
        var selectionVersion = _selectionVersion;
        _ = DelaySelectionContinuation(cancellation, lifetime, selectionVersion);
    }

    private const int SelectionFallbackMilliseconds = 1500;

    private async Task DelaySelectionContinuation(
        CancellationTokenSource cancellation, int lifetime, int selectionVersion)
    {
        // R-97-2: 次の段へ進むきっかけは展開・追加の通知で、これは通知が来なかったときの保険。
        // 短い間隔で回し続けると、中身の多いフォルダの子を探し直すたびに画面が止まる
        try { await Task.Delay(SelectionFallbackMilliseconds, cancellation.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        var context = _ownerContext;
        if (context is null) return;
        context.Post(_ =>
        {
            if (!ReferenceEquals(_selectionFallback, cancellation))
            {
                return;
            }
            _selectionFallback = null;
            cancellation.Dispose();
            if (lifetime != _lifetime || selectionVersion != _selectionVersion
                || _pendingSelectionPath is null || _tree is null) return;
            try { ContinuePendingSelection(); }
            catch (Exception ex)
            {
                _pendingSelectionPath = null;
                ShowSelection();   // R-97-5: 止めた描画を 1 秒待たせずに戻す
                _selectionVersion++;
                SynchronizationFailed?.Invoke(this, new ShellTreeSynchronizationFailedEventArgs(ex));
            }
        }, null);
    }

    private void CancelSelectionFallback()
    {
        var cancellation = _selectionFallback;
        _selectionFallback = null;
        if (cancellation is null) return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    private bool SelectItem(INameSpaceTreeControl tree, IShellItem root, string path)
    {
        _runDepth = 0;
        if (!_desktopMode)
        {
            var rootPath = Path.TrimEndingDirectorySeparator(ShellItemPath.FileSystemPathOf(root) ?? "");
            if (string.Equals(rootPath, Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
                return SelectVisibleRoot(tree, root);
            return DescendAndSelect(tree, root, ShellItemPath.ParentPathsFromRoot(path), path);
        }

        // R-97: デスクトップツリーは Desktop → This PC(仮想) → ドライブ文字、の順でしか辿れない
        // (実機ゲートで確認済み。マップ済みネットワークドライブもドライブ文字としてのみ現れる)。
        // ContinuePendingSelection が UNC を先に弾くので、ここに来る path は常にローカルドライブのパス。
        // R-97: デスクトップの実フォルダとその配下は、PC の下ではなく最上段（デスクトップ直下）から選ぶ。
        // 利用者が見ているのはそこで、PC → ドライブ経由では辿れないこともある（リダイレクトされたデスクトップ等）
        if (ShellItemPath.FileSystemPathOf(root) is { Length: > 0 } desktopPath)
        {
            var desktop = Path.TrimEndingDirectorySeparator(desktopPath);
            var target = Path.TrimEndingDirectorySeparator(path);
            if (string.Equals(desktop, target, StringComparison.OrdinalIgnoreCase))
                return SelectVisibleRoot(tree, root);
            if (target.StartsWith(desktop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return DescendAndSelect(tree, root, ShellItemPath.ParentPathsFrom(desktop, path), path);
        }

        var computer = ShellItemPath.CreateComputerFolder();
        IShellItem? computerInTree = null;
        IShellItem? driveInTree = null;
        try
        {
            computerInTree = FindChildMatching(tree, root, computer);
            if (computerInTree is null) return false;

            // This PC は Desktop 直下の仮想項目で RootStyle.Expanded の対象外なので、明示的に展開する。
            // 展開直後は子(ドライブ)がまだ列挙されていないことがあるが、それは false を返して既存の
            // OnAfterExpand / OnItemAdded 経由の再試行に任せる(SelectItem 全体が再実行される)。
            if (!AdvanceTo(tree, computerInTree)) return false;

            var driveRoot = ShellItemPath.RootOf(path);
            driveInTree = FindChild(tree, computerInTree, driveRoot);
            if (driveInTree is null) return false;
            if (string.Equals(Path.TrimEndingDirectorySeparator(driveRoot),
                    Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase))
                return SetSelected(tree, driveInTree);
            // ドライブツリーではルートのドライブが最初から展開されているが、PC の下のドライブは閉じたまま。
            // 開かないと子が列挙されず、DescendAndSelect が最初の段で見つけられずにやり直し続ける
            if (!AdvanceTo(tree, driveInTree)) return false;
            return DescendAndSelect(tree, driveInTree, ShellItemPath.ParentPathsFrom(driveRoot, path), path);
        }
        finally
        {
            Marshal.ReleaseComObject(computer);
            if (computerInTree is not null) Marshal.ReleaseComObject(computerInTree);
            if (driveInTree is not null) Marshal.ReleaseComObject(driveInTree);
        }
    }

    /// <summary>SelectItem の起点(root)そのものを選ぶ場合だけの経路。root は AppendRoot に渡した
    /// こちら側の IShellItem で、ツリー内部の実体とは COM の同一性が違うことがあるため、
    /// GetNextItem(FirstVisible) で実体を取り直してから選択する。</summary>
    private bool SelectVisibleRoot(INameSpaceTreeControl tree, IShellItem root)
    {
        var hr = tree.GetNextItem(null!, NextItem.FirstVisible, out var actualRoot);
        if (hr < 0 || actualRoot is null)
        {
            if (actualRoot is not null) Marshal.ReleaseComObject(actualRoot);
            if (hr < 0 && hr is not E_FAIL and not E_INVALIDARG)
                Check(hr, "名前空間ツリーのルートを取得できません。");
            return false;
        }
        try { return SameItem(root, actualRoot) && SetSelected(tree, actualRoot); }
        finally { Marshal.ReleaseComObject(actualRoot); }
    }

    /// <summary>startItem(その実パスへの祖先を辿った後の項目)から parentPaths を 1 段ずつ展開し、
    /// 最後に targetPath の子を選択する。startItem は FindChild 等で得たツリー内在の項目である想定
    /// (SetSelected を直接呼べる。SelectVisibleRoot の再取得は不要)。</summary>
    private bool DescendAndSelect(INameSpaceTreeControl tree, IShellItem startItem, string[] parentPaths, string targetPath)
    {
        IShellItem current = startItem;
        var releaseCurrent = false;
        try
        {
            foreach (var parentPath in parentPaths)
            {
                var child = FindChild(tree, current, parentPath);
                if (child is null) return false;
                if (releaseCurrent) Marshal.ReleaseComObject(current);
                current = child;
                releaseCurrent = true;
                if (!AdvanceTo(tree, current)) return false;
            }

            var target = FindChild(tree, current, targetPath);
            if (target is null) return false;
            try { return SetSelected(tree, target); }
            finally { Marshal.ReleaseComObject(target); }
        }
        finally
        {
            if (releaseCurrent) Marshal.ReleaseComObject(current);
        }
    }

    /// <summary>
    /// R-97-2: 辿り直しの中で次の段 item に着いた。初めて着いた段だけ、表示位置を合わせて（閉じていれば）展開を命じ、
    /// 進んだ時刻を記録する。前の辿り直しで着いた段には、原則として何もしない（展開の完了は OnAfterExpand / OnItemAdded で知る）。
    /// 例外は、いちばん深い段が命じてから一定時間たっても開いていないときの命じ直し（ShouldReissueExpand）。
    /// false は、まだ表示できない項目なので後で辿り直す、の意味。
    /// </summary>
    private bool AdvanceTo(INameSpaceTreeControl tree, IShellItem item)
    {
        var depth = ++_runDepth;
        if (depth < _reachedDepth) return true;

        Check(tree.GetItemState(item, ItemState.Expanded, out var state),
            "名前空間ツリーの展開状態を取得できません。");
        var expanded = (state & ItemState.Expanded) != 0;
        if (depth == _reachedDepth)
        {
            // 命じ直しは進んだことにしない。開かないままなら、見張りが最後に進んでからの期限で失敗を知らせる。
            // 1 回だけ（_expandReissued）: 項目は最初の命令で既に表示済みのはずなので EnsureItemVisible は呼ばない
            // （毎回呼ぶとスクロールバーがちらつく。ReissueExpand を参照）。
            if (NameSpaceTreePolicy.ShouldReissueExpand(expanded, _expandRequestedAt, Environment.TickCount64,
                    SelectionFallbackMilliseconds, _expandReissued))
            {
                ReissueExpand(tree, item);
                _expandRequestedAt = Environment.TickCount64;
                _expandReissued = true;
            }
            return true;
        }

        var ready = expanded ? Reveal(tree, item) : ExpandItem(tree, item);
        if (!ready) return false;
        _reachedDepth = depth;
        _expandRequestedAt = expanded ? 0 : Environment.TickCount64;
        _expandReissued = false;
        LastSelectionProgress = Environment.TickCount64;
        return true;
    }

    private static bool Reveal(INameSpaceTreeControl tree, IShellItem item)
    {
        var hr = tree.EnsureItemVisible(item);
        if (hr == E_INVALIDARG) return false;
        Check(hr, "名前空間ツリーの枝を表示できません。");
        return true;
    }

    /// <summary>
    /// R-97-2: 自動展開はすべてここを通す。SetItemState(NSTCIS_EXPANDED) は S_OK を返しても完了しない項目がある
    /// （AppData\Local で実測。OnBeforeExpand と列挙フラグの問い合わせの後に止まり、OnAfterExpand も子も来ない）。
    /// 同じ項目でも、手で「＞」を押したときと同じく中の SysTreeView32 に TVM_EXPAND を送れば開く。
    /// そのため項目の位置から中のツリーの項目を引いて TVM_EXPAND を送り、引けなかったときだけ SetItemState に戻す。
    /// 位置を引くには項目が表示されている必要があるので、先に EnsureItemVisible する。
    /// </summary>
    private bool ExpandItem(INameSpaceTreeControl tree, IShellItem item)
    {
        if (!Reveal(tree, item)) return false;
        ReissueExpand(tree, item);
        return true;
    }

    /// <summary>
    /// R-97-2: 命じ直し（AdvanceTo の 1 回きりの再送）と、初回の展開（EnsureItemVisible の後）が共有する送信部分。
    /// 命じ直しの側は項目が既に表示されているはずなので、ここでは EnsureItemVisible を呼ばない
    /// （呼ぶと毎回スクロール位置を合わせ直してちらつく）。
    /// </summary>
    private void ReissueExpand(INameSpaceTreeControl tree, IShellItem item)
    {
        if (!SendTreeViewExpand(tree, item))
            Check(tree.SetItemState(item, ItemState.Expanded, ItemState.Expanded),
                "名前空間ツリーの枝を展開できません。");
    }

    /// <summary>
    /// GetItemRect が返すのは画面座標（中のツリーのクライアント座標ではない。そのまま当てると項目の外になる。実測）。
    /// TVM_EXPAND の戻り値は、展開が行われたときでも 0 のことがあった（実測）ので見ない。展開の成否は状態と通知で確かめる。
    /// R-97-2: TVM_HITTEST の Flags が項目の行（アイコン・ラベル・インデント・展開ボタン・右側・状態アイコン）を
    /// 指していない場合は hItem を信用しない。画面座標の前提が崩れたときに別の行を誤って展開しないための保険。
    /// </summary>
    private bool SendTreeViewExpand(INameSpaceTreeControl tree, IShellItem item)
    {
        if (_treeHwnd == IntPtr.Zero) return false;
        var inner = FindWindowEx(_treeHwnd, IntPtr.Zero, "SysTreeView32", null);
        if (inner == IntPtr.Zero) return false;
        if (((INameSpaceTreeControl2)tree).GetItemRect(item, out var rect) < 0) return false;
        var hit = new TreeViewHitTestInfo
        {
            Point = new NativePoint { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 },
        };
        if (!ScreenToClient(inner, ref hit.Point)) return false;
        SendMessage(inner, TVM_HITTEST, IntPtr.Zero, ref hit);
        if (hit.Item == IntPtr.Zero || (hit.Flags & TVHT_ONITEM) == 0) return false;
        SendMessage(inner, TVM_EXPAND, TVE_EXPAND, hit.Item);
        return true;
    }

    /// <summary>
    /// R-97-5: 選んだ項目を、見えている行の中央付近に置き、左端までスクロールする。
    /// 選択の途中の EnsureItemVisible は項目を「見える最小の動き」で出すので、深い所へ辿ると選択が最下段に、
    /// 横は名前の左端に寄り、サブフォルダとアイコン・親の線が隠れる。
    /// 中央は「n/2 行上の項目を先頭の行にする」で作る。末尾に近ければツリー自身がスクロールできる所で止める。
    /// 表示の調整なので戻り値は見ず、失敗しても選択の完了は妨げない。
    /// </summary>
    private void AlignSelection()
    {
        var inner = InnerTree();
        if (inner == IntPtr.Zero) return;
        var selected = SendMessage(inner, TVM_GETNEXTITEM, TVGN_CARET, IntPtr.Zero);
        if (selected != IntPtr.Zero)
        {
            var rowsAbove = (int)SendMessage(inner, TVM_GETVISIBLECOUNT, IntPtr.Zero, IntPtr.Zero) / 2;
            var top = selected;
            for (var i = 0; i < rowsAbove; i++)
            {
                var previous = SendMessage(inner, TVM_GETNEXTITEM, TVGN_PREVIOUSVISIBLE, top);
                if (previous == IntPtr.Zero) break;
                top = previous;
            }
            SendMessage(inner, TVM_SELECTITEM, TVGN_FIRSTVISIBLE, top);
        }
        SendMessage(inner, WM_HSCROLL, SB_LEFT, IntPtr.Zero);
    }

    /// <summary>
    /// R-97-5: 位置を合わせる移動では、辿る途中（段ごとの EnsureItemVisible で今のフォルダが最下段に出る等）を見せず、
    /// 合わせ終えてから見せる（フォルダ参照ツリーの R-52-5 と同じ考え方）。ネットワークで辿るのが遅いと古いツリーの
    /// まま止まって見えるので、1 秒たったら途中でも見せる。止めるのは選択の途中だけで、HoldForAutoExpand（選択の途中では
    /// 働かない）とは場面が重ならない。PrepareSelection は先に ReleaseRedrawHold するので、両方が同時に止めていることはない。
    /// </summary>
    private void HideSelection()
    {
        var inner = InnerTree();
        if (inner == IntPtr.Zero || _ownerContext is null) return;
        SendMessage(inner, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
        var hide = new object();
        _selectionHide = hide;
        _ = ShowSelectionLater(hide, _lifetime);
    }

    private async Task ShowSelectionLater(object hide, int lifetime)
    {
        await Task.Delay(SelectionHideMilliseconds).ConfigureAwait(false);
        _ownerContext?.Post(_ => { if (lifetime == _lifetime) ShowSelection(hide); }, null);
    }

    private const int SelectionHideMilliseconds = 1000;

    /// <summary>止めた描画を戻す。何度呼ばれても 1 回だけ効き、hide を渡すとその停止のときだけ戻す。</summary>
    private void ShowSelection(object? hide = null)
    {
        if (_selectionHide is null || (hide is not null && !ReferenceEquals(hide, _selectionHide))) return;
        _selectionHide = null;
        var inner = InnerTree();
        if (inner == IntPtr.Zero) return;
        SendMessage(inner, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
        InvalidateRect(inner, IntPtr.Zero, true);
    }

    /// <summary>R-97-5: 選んだ行（今のフォルダ）を 1 段開く。子が後から届く（ネットワーク）ときも、展開済みなのでその場に足される。</summary>
    private void ExpandSelectedRow()
    {
        var inner = InnerTree();
        if (inner == IntPtr.Zero) return;
        var selected = SendMessage(inner, TVM_GETNEXTITEM, TVGN_CARET, IntPtr.Zero);
        if (selected != IntPtr.Zero) SendMessage(inner, TVM_EXPAND, TVE_EXPAND, selected);
    }

    private IntPtr InnerTree() =>
        _treeHwnd == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(_treeHwnd, IntPtr.Zero, "SysTreeView32", null);

    /// <summary>
    /// R-97-5: 子の無かった今のフォルダに子が足されると、NSTC は直後に自分で今のフォルダを展開し、
    /// そのスクロールで今のフォルダを最下段へ動かす（実測。足されてから約 15 ms 後）。動いた後に合わせ直すと
    /// 動いて戻る途中が見えうるので、足された時点で描画を止め、展開の後に元の位置へ戻してから描画を再開する。
    /// 位置は項目のハンドルではなくスクロール位置で覚える。止めている間に項目が消されると、無効なハンドルを渡すことになる。
    /// </summary>
    private void HoldForAutoExpand(IntPtr item)
    {
        if (_redrawHold is not null || _ownerContext is null) return;
        var inner = InnerTree();
        if (inner == IntPtr.Zero || ShellItemPath.FileSystemPathOf(item) is not { } path) return;
        var selected = SendMessage(inner, TVM_GETNEXTITEM, TVGN_CARET, IntPtr.Zero);
        if (selected == IntPtr.Zero) return;
        var expanded = ((long)SendMessage(inner, TVM_GETITEMSTATE, selected, (IntPtr)TVIS_EXPANDED) & TVIS_EXPANDED) != 0;
        if (!NameSpaceTreePolicy.ShouldHoldForAutoExpand(SelectionPending, _selectedPath, path, expanded)) return;

        _heldPosition = TreeViewScroll.Capture(inner);
        SendMessage(inner, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
        var hold = new object();
        _redrawHold = hold;
        // 展開が来ない（利用者が折りたたんでいた等）と描画が止まったままになるので、必ず戻す予約もしておく
        _ = ReleaseRedrawHoldLater(hold, _lifetime);
    }

    private async Task ReleaseRedrawHoldLater(object hold, int lifetime)
    {
        await Task.Delay(RedrawHoldMilliseconds).ConfigureAwait(false);
        _ownerContext?.Post(_ => { if (lifetime == _lifetime) ReleaseRedrawHold(hold); }, null);
    }

    private const int RedrawHoldMilliseconds = 500;

    /// <summary>R-97-5: 今のフォルダの展開が来たら戻す。NSTC 自身のスクロールが終わった後で戻すため、すぐには戻さず投げる。</summary>
    private void OnExpandedWhileHeld(IntPtr item)
    {
        if (_redrawHold is not { } hold || _selectedPath is not { } selected) return;
        if (ShellItemPath.FileSystemPathOf(item) is not { } path || !SamePath(path, selected)) return;
        var lifetime = _lifetime;
        _ownerContext?.Post(_ => { if (lifetime == _lifetime) ReleaseRedrawHold(hold); }, null);
    }

    /// <summary>
    /// 止めた位置へ戻して描画を再開する。何度呼ばれても、止めているものに 1 回だけ効く。
    /// hold を渡すと、その停止のときだけ戻す（遅れて届いた古い予約が、後の停止を解かないように）。
    /// </summary>
    private void ReleaseRedrawHold(object? hold = null)
    {
        if (_redrawHold is null || (hold is not null && !ReferenceEquals(hold, _redrawHold))) return;
        _redrawHold = null;
        var inner = InnerTree();
        if (inner == IntPtr.Zero) return;
        TreeViewScroll.Restore(inner, _heldPosition);
        SendMessage(inner, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
        InvalidateRect(inner, IntPtr.Zero, true);
    }

    private const uint TVM_GETITEMSTATE = 0x1127;
    private const int TVIS_EXPANDED = 0x20;
    private const uint WM_SETREDRAW = 0x000B;

    private const uint TVM_GETNEXTITEM = 0x110A;
    private const uint TVM_SELECTITEM = 0x110B;
    private const uint TVM_GETVISIBLECOUNT = 0x1110;
    private static readonly IntPtr TVGN_FIRSTVISIBLE = 0x5;
    private static readonly IntPtr TVGN_PREVIOUSVISIBLE = 0x7;
    private static readonly IntPtr TVGN_CARET = 0x9;
    private const uint WM_HSCROLL = 0x0114;
    private static readonly IntPtr SB_LEFT = 6;

    private const uint TVM_EXPAND = 0x1102;
    private const uint TVM_HITTEST = 0x1111;
    private static readonly IntPtr TVE_EXPAND = 2;
    /// <summary>R-97-2: TVM_HITTEST の結果が項目の行のどこかを指しているかの判定に使うビットの合成
    /// （TVHT_ONITEMICON | LABEL | INDENT | BUTTON | RIGHT | STATEICON）。</summary>
    private const uint TVHT_ONITEM = 0x2 | 0x4 | 0x8 | 0x10 | 0x20 | 0x40;

    [StructLayout(LayoutKind.Sequential)]
    private struct TreeViewHitTestInfo
    {
        public NativePoint Point;
        public uint Flags;
        public IntPtr Item;
    }

    private static IShellItem? FindChild(INameSpaceTreeControl tree, IShellItem parent, string path)
    {
        var expected = ShellItemPath.Create(path);
        try { return FindChildMatching(tree, parent, expected); }
        finally { Marshal.ReleaseComObject(expected); }
    }

    /// <summary>This PC のような、パスからは作れない期待値(既知フォルダー等)で子を探すための下請け。</summary>
    private static IShellItem? FindChildMatching(INameSpaceTreeControl tree, IShellItem parent, IShellItem expected)
    {
        IShellItem? item = null;
        try
        {
            var hr = tree.GetNextItem(parent, NextItem.Child, out item);
            while (hr >= 0 && item is not null)
            {
                var current = item;
                item = null;
                var keepCurrent = false;
                try
                {
                    if (SameItem(expected, current))
                    {
                        keepCurrent = true;
                        return current;
                    }
                    hr = tree.GetNextItem(current, NextItem.Next, out item);
                }
                finally
                {
                    if (!keepCurrent) Marshal.ReleaseComObject(current);
                }
            }
            if (hr < 0 && hr is not E_FAIL and not E_INVALIDARG)
                Check(hr, "名前空間ツリーの項目を列挙できません。");
            return null;
        }
        finally
        {
            if (item is not null) Marshal.ReleaseComObject(item);
        }
    }

    private static bool SameItem(IShellItem left, IShellItem right)
    {
        Check(left.Compare(right, SICHINT_CANONICAL, out var order),
            "Shell項目を比較できません。");
        if (order == 0) return true;
        // R-97: デスクトップ直下の項目はデスクトップを親に持つ識別子で、パスから作った項目と Compare では一致しない。
        // 同じ実フォルダかどうかは実パスで確かめる（実パスを持たない仮想項目はここで一致しない）
        return ShellItemPath.FileSystemPathOf(left) is { } leftPath
            && ShellItemPath.FileSystemPathOf(right) is { } rightPath
            && string.Equals(Path.TrimEndingDirectorySeparator(leftPath), Path.TrimEndingDirectorySeparator(rightPath),
                StringComparison.OrdinalIgnoreCase);
    }

    private bool SetSelected(INameSpaceTreeControl tree, IShellItem item)
    {
        // R-97-2: NSTC はコードからの選択でも OnItemClick を出す。確定扱いにすると現在位置の同期のたびに
        // 同じフォルダを開き直し、フォーカスもファイルリストへ移ってしまう
        _selectingItem = true;
        try
        {
            Check(tree.SetItemState(item, ItemState.Selected, ItemState.Selected),
                "名前空間ツリーの項目を選択できません。");
        }
        finally { _selectingItem = false; }
        Check(tree.GetItemState(item, ItemState.Selected, out var state),
            "名前空間ツリーの選択状態を取得できません。");
        if ((state & ItemState.Selected) == 0)
        {
            return false;
        }
        var ensureHr = tree.EnsureItemVisible(item);
        if (ensureHr == E_INVALIDARG)
        {
            return false;
        }
        Check(ensureHr, "名前空間ツリーの選択項目を表示できません。");
        var selected = IsSelectedItem(tree, item);
        return selected;
    }

    private static bool IsSelectedItem(INameSpaceTreeControl tree, IShellItem expected)
    {
        var hr = tree.GetSelectedItems(out var pointer);
        if (hr < 0)
        {
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
            if (hr == E_INVALIDARG) return false;
            Check(hr, "名前空間ツリーの選択項目を取得できません。");
        }
        if (pointer == IntPtr.Zero) return false;

        IShellItemArray? items = null;
        try
        {
            items = (IShellItemArray)Marshal.GetObjectForIUnknown(pointer);
            Marshal.Release(pointer);
            pointer = IntPtr.Zero;
            Check(items.GetCount(out var count), "名前空間ツリーの選択数を取得できません。");
            for (uint index = 0; index < count; index++)
            {
                var itemHr = items.GetItemAt(index, out var selected);
                if (itemHr < 0)
                {
                    if (selected is not null) Marshal.ReleaseComObject(selected);
                    Check(itemHr, "名前空間ツリーの選択項目を取得できません。");
                }
                if (selected is null) continue;
                try
                {
                    if (SameItem(expected, selected)) return true;
                }
                finally { Marshal.ReleaseComObject(selected); }
            }
            return false;
        }
        finally
        {
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
            if (items is not null) Marshal.ReleaseComObject(items);
        }
    }

    private void SelectionFrom(IntPtr array)
    {
        if (!_acceptEvents) return;
        if (_pendingSelectionPath is not null)
        {
            ScheduleSelectionContinuation("selection-changed");
            return;
        }
        if (_ignoreSelectionEvents) return;
        PublishSelection(ShellItemPath.FileSystemPathsOf(array).FirstOrDefault(), hasSelection: array != IntPtr.Zero);
    }

    /// <summary>R-97: hasSelection は「ツリーで何かは選ばれているか」。path が無くても、パスを持たない
    /// 項目が選ばれていることはある(HasSelectionWithoutPath はその区別に使う)。</summary>
    private void PublishSelection(string? path, bool hasSelection)
    {
        _selectedPath = path;
        HasSelectionWithoutPath = hasSelection && path is null;
        SelectionChanged?.Invoke(this, new ShellTreeSelectionChangedEventArgs(path));
    }

    private static bool ExceptionBranchesChanged(CurrentPathShellItemFilter filter, string oldPath, string newPath)
    {
        foreach (var child in PathFromRoot(oldPath).Concat(PathFromRoot(newPath)))
        {
            if (NameSpaceTreePolicy.IsCurrentPathOrAncestor(child, oldPath)
                != NameSpaceTreePolicy.IsCurrentPathOrAncestor(child, newPath)
                && filter.RequiresException(child)) return true;
        }
        return false;

        static IEnumerable<string> PathFromRoot(string path) =>
            ShellItemPath.ParentPathsFromRoot(path).Append(path);
    }

    /// <summary>
    /// R-97: 作り直す前に開いていた枝の復元を、選択が済んでから一定時間で諦める。消えた枝や
    /// 表示対象から外れた枝は見つからないので、期限が無いと選択が完了せず、選択と EnsureItemVisible を
    /// やり直し続ける（スクロールが最下部に固定され、以後の移動にも追従しなくなる）。復元は見た目だけなので捨ててよい。
    /// </summary>
    private bool ExpansionRestoreExpired()
    {
        const long GiveUpMilliseconds = 3000;
        var now = Environment.TickCount64;
        if (_expansionRestoreDeadline == 0) _expansionRestoreDeadline = now + GiveUpMilliseconds;
        if (now < _expansionRestoreDeadline) return false;
        _pendingExpandedPaths.Clear();
        return true;
    }

    /// <summary>
    /// R-97: 展開を命じた枝は復元待ちから外す。辿り直しのたびに命じ直すと、そのたびに EnsureItemVisible で
    /// スクロールしてちらつくうえ、読み込み中の枝が速く開くわけでもない（R-97-2 の自動展開と同じ理由）。
    /// </summary>
    private bool RestorePendingExpansion(INameSpaceTreeControl tree)
    {
        foreach (var expandedPath in _pendingExpandedPaths.OrderBy(path => path.Length).ToList())
        {
            var item = FindVisibleItem(tree, expandedPath);
            if (item is null)
            {
                return false;
            }
            try
            {
                Check(tree.GetItemState(item, ItemState.Expanded, out var state),
                    "名前空間ツリーの展開状態を取得できません。");
                if ((state & ItemState.Expanded) == 0 && !ExpandItem(tree, item)) return false;
                _pendingExpandedPaths.Remove(expandedPath);
            }
            finally { Marshal.ReleaseComObject(item); }
        }
        return true;
    }

    private static HashSet<string> ExpandedPaths(INameSpaceTreeControl tree)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IShellItem? item = null;
        try
        {
            var hr = tree.GetNextItem(null!, NextItem.FirstVisible, out item);
            while (hr >= 0 && item is not null)
            {
                var current = item;
                item = null;
                try
                {
                    Check(tree.GetItemState(current, ItemState.Expanded, out var state),
                        "名前空間ツリーの展開状態を取得できません。");
                    if ((state & ItemState.Expanded) != 0 && ShellItemPath.FileSystemPathOf(current) is { } path)
                        paths.Add(path);
                    hr = tree.GetNextItem(current, NextItem.NextVisible, out item);
                }
                finally { Marshal.ReleaseComObject(current); }
            }
            if (hr < 0 && hr is not E_FAIL and not E_INVALIDARG)
                Check(hr, "名前空間ツリーの展開項目を列挙できません。");
            return paths;
        }
        finally
        {
            if (item is not null) Marshal.ReleaseComObject(item);
        }
    }

    private static IShellItem? FindVisibleItem(INameSpaceTreeControl tree, string path)
    {
        IShellItem? item = null;
        try
        {
            var hr = tree.GetNextItem(null!, NextItem.FirstVisible, out item);
            while (hr >= 0 && item is not null)
            {
                var current = item;
                item = null;
                var keepCurrent = false;
                try
                {
                    if (SamePath(ShellItemPath.FileSystemPathOf(current) ?? "", path))
                    {
                        keepCurrent = true;
                        return current;
                    }
                    hr = tree.GetNextItem(current, NextItem.NextVisible, out item);
                }
                finally
                {
                    if (!keepCurrent) Marshal.ReleaseComObject(current);
                }
            }
            if (hr < 0 && hr is not E_FAIL and not E_INVALIDARG)
                Check(hr, "名前空間ツリーの項目を列挙できません。");
            return null;
        }
        finally
        {
            if (item is not null) Marshal.ReleaseComObject(item);
        }
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);



    private void ClickFrom(IntPtr item, ShellTreeHitTest hitTest, ShellTreeClickType clickType)
    {
        if (_acceptEvents && !_selectingItem)

            ItemClicked?.Invoke(this, new ShellTreeClickEventArgs(ShellItemPath.FileSystemPathOf(item), hitTest, clickType));
    }

    private void RequestCommit()
    {
        if (!_acceptEvents) return;
        // R-97-2: NSTC はキーでの選択移動の OnSelectionChanged をダブルクリック時間ほど遅らせて出す。
        // 矢印の直後の Enter で一つ前のフォルダを確定しないよう、その場の選択を読み直す
        if (_pendingSelectionPath is null && _tree is not null
            && _tree.GetSelectedItems(out var selection) >= 0 && selection != IntPtr.Zero)
        {
            try { PublishSelection(ShellItemPath.FileSystemPathsOf(selection).FirstOrDefault(), hasSelection: true); }
            finally { Marshal.Release(selection); }
        }
        CommitRequested?.Invoke(this, EventArgs.Empty);
    }


    private void RequestTab()
    {
        if (_acceptEvents) TabPressed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>R-97-3: ReTAC の割り当てを優先するため、Enter/Tab 以外のキーを NSTC 既定の処理より先に通知する。
    /// Control.ModifierKeys はこの呼び出しと同じ UI スレッドで見るので、押下時の状態と一致する。</summary>
    private bool RequestKey(Keys keyCode)
    {
        if (!_acceptEvents) return false;
        var args = new ShellTreeKeyEventArgs(keyCode | Control.ModifierKeys);
        KeyPressed?.Invoke(this, args);
        return args.Handled;
    }

    // R-146-1: ドラッグ中の項目が仮想項目か（DragEnter で決める。識別子の複製はドロップのときだけ作る）
    private bool _dropVirtual;

    private void ReplaceDropSources(IntPtr data)
    {
        _dropSources = ShellItemPath.FileSystemPathsOf(data);
        _dropVirtual = _dropSources.Length == 0 && VirtualItems.IsVirtualArray(data);
    }

    /// <summary>
    /// R-97-3 / §9: パスを持たない項目(仮想項目)は転送先にしない(Phase10.2 技術確認: 実機 OK)。
    /// 項目の上（位置 0）の通知だけを受け、項目の間は OnDragPosition / OnDropPosition で断る（R-97-3）。
    /// 自動展開は位置 0 の通知に紐づくので、断っても残る。
    /// </summary>
    /// <summary>
    /// R-97-3 / R-78: ツリーの項目を指しているときの効果。ファイルリストと同じ判定で決め、実体の無い項目では禁止にする。
    /// NSTC がこれを呼ぶのは、指した先のシェルのフォルダが受け付けない項目（PC など）の上だけ。普通のフォルダの上では
    /// 呼ばれず、効果も説明もシェルのフォルダが決める（自分のサブフォルダでも「◯◯へ移動」になる）。その表示はシェルに
    /// 任せ（利用者が了承）、落とせない所へのドロップは FilesDropped の先で止める。
    /// </summary>
    private void UpdateDropFeedback(IntPtr over, IntPtr data, uint keyState, ref uint effect)
    {
        if (!_acceptEvents) return;
        var destination = ShellItemPath.FileSystemPathOf(over);
        effect = _dropVirtual ? TreeVirtualEffect(destination, effect)
            : _dropSources.Length == 0 ? 0u : TreeDropEffect(_dropSources[0], destination, keyState, effect, DragButtonState.Right);
    }

    /// <summary>
    /// R-111-2: 右ボタンのドラッグ中は、左ボタンなら何も起きない所（別のドライブで移動だけ・リンクだけ）でも
    /// メニューが出る所なら落とせる効果を返す。0 のままだと OLE が OnDrop を呼ばず、右ドロップのメニューが出せない
    /// （ファイルリスト等の DropFeedback.Apply と同じ判定。NSTC が普通のフォルダの上でこれを呼ぶことは無いが、
    /// シェルが断る項目の上や呼び出し方が変わった場合の保険として、他の受け口と合わせておく）。
    /// </summary>
    internal static uint TreeDropEffect(string source, string? destination, uint keyState, uint allowed, bool rightButton)
    {
        var action = destination is null
            ? ReTAC.Domain.FileOps.DropAction.None
            : ReTAC.Domain.FileOps.DropRules.Allow(
                ReTAC.Domain.FileOps.DropRules.DecideForTree(source, destination,
                    ctrl: (keyState & MK_CONTROL) != 0, shift: (keyState & MK_SHIFT) != 0),
                copyAllowed: (allowed & DROPEFFECT_COPY) != 0, moveAllowed: (allowed & DROPEFFECT_MOVE) != 0);
        var effect = action switch
        {
            ReTAC.Domain.FileOps.DropAction.Copy => DROPEFFECT_COPY,
            ReTAC.Domain.FileOps.DropAction.Move => DROPEFFECT_MOVE,
            _ => 0u,
        };
        if (!rightButton || effect != 0 || destination is null) return effect;

        var model = ReTAC.Domain.FileOps.DropRouting.Menu(source, destination,
            copyAllowed: (allowed & DROPEFFECT_COPY) != 0, moveAllowed: (allowed & DROPEFFECT_MOVE) != 0,
            linkAllowed: (allowed & DROPEFFECT_LINK) != 0);
        if (model is null) return effect;

        return ReTAC.Domain.FileOps.DropRouting.RightDragEffect(model.Value) switch
        {
            ReTAC.Domain.FileOps.DropChoice.Copy => DROPEFFECT_COPY,
            ReTAC.Domain.FileOps.DropChoice.Move => DROPEFFECT_MOVE,
            _ => DROPEFFECT_LINK,
        };
    }

    /// <summary>R-146-1 / S1: 仮想項目は、宛先が実フォルダならコピーだけ（右ボタンでもメニューはコピーだけなので同じ）。</summary>
    internal static uint TreeVirtualEffect(string? destination, uint allowed) =>
        destination is not null && ReTAC.Domain.FileOps.DropRules.DecideVirtual((allowed & DROPEFFECT_COPY) != 0) == ReTAC.Domain.FileOps.DropAction.Copy
            ? DROPEFFECT_COPY : 0u;

    /// <summary>
    /// R-146-1: NSTC の OnDrop には項目の一覧が来ない（実機）。そのときは包んだ受け口が Drop の間だけ渡すデータから取り出す。
    /// 受け口を包めなかったときは取り出せず、ドロップは何もしない（パスを持つ項目と違い、ドラッグ中に覚えておける物が無い）
    /// </summary>
    private static VirtualItems? VirtualItemsOf(IntPtr array)
    {
        if (array != IntPtr.Zero) return VirtualItems.FromShellItemArray(array);
        var data = ShellTreeDropTap.DroppingData;
        if (data == IntPtr.Zero) return null;
        var com = Marshal.GetObjectForIUnknown(data);
        // FromDataObject は項目の識別子を複写して返す。RCW は取るたびに数が増えるので、使い終えたら同じ数だけ戻す
        try { return VirtualItems.FromDataObject(com); }
        finally { if (Marshal.IsComObject(com)) Marshal.ReleaseComObject(com); }
    }

    private void DropFrom(IntPtr over, IntPtr data, uint keyState, ref uint effect)
    {
        var allowed = effect;
        try
        {
            if (data != IntPtr.Zero) ReplaceDropSources(data);
            var destination = ShellItemPath.FileSystemPathOf(over);
            if (_acceptEvents && destination is not null && _dropSources.Length > 0)
                FilesDropped?.Invoke(this, new ShellTreeDropEventArgs(_dropSources, destination, keyState, (DragDropEffects)allowed));
            else if (_acceptEvents && destination is not null && _dropVirtual && FilesDropped is { } handler
                     && VirtualItemsOf(data) is { } items)
                handler(this, new ShellTreeDropEventArgs([], destination, keyState, (DragDropEffects)allowed) { Virtual = items });   // R-146-1
        }
        finally
        {
            effect = (uint)DragDropEffects.None; // Shell自身には即時転送させず、ReTAC側の確認経路へ渡す。
            _dropSources = [];
            _dropVirtual = false;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class EventSink(NameSpaceTreeHost host) : INameSpaceTreeControlEvents, INameSpaceTreeControlDropHandler
    {
        private NameSpaceTreeHost? _host = host;
        internal void Detach() => _host = null;

        public int OnItemClick(IntPtr item, ShellTreeHitTest hitTest, ShellTreeClickType clickType)
        {
            try { _host?.ClickFrom(item, hitTest, clickType); }
            catch (Exception) { }
            // 右クリックは S_FALSE で NSTC 既定の処理（シェルメニュー）に任せる（R-97-3）
            return (hitTest & ShellTreeHitTest.Button) != 0
                || (clickType & ShellTreeClickType.ButtonMask) == ShellTreeClickType.Right ? S_FALSE : S_OK;
        }

        public int OnSelectionChanged(IntPtr selection)
        {
            try { _host?.SelectionFrom(selection); }
            catch (Exception) { }
            return S_OK;
        }

        // R-111-2 / T1: ここで DragButtonState.Enter / Over を呼ばない。ShellTreeDropTap が入っているときは
        // タップ側が KeyState を覚えるので二重になり、入っていないとき（フォールバック）は NSTC がシェルの断る
        // 項目の上でしかこれらを呼ばないうえ、OnDragLeave はここでは Reset しない（NSTC が項目ごとに呼ぶか
        // OnDrop の直前にしか呼ばないため、Reset すると本物の右ドラッグの印まで消えてしまう）。
        // その結果、右ドラッグが断られる項目の上を通って別の場所で終えると Right=true が残ったままになり、
        // 後続の左ドロップで右ドロップ用のメニューが出てしまう。ReTAC 自身の右ドラッグは
        // DragButtonState.SourceRight（ShellDrag が管理）で別途見分けているので、ここで覚える必要はない。
        public int OnDragEnter(IntPtr over, IntPtr data, bool outsideSource, uint keyState, ref uint effect)
        {
            var hr = CacheDropSources(data);
            _host?.UpdateDropFeedback(over, data, keyState, ref effect);
            return hr;
        }

        public int OnDragOver(IntPtr over, IntPtr data, uint keyState, ref uint effect)
        {
            var hr = CacheDropSources(data);
            _host?.UpdateDropFeedback(over, data, keyState, ref effect);
            return hr;
        }

        /// <summary>
        /// R-97-3: 位置の通知は「項目の上」だけを受け取り、「項目と項目の間」は断る。
        /// シェルのフォルダの並びは ReTAC が決めるものではないので、間へ差し込む操作が無い。
        /// 受けたままにすると NSTC が挿入線を出し、そこが上位のフォルダへのドロップとして成立してしまう。
        /// 項目の上は負の値（実測では -1）で来る。正の値が挿入位置。
        /// 上をそのまま通すことで、フォルダの上で待つと開く NSTC 標準の自動展開は残る（実機確認済み）。
        /// </summary>
        public int OnDragPosition(IntPtr over, IntPtr data, int newPosition, int oldPosition)
        {
            var hr = CacheDropSources(data);
            return newPosition < 0 ? hr : S_FALSE;
        }

        public int OnDrop(IntPtr over, IntPtr data, int position, uint keyState, ref uint effect)
        {
            try { _host?.DropFrom(over, data, keyState, ref effect); }
            catch (Exception) { ClearDropSources(); }
            finally { effect = (uint)DragDropEffects.None; }
            return S_OK;
        }

        /// <summary>R-97-3: OnDragPosition と対にする。断った位置へ落とさせない。</summary>
        public int OnDropPosition(IntPtr over, IntPtr data, int newPosition, int oldPosition)
        {
            var hr = CacheDropSources(data);
            return newPosition < 0 ? hr : S_FALSE;
        }

        public int OnDragLeave(IntPtr over)
        {
            ClearDropSources();
            return S_OK;
        }

        public int OnPropertyItemCommit(IntPtr item) => S_OK;
        public int OnItemStateChanging(IntPtr item, ItemState mask, ItemState state) => S_OK;
        public int OnItemStateChanged(IntPtr item, ItemState mask, ItemState state) => S_OK;
        // R-97-2 / Step4-5: 矢印・Home・End・PageUp・PageDown は S_FALSE でツリー標準の処理へ渡し、
        // 現在位置（選択中の実フォルダ）は変えない。Enter だけが確定、Tab だけがファイルビューへ戻す合図で、
        // どちらもツリー既定の動作（ラベル編集の開始・既定のタブ移動）をさせないため S_OK で止める。
        public int OnKeyboardInput(uint message, nuint wParam, nint lParam)
        {
            try
            {
                if (message == WM_KEYDOWN)
                {
                    _host?.AbandonPendingSelection();
                    if ((int)wParam == VK_RETURN) { _host?.RequestCommit(); return S_OK; }
                    if ((int)wParam == VK_TAB) { _host?.RequestTab(); return S_OK; }
                    // R-97-3: ReTAC のコマンドとして処理したキーの WM_CHAR をツリーへ届けない。届くと頭文字検索で選択が動き、
                    // 一致しなければ警告音が鳴る（テンキーのドライブ移動など）。コマンドはここでダイアログを開くことがあり、
                    // その中で WM_CHAR が配られてしまうので、処理の後ではなく前にキューから外し、処理しなかったときだけ戻す
                    var hasChar = PeekMessage(out var charMessage, IntPtr.Zero, WM_CHAR, WM_CHAR, PM_REMOVE);
                    var handled = false;
                    try { handled = _host?.RequestKey((Keys)(int)wParam) == true; }
                    finally
                    {
                        if (hasChar && !handled)
                            PostMessage(charMessage.Hwnd, charMessage.Message, charMessage.WParam, charMessage.LParam);
                    }
                    if (handled) return S_OK;
                }
            }
            catch (Exception) { }
            return S_FALSE;
        }
        public int OnBeforeExpand(IntPtr item) => S_OK;
        public int OnAfterExpand(IntPtr item)
        {
            try { _host?.OnExpandedWhileHeld(item); }
            catch (Exception) { }
            try
            {
                _host?.ScheduleSelectionContinuation(
                    $"after-expand path={ShellItemPath.FileSystemPathOf(item) ?? "<null>"}");
            }
            catch (Exception) { }
            return S_OK;
        }
        public int OnBeginLabelEdit(IntPtr item) => S_OK;
        public int OnEndLabelEdit(IntPtr item) => S_OK;
        public int OnGetToolTip(IntPtr item, IntPtr tip, int characterCount) => E_NOTIMPL;
        public int OnBeforeItemDelete(IntPtr item) => S_OK;
        public int OnItemAdded(IntPtr item, bool isRoot)
        {
            try { if (!isRoot) _host?.HoldForAutoExpand(item); }
            catch (Exception) { }
            try
            {
                _host?.ScheduleSelectionContinuation(
                    $"item-added root={isRoot} path={ShellItemPath.FileSystemPathOf(item) ?? "<null>"}");
            }
            catch (Exception) { }
            return S_OK;
        }
        public int OnItemDeleted(IntPtr item, bool isRoot) => S_OK;
        // R-97-3: S_OK で null を返すと、NSTC は空のメニューを使おうとしてプロセスごと落ちる（実機）。
        // E_NOTIMPL で NSTC 標準のシェルメニューに任せる。実体の無い項目（PC 等）にもメニューが出る
        public int OnBeforeContextMenu(IntPtr item, ref Guid iid, out IntPtr result) { result = IntPtr.Zero; return E_NOTIMPL; }
        public int OnAfterContextMenu(IntPtr item, IntPtr contextMenu, ref Guid iid, out IntPtr result) { result = IntPtr.Zero; return E_NOTIMPL; }
        public int OnBeforeStateImageChange(IntPtr item) => S_OK;
        // S_OK で -1 を返すと「アイコンなし」と受け取られ、ツリーにアイコンが出なくなる。E_NOTIMPL で NSTC 標準のシェルアイコンに任せる
        public int OnGetDefaultIconIndex(IntPtr item, out int defaultIcon, out int openIcon) { defaultIcon = -1; openIcon = -1; return unchecked((int)0x80004001); }

        private int CacheDropSources(IntPtr data)
        {
            try { _host?.ReplaceDropSources(data); }
            catch (Exception) { ClearDropSources(); }
            return S_OK;
        }

        private void ClearDropSources()
        {
            if (_host is not { } host) return;
            host._dropSources = [];
            host._dropVirtual = false;
        }
    }

    private const uint PM_REMOVE = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, ref TreeViewHitTestInfo lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);


    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

}
