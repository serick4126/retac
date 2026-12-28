using System.Windows.Forms;
using ReTAC.Domain.Commands;
using ReTAC.Domain.Keys;

namespace ReTAC.App;

/// <summary>R-96: 4 種類のうち常に 1 つだけを表示する左パネル。</summary>
public sealed class LeftPanel : UserControl
{
    private static readonly (LeftPanelViewKind Kind, string Label, CommandId Command)[] Views =
    [
        (LeftPanelViewKind.DriveTree, "ドライブツリー", CommandId.ShowDriveTree),
        (LeftPanelViewKind.DesktopTree, "デスクトップツリー", CommandId.ShowDesktopTree),
        (LeftPanelViewKind.Bookmarks, "ブックマーク", CommandId.ShowBookmarksView),
        (LeftPanelViewKind.Preview, "プレビュー", CommandId.ShowPreview),
    ];

    private readonly Button _selector = new SelectorButton { Dock = DockStyle.Top, TabStop = false, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly Dictionary<LeftPanelViewKind, ToolStripMenuItem> _items = [];

    public LeftPanelViewKind ViewKind { get; private set; } = LeftPanelViewKind.DriveTree;
    public Control CurrentView => _content.Controls[0];
    public event EventHandler<LeftPanelViewKind>? ViewRequested;

    public LeftPanel()
    {
        Dock = DockStyle.Fill;
        RebuildSelectorMenu();
        _selector.Click += (_, _) =>
        {
            var menu = _selector.ContextMenuStrip!;
            // 欄のどこを押しても開くので、選択肢も欄と同じ幅にして、どこでも選べるようにする
            menu.MinimumSize = new Size(_selector.Width, 0);
            menu.Show(_selector, new Point(0, _selector.Height));
            // 行は文字幅のままなので、開いた後の内側の幅に合わせる（余白を押しても選べるように）
            foreach (ToolStripItem item in menu.Items)
            {
                item.AutoSize = false;
                item.Width = menu.DisplayRectangle.Width;
            }
        };
        _selector.FontChanged += (_, _) => UpdateSelectorHeight();

        var empty = new Panel { Dock = DockStyle.Fill };
        _content.Controls.Add(empty);
        Controls.Add(_content);
        Controls.Add(_selector);
        UpdateSelector();
        UpdateSelectorHeight();
    }

    /// <summary>
    /// R-66-5: 選択欄のメニューを作り直す。開いたことのあるメニューは、文字も、開いたときに止めた行の大きさも、前の拡大率のまま持ち続ける。
    /// キーの表記は消えるので、続けて SetKeyMap を呼ぶ。
    /// </summary>
    internal void RebuildSelectorMenu()
    {
        var menu = new ContextMenuStrip();
        foreach (var (kind, label, _) in Views)
        {
            var item = new ToolStripMenuItem(label) { Tag = kind };
            item.Click += (_, _) => ViewRequested?.Invoke(this, kind);
            menu.Items.Add(item);
            _items[kind] = item;
        }
        var old = _selector.ContextMenuStrip;
        _selector.ContextMenuStrip = menu;
        old?.Dispose();
    }

    public static CommandId CommandOf(LeftPanelViewKind kind) => Views.Single(view => view.Kind == kind).Command;

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateSelectorHeight();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateSelectorHeight();   // R-66-5: 窓ができて DPI が決まったときは、変更の知らせが来ない
    }

    /// <summary>R-96 / R-66: 既定の 23px 固定では Meiryo 等の行の高いフォントや高 DPI で文字の上下が切れる。
    /// 高さはその時点のフォントの実測から決める。</summary>
    private void UpdateSelectorHeight() =>
        _selector.Height = TextRenderer.MeasureText("ドライブツリー ▼", _selector.Font).Height + LogicalToDeviceUnits(8);

    /// <summary>
    /// R-101: 左パネルのフォントを当てる。大きさは、当てる先の今の拡大率で決める（R-66-5）。
    /// 共有せず、前のものも自分では捨てない（ファイナライザーに任せる）。拡大率が変わると WinForms が別の実体に差し替え、
    /// 値が等しければ代入しても前の実体が残るので、どれが使用中かをこちらでは決められない。
    /// </summary>
    internal static void ApplyFont(Control target, Rendering.Theme theme) =>
        target.Font = Rendering.DpiFont.Create(theme.LeftPanelFontFamily, theme.LeftPanelFontSize, target.DeviceDpi);

    public void ShowView(LeftPanelViewKind kind, Control view)
    {
        // ビューの寿命は MainForm が所有し、切り替え後に再利用する。ここでは外すだけで破棄しない。
        _content.Controls.Clear();
        view.Dock = DockStyle.Fill;
        _content.Controls.Add(view);
        (view as DriveTreeView)?.MatchDpi();
        ViewKind = kind;
        UpdateSelector();
    }

    public void SetKeyMap(KeyMap keyMap)
    {
        var labels = MenuBar.KeyLabels(keyMap);
        foreach (var (kind, _, command) in Views)
            _items[kind].ShortcutKeyDisplayString = labels.GetValueOrDefault(new BuiltinTarget(command), "");
    }

    private void UpdateSelector() =>
        _selector.Text = Views.Single(view => view.Kind == ViewKind).Label;

    /// <summary>クリックでフォーカスを持つと、ツリーへ戻らないまま Enter で一覧が開き直す。
    /// 選択後のフォーカスはビュー側へ置くので、欄自体はフォーカスを受けない。</summary>
    private sealed class SelectorButton : Button
    {
        public SelectorButton() => SetStyle(ControlStyles.Selectable, false);

        /// <summary>▼ は欄全体が開くことを示すので、文字の直後ではなく右端に置く。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var bounds = ClientRectangle with { Width = ClientSize.Width - LogicalToDeviceUnits(8) };
            TextRenderer.DrawText(e.Graphics, "▼", Font, bounds, ForeColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
}
