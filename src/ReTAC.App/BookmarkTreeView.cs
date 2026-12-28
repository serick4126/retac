using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ReTAC.Domain.Commands;
using ReTAC.Domain.Navigation;
using ReTAC.Shell;
using Timer = System.Windows.Forms.Timer;

namespace ReTAC.App;

/// <summary>
/// R-98: 左パネルのブックマークビュー。「ブックマークバー」「その他のブックマーク」を固定のルートにして、BookmarkSet 全体を木で出す。
/// 実行・右クリック・転送・保存はバーと同じ処理（IBookmarkHost / MainForm）を通す。ファイル操作コマンドはここでは実行しない。
/// </summary>
public sealed class BookmarkTreeView : TreeView
{
    private const string PlaceholderText = "ここへドラッグして追加";
    /// <summary>空の固定ルートの下の案内の行。選べないが、落とせばそのルートへ入る。</summary>
    private static readonly object PlaceholderTag = new();

    private readonly BookmarkItems _items;
    private readonly ImageList _images = new() { ColorDepth = ColorDepth.Depth32Bit };
    /// <summary>グループの上で止まったら開く（バーと同じ）。</summary>
    private readonly Timer _hold = new() { Interval = 1000 };
    /// <summary>作り直しをまたいで持つ、このウィンドウで展開中のグループ ID（R-96-2: 状態はウィンドウごと）。</summary>
    private HashSet<string> _expanded;
    private bool _barExpanded = true, _otherExpanded = true;
    private bool _building, _dragged;
    private TreeNode? _holding, _highlight;
    private (TreeNode Node, int After)? _insert;
    private Drop? _drop;

    /// <summary>落とす先。Transfer があればそのフォルダへの転送、無ければ List の Index の前へ入れる。</summary>
    private sealed record Drop(List<Bookmark>? List, int Index, string? Transfer, BookmarkDropMode Mode = BookmarkDropMode.Standard);

    public event EventHandler? FocusFileViewRequested;
    /// <summary>ReTAC のキー割り当て。MainForm は左パネルの 5 コマンドだけを実行して Handled にする（R-98 / Q63）。</summary>
    public event EventHandler<KeyEventArgs>? CommandKeyRequested;
    /// <summary>右クリック。Bookmark は項目、List は追加系で足す並び（固定ルート）。両方 null なら空いた所。</summary>
    public event Action<Bookmark?, List<Bookmark>?, Point>? ContextMenuRequested;
    public event EventHandler? ExpandedGroupsChanged;

    public BookmarkTreeView(BookmarkItems items, IEnumerable<string> expandedGroupIds)
    {
        _items = items;
        _expanded = [.. expandedGroupIds];
        HideSelection = false;
        LabelEdit = false;   // F2 で名前を変えない（Q45）
        ShowNodeToolTips = true;
        AllowDrop = true;
        BorderStyle = BorderStyle.None;
        ResetImages();
        ImageList = _images;
        _hold.Tick += (_, _) =>
        {
            _hold.Stop();
            _holding?.Expand();
        };
        Disposed += (_, _) =>
        {
            _hold.Dispose();
            _images.Dispose();   // TreeView は渡された ImageList を破棄しない。ウィンドウを閉じるたびに残る
        };
    }

    private void ResetImages()
    {
        _images.Images.Clear();
        _images.ImageSize = new Size(LogicalToDeviceUnits(16), LogicalToDeviceUnits(16));
        _images.Images.Add("", new Bitmap(_images.ImageSize.Width, _images.ImageSize.Height));   // 絵の無い項目
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyDpi();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDpi();   // R-66-5: 窓ができて DPI が決まったときは、変更の知らせが来ない
    }

    /// <summary>R-66-2 / R-66-5: 前の大きさのアイコンを引き伸ばさず、今の大きさで取り直す。</summary>
    private void ApplyDpi()
    {
        if (_images.ImageSize.Width == LogicalToDeviceUnits(16)) return;
        ResetImages();
        Rebuild();
    }

    /// <summary>今の BookmarkSet から作り直す。展開状態・選択は ID で引き継ぐ（名前変更・移動の後も同じグループに付く）。</summary>
    public void Rebuild()
    {
        if (Nodes.Count == 2)
        {
            _expanded = [.. ExpandedGroupIds];
            (_barExpanded, _otherExpanded) = (Nodes[0].IsExpanded, Nodes[1].IsExpanded);
        }
        var selectedId = (SelectedNode?.Tag as Bookmark)?.Id;
        var topId = (TopNode?.Tag as Bookmark)?.Id;
        var set = _items.Host.Bookmarks;
        var paths = new List<(TreeNode Node, string Path, BookmarkDropMode Mode)>();
        _building = true;
        BeginUpdate();
        try
        {
            Nodes.Clear();
            Nodes.Add(Root("ブックマークバー", set.Bar, paths));
            Nodes.Add(Root("その他のブックマーク", set.Other, paths));
            // 初回は 2 つの固定ルートを開き、利用者のグループは保存した状態（Q50）
            if (_barExpanded) Nodes[0].Expand();
            if (_otherExpanded) Nodes[1].Expand();
            var byId = All(Nodes).Where(n => n.Tag is Bookmark).ToDictionary(n => ((Bookmark)n.Tag!).Id);
            foreach (var id in _expanded) if (byId.GetValueOrDefault(id) is { Tag: Bookmark { Kind: BookmarkKind.Group } } node) node.Expand();
            SelectedNode = selectedId is not null ? byId.GetValueOrDefault(selectedId) : null;
            if (topId is not null && byId.GetValueOrDefault(topId) is { } top) TopNode = top;
        }
        finally
        {
            EndUpdate();
            _building = false;
        }
        LoadIcons(paths);
    }

    /// <summary>このウィンドウで展開中のグループ ID。今あるグループだけなので、消えたグループの状態は残らない。</summary>
    public IEnumerable<string> ExpandedGroupIds =>
        All(Nodes).Where(n => n is { IsExpanded: true, Tag: Bookmark { Kind: BookmarkKind.Group } }).Select(n => ((Bookmark)n.Tag!).Id);

    private static IEnumerable<TreeNode> All(TreeNodeCollection nodes) =>
        nodes.Cast<TreeNode>().SelectMany(n => All(n.Nodes).Prepend(n));

    private TreeNode Root(string text, List<Bookmark> list, List<(TreeNode, string, BookmarkDropMode)> paths)
    {
        var root = new TreeNode(text) { Tag = list };
        AddChildren(root, list, paths);
        if (list.Count == 0) root.Nodes.Add(new TreeNode(PlaceholderText) { Tag = PlaceholderTag, ForeColor = SystemColors.GrayText });
        return root;
    }

    private void AddChildren(TreeNode parent, List<Bookmark> list, List<(TreeNode, string, BookmarkDropMode)> paths)
    {
        foreach (var b in list)
        {
            var name = BookmarkRules.DisplayName(b, _items.Host.LabelOf);
            // R-140-2: 読み込みが済むまではアイコンがある前提で作り（前置きなし）、取れなかった行だけ LoadIcons が付け直す
            var node = NodeFor(b, name, iconShown: _items.IconPath(b) is not null);
            SetImage(node, GlyphKey(b));
            if (_items.IconPath(b) is { } path) paths.Add((node, path, b.Kind == BookmarkKind.Folder ? b.DropMode : BookmarkDropMode.Standard));
            if (b.Children is { } children) AddChildren(node, children, paths);
            parent.Nodes.Add(node);
        }
    }

    /// <summary>R-140-2: ノードの名前（アイコンが無ければ [+] / [−] 付き）とツールチップ（パス＋ドロップの行）。ハンドル無しで作れる。</summary>
    internal static TreeNode NodeFor(Bookmark b, string name, bool iconShown)
    {
        var tip = b.Kind is BookmarkKind.Folder or BookmarkKind.File ? BookmarkPath.Display(b) : "";   // R-147: 印を外した式
        if (BookmarkItems.DropModeLine(b) is { } line) tip += Environment.NewLine + line;
        return new TreeNode(BookmarkItems.Shown(b, name, iconShown)) { Tag = b, ToolTipText = tip };
    }

    /// <summary>R-140-1: 印付きと印なしを分けるため、キーはパスと指定の組。</summary>
    private static string PathKey(string path, BookmarkDropMode mode) => "path:" + path + (mode == BookmarkDropMode.Standard ? "" : "|" + mode);

    // ---- アイコン（バーと同じ絵。シェルのアイコンは応答しないドライブで待たされるので裏で取る。N-05） ----

    private string GlyphKey(Bookmark b)
    {
        var key = b.Kind == BookmarkKind.Group ? "glyph:group" : b.Kind == BookmarkKind.Command ? "glyph:" + b.Target : "";
        if (key.Length == 0 || _images.Images.ContainsKey(key)) return key;
        if (_items.Glyph(b) is not { } glyph) return "";
        _images.Images.Add(key, glyph);
        return key;
    }

    private static void SetImage(TreeNode node, string key) => (node.ImageKey, node.SelectedImageKey) = (key, key);

    // ponytail: 取ったアイコンは作り直しをまたいで取っておき、消さない。ブックマークの件数までしか増えない
    private void LoadIcons(List<(TreeNode Node, string Path, BookmarkDropMode Mode)> paths)
    {
        var missing = paths.Select(p => (p.Path, p.Mode)).Where(p => !_images.Images.ContainsKey(PathKey(p.Path, p.Mode))).Distinct().ToList();
        var size = _images.ImageSize.Width;
        void Apply()
        {
            foreach (var (node, path, mode) in paths)
            {
                if (node.TreeView != this) continue;
                var key = PathKey(path, mode);
                if (_images.Images.ContainsKey(key)) SetImage(node, key);
                else if (node.Tag is Bookmark b)
                    node.Text = BookmarkItems.Shown(b, BookmarkRules.DisplayName(b, _items.Host.LabelOf), iconShown: false);   // R-140-2: 取れなかった
            }
        }
        if (missing.Count == 0) { Apply(); return; }
        if (!IsHandleCreated)
        {
            // ビューは選ぶまで窓を持たず、結果を UI スレッドへ戻せない。窓ができてから読む（作り直しで外れた行は Apply が飛ばす）
            EventHandler? later = null;
            later = (_, _) => { HandleCreated -= later; LoadIcons(paths); };
            HandleCreated += later;
            return;
        }
        Task.Run(() =>
        {
            // バーと同じく 1 件ずつ受け止める。1 件の例外で全体を捨てると、取れた分の Bitmap が捨てられずに残る
            ShellIcons? icons = null;
            try { icons = new ShellIcons(size); }
            catch (Exception) { }
            using (icons)
                return BookmarkItems.LoadAll(missing.Select(p => (p, p.Path)),
                    path => icons?.ForPath(path) is { } b ? new Bitmap(b) : null);
        }).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully) return;
            // 載せなかった Bitmap は GC を待たずに捨てる（窓が閉じた・並行した読み込みが先に載せた）
            static void DisposeAll(IEnumerable<((string, BookmarkDropMode), Bitmap? Image)> results) { foreach (var r in results) r.Image?.Dispose(); }
            if (IsDisposed || !IsHandleCreated) { DisposeAll(task.Result); return; }
            try
            {
                BeginInvoke(() =>
                {
                    if (size != _images.ImageSize.Width) { DisposeAll(task.Result); return; }   // R-66-5: 読んでいる間に拡大率が変わった。作り直した側が取り直す
                    foreach (var ((path, mode), image) in task.Result)
                    {
                        if (image is null) continue;
                        if (_images.Images.ContainsKey(PathKey(path, mode))) image.Dispose();
                        else
                        {
                            BookmarkBadge.Draw(image, mode, Program.StartupOs.HighContrast);   // R-140-1
                            _images.Images.Add(PathKey(path, mode), image);
                        }
                    }
                    Apply();
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                DisposeAll(task.Result);   // 読んでいる間に窓が閉じた
            }
        });
    }

    // ---- 実行（Q14: Web ブラウザーと同じくシングルクリック） ----

    private void Run(TreeNode node)
    {
        switch (node.Tag)
        {
            case List<Bookmark>:
            case Bookmark { Kind: BookmarkKind.Group }:
                node.Toggle();
                break;
            case Bookmark { Kind: BookmarkKind.Folder } b:
                // R-147: 使えない項目は移らず知らせる
                if (BookmarkPath.Resolve(b, Environment.GetEnvironmentVariable) is { } folder) _items.Host.JumpTo(folder);   // フォーカスはビューに残す（Q52。MainForm が見る）
                else _items.Host.BookmarkUnusable(b);
                break;
            case Bookmark { Kind: BookmarkKind.File } b:
                if (BookmarkPath.Resolve(b, Environment.GetEnvironmentVariable) is not { } file) _items.Host.BookmarkUnusable(b);
                else if (File.Exists(file)) _items.Host.OpenFile(file);
                else _items.Host.BookmarkMissing(b);
                break;
            case Bookmark { Kind: BookmarkKind.Command } b when CommandTarget.Parse(b.Target) is { } target:
                _items.Host.Execute(target);
                break;
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _dragged = false;
        base.OnMouseDown(e);
    }

    protected override void OnNodeMouseClick(TreeNodeMouseClickEventArgs e)
    {
        base.OnNodeMouseClick(e);
        // 展開ボタンは標準の開閉だけ。行の余白・字下げも実行しない。ドラッグを始めたら実行しない
        if (e.Button != MouseButtons.Left || _dragged || e.Node is not { } node || node.Tag == PlaceholderTag) return;
        if (HitTest(e.Location).Location is not (TreeViewHitTestLocations.Label or TreeViewHitTestLocations.Image)) return;
        SelectedNode = node;
        Run(node);
    }

    protected override void OnBeforeSelect(TreeViewCancelEventArgs e)
    {
        base.OnBeforeSelect(e);
        if (e.Node?.Tag != PlaceholderTag) return;
        // 案内の行は選ばせない。キーで来たときは進む向きの次の行へ送る（止めるだけだと ↓ でその先へ行けなくなる）
        e.Cancel = true;
        if (e.Action != TreeViewAction.ByKeyboard || SelectedNode is not { } from) return;
        var next = e.Node.Bounds.Top > from.Bounds.Top ? e.Node.NextVisibleNode : e.Node.PrevVisibleNode;
        if (next is not null) BeginInvoke(() => SelectedNode = next);
    }

    protected override void OnAfterExpand(TreeViewEventArgs e)
    {
        base.OnAfterExpand(e);
        if (!_building && e.Node?.Tag is Bookmark) ExpandedGroupsChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnAfterCollapse(TreeViewEventArgs e)
    {
        base.OnAfterCollapse(e);
        if (!_building && e.Node?.Tag is Bookmark) ExpandedGroupsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- キー（Q21 / Q45 / Q56 / Q63） ----

    /// <summary>入力キー扱いにしないと、Tab はフォームのタブ移動に、Enter は既定のボタンに取られる。</summary>
    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is Keys.Tab or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyData)
        {
            case Keys.Tab or (Keys.Tab | Keys.Shift):
                FocusFileViewRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            case Keys.Enter:
                if (SelectedNode is { } node) Run(node);
                e.Handled = true;
                break;
            default:
                // 左パネルの 5 コマンドのキーだけが頭文字検索より優先する。それ以外（英数字・Delete・F2 など）は TreeView 標準に任せる
                CommandKeyRequested?.Invoke(this, e);
                break;
        }
        if (e.Handled) e.SuppressKeyPress = true;   // 続く WM_CHAR で頭文字検索・警告音が起きないように
        else base.OnKeyDown(e);
    }

    private const int WM_LBUTTONDBLCLK = 0x0203, WM_CONTEXTMENU = 0x007B;

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_LBUTTONDBLCLK:
                // 1 回目のクリックで実行済み。標準のダブルクリックの開閉まで通すと、グループが開いてすぐ閉じる
                return;
            case WM_CONTEXTMENU:
                ShowMenu(m.LParam);
                return;
        }
        base.WndProc(ref m);
    }

    /// <summary>右クリック・アプリケーションキー・Shift+F10。キーからなら選択中の行の下に出す。</summary>
    private void ShowMenu(IntPtr lParam)
    {
        TreeNode? node;
        Point screen;
        if (lParam == -1)
        {
            node = SelectedNode;
            screen = PointToScreen(node is null ? Point.Empty : new Point(node.Bounds.Left, node.Bounds.Bottom));
        }
        else
        {
            screen = new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
            node = GetNodeAt(PointToClient(screen));
        }
        switch (node?.Tag)
        {
            case Bookmark b: ContextMenuRequested?.Invoke(b, null, screen); break;
            case List<Bookmark> root: ContextMenuRequested?.Invoke(null, root, screen); break;
            case var tag when tag == PlaceholderTag: ContextMenuRequested?.Invoke(null, (List<Bookmark>)node!.Parent!.Tag!, screen); break;
            default: ContextMenuRequested?.Invoke(null, null, screen); break;
        }
    }

    // ---- ドラッグ＆ドロップ（バーと同じ規則。R-89 / R-93 / §9） ----

    protected override void OnItemDrag(ItemDragEventArgs e)
    {
        base.OnItemDrag(e);
        if (e.Button != MouseButtons.Left || e.Item is not TreeNode { Tag: Bookmark b }) return;
        _dragged = true;
        BookmarkDropZone.DragBookmark(this, b);
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        BookmarkDropZone.Guarded(e, () => { DropButton.Enter(e); DragOverCore(e); DropTargetHelper.Enter(this, e); }, Reset);
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        BookmarkDropZone.Guarded(e, () => { DropButton.Over(e); DragOverCore(e); DropTargetHelper.Over(e); }, Reset);
    }

    protected override void OnDragLeave(EventArgs e)
    {
        base.OnDragLeave(e);
        BookmarkDropZone.Guarded(null, () => { DropButton.Leave(); Reset(); DropTargetHelper.Leave(); }, Reset);
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        BookmarkDropZone.Guarded(e, () => DropButton.Drop(e, () => { DropTargetHelper.Drop(e); DropCore(e); }), Reset);
    }

    private void DragOverCore(DragEventArgs e)
    {
        var client = PointToClient(new Point(e.X, e.Y));
        ScrollNearEdge(client);
        var dragging = BookmarkDropZone.Dragging;
        var reorder = dragging is not null && e.Data?.GetDataPresent(BookmarkDropZone.Format) == true;
        var files = !reorder && e.Data?.GetDataPresent(DataFormats.FileDrop) == true;
        var virtualItems = !reorder && !files && DropData.HasVirtual(e.Data);
        var set = _items.Host.Bookmarks;
        var node = GetNodeAt(client);

        Drop? drop = null;
        TreeNode? onto = null;
        (TreeNode Node, int After)? insert = null;
        if (!reorder && !files && !virtualItems) { }
        else if (node is null)
        {
            drop = new Drop(set.Other, set.Other.Count, null);   // 最後の行より下の空いた所は、最後のルートの末尾
        }
        else if (node.Tag is List<Bookmark> root)
        {
            (drop, onto) = (new Drop(root, root.Count, null), node);
        }
        else if (node.Tag == PlaceholderTag)
        {
            (drop, onto) = (new Drop((List<Bookmark>)node.Parent!.Tag!, 0, null), node.Parent);
        }
        else if (node.Tag is Bookmark b && !ReferenceEquals(b, dragging))
        {
            var spot = BookmarkDrop.Hit([(node.Bounds.Top, node.Bounds.Bottom, true)], client.Y);
            if (spot.Onto)
            {
                onto = node;
                drop = BookmarkDrop.Onto(b.Kind, reorder) switch
                {
                    OntoAction.IntoGroup when b.Children is { } children => new Drop(children, children.Count, null),
                    // R-140 / R-147: 宛先は保存した式から作った実パス。使えない項目は宛先にしない（受け付けない）
                    OntoAction.Transfer => BookmarkPath.Resolve(b, Environment.GetEnvironmentVariable) is { } real ? new Drop(null, 0, real, b.DropMode) : null,
                    _ => null,
                };
            }
            else if (spot.Index == 1 && node.IsExpanded && b.Children is { Count: > 0 } children)
            {
                drop = new Drop(children, 0, null);   // 開いたグループの下半分は、見た目どおり中の先頭へ
                insert = (node.Nodes[0], 0);
            }
            else if (BookmarkRules.Locate(set, b) is var (list, index))
            {
                drop = new Drop(list, index + spot.Index, null);
                insert = (node, spot.Index);
            }
        }

        // R-146-1: 仮想項目は転送だけ。ブックマークへの追加・グループへの差し込みには使わない（パスが無い）
        if (virtualItems && drop?.Transfer is null) { drop = null; onto = null; insert = null; }

        string message;
        if (drop?.Transfer is { } folder)
        {
            // R-93 / §9: フォルダの中央はそのフォルダへの転送。判定はファイルリストへのドロップと同じ
            DropFeedback.Apply(e, folder, DropFeedback.FolderLabel(folder), drop.Mode);
            message = e.Effect switch
            {
                _ when string.IsNullOrEmpty(e.Message) => "",   // R-111-2: 右ボタンだけで落とせる所は、メニューで選ぶので説明を出さない
                DragDropEffects.Copy => $"{DropFeedback.FolderLabel(folder)} へコピー",
                DragDropEffects.Move => $"{DropFeedback.FolderLabel(folder)} へ移動",
                _ => "",
            };
        }
        else
        {
            e.Effect = drop is null ? DragDropEffects.None : BookmarkDropZone.Effect(reorder, e.AllowedEffect);
            var group = onto is null ? "" : $"「{onto.Text}」に";
            message = e.Effect == DragDropEffects.None ? "" : reorder ? (onto is null ? "並べ替え" : $"{group}移す") : $"{group}ブックマークに追加";
        }
        _drop = e.Effect == DragDropEffects.None ? null : drop;
        if (_drop is null) ClearMarks();
        else SetMarks(onto, onto is null ? insert : null);
        _items.Host.ShowStatus(message);

        if (!ReferenceEquals(onto, _holding))
        {
            _hold.Stop();
            _holding = onto is { IsExpanded: false, Nodes.Count: > 0 } ? onto : null;
            if (_holding is not null) _hold.Start();
        }
    }

    private void DropCore(DragEventArgs e)
    {
        var drop = _drop;
        Reset();
        if (drop is null) return;
        if (drop.Transfer is { } folder)
        {
            if (BookmarkDropZone.Dragging is null && e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            {
                var (ctrl, shift) = DropFeedback.Modifiers(e);   // 後に回すとキーは離されている
                _items.Host.TransferDropped(files, folder, e.AllowedEffect, ctrl, shift, drop.Mode);
            }
            else if (BookmarkDropZone.Dragging is null && DropData.CaptureVirtual(e.Data) is { } items)
            {
                _items.Host.TransferVirtual(items, folder, e.AllowedEffect);   // R-146-1
            }
            return;
        }
        var changed = BookmarkDropZone.Dragging is { } dragging
            ? BookmarkRules.Move(_items.Host.Bookmarks, dragging, drop.List!, drop.Index)   // グループを自分の中へは移せない
            : e.Data?.GetData(DataFormats.FileDrop) is string[] paths && BookmarkDropZone.InsertFiles(drop.List!, drop.Index, paths);
        if (changed) _items.Host.BookmarksChanged();
    }

    private void Reset()
    {
        _hold.Stop();
        _holding = null;
        _drop = null;
        ClearMarks();
        _items.Host.ShowStatus("");
    }

    /// <summary>
    /// 強調と挿入線を、前と違うときだけ付け替える。DragOver は止まっていても繰り返し来るので、
    /// 毎回消して付け直すと強調・線がちらつく（実機指摘）。
    /// </summary>
    private void SetMarks(TreeNode? highlight, (TreeNode Node, int After)? insert)
    {
        if (!IsHandleCreated) return;
        if (!ReferenceEquals(highlight, _highlight))
        {
            SendMessage(Handle, TVM_SELECTITEM, TVGN_DROPHILITE, highlight?.Handle ?? IntPtr.Zero);
            _highlight = highlight;
        }
        if (insert != _insert)
        {
            SendMessage(Handle, TVM_SETINSERTMARK, insert?.After ?? 0, insert?.Node.Handle ?? IntPtr.Zero);
            _insert = insert;
        }
    }

    private void ClearMarks() => SetMarks(null, null);

    /// <summary>ドラッグ中に上端・下端へ来たら 1 行ずつ送る（TreeView は OLE のドラッグ中に自分では送らない）。</summary>
    private void ScrollNearEdge(Point client)
    {
        var edge = ItemHeight;
        if (client.Y < edge) SendMessage(Handle, WM_VSCROLL, SB_LINEUP, IntPtr.Zero);
        else if (client.Y > ClientSize.Height - edge) SendMessage(Handle, WM_VSCROLL, SB_LINEDOWN, IntPtr.Zero);
    }

    private const int TVM_SELECTITEM = 0x110B, TVM_SETINSERTMARK = 0x111A, TVGN_DROPHILITE = 0x0008;
    private const int WM_VSCROLL = 0x0115, SB_LINEUP = 0, SB_LINEDOWN = 1;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, nint wParam, IntPtr lParam);
}
