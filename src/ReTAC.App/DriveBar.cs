using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ReTAC.Domain.Formatting;
using ReTAC.Shell;

namespace ReTAC.App;

/// <summary>
/// ファイルリスト上部のドライブバー（R-32）。フラットスタイル（14.1 節）。
/// 末尾にデスクトップボタンを置く（R-32-2）。ネットワークボタンはスコープ外。
/// R-66-4: 文字・アイコン・高さを DPI に追従させる。
/// </summary>
public sealed class DriveBar : Control
{
    /// <param name="Label">ボタンに描く文字。空ならアイコンだけ（B-15）</param>
    /// <param name="Tooltip">マウスポインターを合わせたときの説明（B-15 / P-02）。ドライブは名前と容量が取れるまでの仮の文（R-32-4）</param>
    /// <param name="ShowIcon">false なら文字だけを中央に描く（Q9 の縮めた表示）</param>
    private sealed record Button(string Label, string Path, Rectangle Bounds, char? DriveLetter, string Tooltip, bool ShowIcon = true);

    private const string DesktopLabel = "デスクトップ";

    /// <summary>
    /// ツールチップが出るまでの待ち。利用者の指定は「数秒置いたとき」。
    /// ToolTip の既定（約 0.5 秒）では通りすがりに出てしまう。実機で調整する
    /// </summary>
    private const int TooltipDelay = 1000;

    private List<Button> _buttons = [];
    /// <summary>ボタンのパス → アイコン。ドライブもデスクトップも同じ経路で取る。</summary>
    private Dictionary<string, Bitmap>? _icons;
    /// <summary>アイコンが取れなかったボタンのパス。文字なしにせず文字を出す（B-15。押せないボタンにしない）。</summary>
    private readonly HashSet<string> _iconMissing = new(StringComparer.OrdinalIgnoreCase);
    private bool _compact;
    private readonly ToolTip _tooltip = new() { InitialDelay = TooltipDelay };
    private int _hoverIndex = -1;
    /// <summary>R-32-4: ドライブ文字 → 最後に取れた説明（名前と容量）。</summary>
    private readonly Dictionary<char, string> _driveTooltips = [];
    /// <summary>R-32-4: 説明を取得中のドライブ文字。応答しないドライブの上を往復しても取得を積み上げない。</summary>
    private readonly HashSet<char> _loadingTooltips = [];
    private int _focusIndex = -1;
    private int _currentIndex = -1;
    private IReadOnlySet<char> _hiddenDrives = new HashSet<char>();
    private bool _showDesktop = true;

    public DriveBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = false;   // Tab によるフォーカス移動は持たない。L で入って Esc で戻る
        AllowDrop = true;  // R-65 ③: ドライブアイコンへのドロップでコピー・移動
        // R-143 / B-04: L で入った次の 1 打鍵（ドライブ文字）がジャンプになる。IME がオンだと文字が食われる
        ImeMode = ImeMode.Disable;
        Dock = DockStyle.Top;
        BackColor = SystemColors.Control;
        Rebuild();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ImeBlock.Detach(this);   // R-143 / B-04: ImeMode だけでは効かない（理由は ImeBlock）。ハンドル再生成のたびに掛け直す
        if (_builtDpi != DeviceDpi) Rebuild();   // R-66-5: 窓ができて DPI が決まったときは、変更の知らせが来ない
    }

    /// <summary>ドライブまたはデスクトップが選ばれた（14.1 節: シングルクリック）。</summary>
    public event EventHandler<string>? PathSelected;

    /// <summary>キーボードによる選択が Esc で中止された（R-18）。</summary>
    public event EventHandler? Cancelled;

    /// <summary>ドライブのボタンにファイルが落とされた（T8-3）。転送は呼び出し側が行う。</summary>
    public event EventHandler<(string Path, string[] Files, DragDropEffects Allowed, bool Ctrl, bool Shift)>? FilesDropped;

    /// <summary>R-146-1: 書庫の中など、パスを持たない項目が落とされた。受け取った側が Items を解放する。</summary>
    public event EventHandler<(string Destination, VirtualItems Items, DragDropEffects Allowed)>? VirtualDropped;

    /// <summary>
    /// ドライブのボタンが右クリックされた。エクスプローラーと同じく Windows 標準のメニューを出す。
    /// 実際に出すのは呼び出し側（リストの右クリックと同じ経路を通す）。移動はしない。
    /// </summary>
    public event EventHandler<(string Path, Point ScreenPoint)>? RightClicked;

    /// <summary>
    /// 「フォルダ ＞ ドライブの選択」サブメニュー用に、ボタンと同じ絞り込み・並びを公開する（R-104-1）。
    /// アイコンを持たないメニュー項目でも見分けが付くよう、デスクトップの文字はアイコンの有無に関わらず出す。
    /// </summary>
    public IReadOnlyList<(char? DriveLetter, string Label, string Path)> Entries() =>
        _buttons.Select(b => (b.DriveLetter, b.DriveLetter is null ? DesktopLabel : b.Label, b.Path)).ToList();

    /// <summary>16.7 節: 表示するドライブの設定。</summary>
    public void SetVisibility(IReadOnlySet<char> hiddenDrives, bool showDesktop)
    {
        _hiddenDrives = hiddenDrives;
        _showDesktop = showDesktop;
        Rebuild();
    }

    /// <summary>
    /// 今いるドライブを知らせる。そのボタンをへこませて示す（卓駆と同じ）。
    /// パスを読まなくても、どのドライブにいるかがアイコンで分かる。
    /// </summary>
    public void SetCurrentPath(string currentFolder)
    {
        var index = IndexOfDrive(currentFolder);
        if (index == _currentIndex) return;
        _currentIndex = index;
        Invalidate();
    }

    private int IndexOfDrive(string folder)
    {
        var letter = folder.Length > 0 ? char.ToUpperInvariant(folder[0]) : (char)0;
        return _buttons.FindIndex(b => b.DriveLetter == letter);
    }

    /// <summary>
    /// `L`（ドライブの選択・0x82F3）。卓駆のキーボード操作に合わせ、
    /// ドライブバーにフォーカスを移して ←→ で移動し Enter で確定させる。
    /// </summary>
    public bool EnterKeyboardSelection(string currentFolder)
    {
        var index = IndexOfDrive(currentFolder);
        _focusIndex = index >= 0 ? index : 0;
        Focus();
        Invalidate();
        return true;
    }

    private int Scaled(int logical) => logical * DeviceDpi / 96;
    private int IconSize => Scaled(16);

    /// <summary>ボタンを並べるのに要る幅。枠なしのモーダル（R-77）の大きさを決めるのに使う。</summary>
    public int PreferredWidth => _buttons.Count == 0 ? 0 : _buttons[^1].Bounds.Right + Scaled(2);

    /// <summary>
    /// ドライブのボタンにも文字を出したときの幅。<see cref="Compact"/> に関係なく同じ値。
    /// 縮めるかどうかはこの幅で決める（縮めた後の幅で決めると、縮める・戻すを繰り返す）。
    /// </summary>
    public int FullWidth { get; private set; }

    /// <summary>
    /// Q9: ドライブのボタンをアイコンなし（文字だけ）で描く。アイコンだけにすると、どのドライブか見分けが付かない
    /// （実機指摘）。デスクトップのボタンはアイコンで見分けられるので、そのまま残す。
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            Rebuild();
        }
    }

    /// <summary>
    /// 与えられた幅にボタンが入りきらないときの右端の「»」が押された。呼び出し側は、ドライブを選ぶモーダル（R-77）を出す。
    /// マウスで押すものなので、ここからキーボードの選択には入らない。
    /// </summary>
    /// <remarks>引数は「»」の左下のスクリーン座標（モーダルをその直下に出すため）。</remarks>
    public event EventHandler<Point>? OverflowClicked;

    /// <summary>入りきらないか（上部の行が、アドレスバーの最小幅を残すために幅を詰めたとき）。</summary>
    internal bool Clipped => _buttons.Count > 0 && Width < PreferredWidth;

    private Rectangle OverflowBounds
    {
        get
        {
            var width = Scaled(ToolStripExtras.OverflowWidth);
            return new Rectangle(Width - width, 0, width, Height);
        }
    }

    /// <summary>「»」に隠れず、押せるボタンか。</summary>
    private bool IsShown(Button button) => !Clipped || button.Bounds.Right <= OverflowBounds.Left;

    /// <summary>
    /// キーボードで選べる最後のボタン。「»」に隠れたボタンへフォーカスを移すと、フォーカスの表示が消える
    /// （入りきらないときの `L` は呼び出し側がモーダルへ送るが、選択中に窓を縮めることがある）。
    /// </summary>
    private int LastShown => Math.Max(0, _buttons.FindLastIndex(b => IsShown(b)));

    /// <summary>ボタンの並びが変わった。幅だけ変わって高さが変わらないと、親は SizeChanged では気付けない。</summary>
    public event EventHandler? LayoutNeeded;

    /// <summary>R-32-3: 最後に並べたときのドライブ文字。増減の判定にだけ使う。</summary>
    private string _driveLetters = "";

    private static string CurrentDriveLetters() => string.Concat(DriveInfo.GetDrives().Select(d => d.Name[0]));

    /// <summary>
    /// R-32-3: ReTAC の外でドライブが増減したら並べ直す。通知の種類を問わず呼んでよいように、
    /// ドライブ文字が変わっていなければ何もしない（ウィンドウが前面に来るたびに呼ばれる）。
    /// </summary>
    public void RefreshDrives()
    {
        if (CurrentDriveLetters() != _driveLetters) Rebuild();
    }

    /// <summary>ボタンを並べたときの DPI。</summary>
    private int _builtDpi;

    private void Rebuild()
    {
        using var measure = CreateGraphics();   // 窓を作り、DPI がここで決まることがある。寸法を読むより先に作る
        _builtDpi = DeviceDpi;
        _driveLetters = CurrentDriveLetters();
        var iconSize = IconSize;
        var padding = Scaled(6);
        var gap = Scaled(2);

        var textHeight = TextRenderer.MeasureText(measure, "Mg", Font).Height;
        var buttonHeight = Math.Max(iconSize, textHeight) + padding;
        Height = buttonHeight + gap * 2;

        var buttons = new List<Button>();
        var x = gap;
        var fullRight = 0;

        // DriveInfo.GetDrives 自体は接続を確認しないので UI スレッドから呼んでよい。
        // IsReady や容量の取得は応答しないドライブで待たされるため、ここでは触らない（N-05）
        foreach (var drive in DriveInfo.GetDrives())
        {
            var letter = drive.Name[0];
            if (_hiddenDrives.Contains(char.ToUpperInvariant(letter))) continue;
            var fullWidth = iconSize + gap + TextRenderer.MeasureText(measure, letter + ":", Font).Width + padding;
            fullRight += fullWidth + gap;
            var width = _compact ? TextRenderer.MeasureText(measure, letter + ":", Font).Width + padding : fullWidth;
            // R-32-4: 名前と容量はマウスが乗ったときに裏で取る。ここで取ると応答しないドライブで待たされる（N-05）
            buttons.Add(new Button(letter + ":", drive.Name, new Rectangle(x, gap, width, buttonHeight), letter,
                $"{char.ToUpperInvariant(letter)}:", ShowIcon: !_compact));
            x += width + gap;
        }

        // R-32-2: 末尾にデスクトップボタン。使用頻度が高い
        if (_showDesktop)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            // B-15: アイコンだけで示す。取れなかったときだけ従来の文字に戻す（押せないボタンにしない）
            var missing = _iconMissing.Contains(desktop);
            var label = missing ? DesktopLabel : "";
            var desktopWidth = missing
                ? iconSize + gap + TextRenderer.MeasureText(measure, DesktopLabel, Font).Width + padding
                : iconSize + padding;
            buttons.Add(new Button(label, desktop, new Rectangle(x + gap * 2, gap, desktopWidth, buttonHeight), null,
                "デスクトップフォルダへ移動"));
            fullRight += gap * 2 + desktopWidth + gap;
        }
        // PreferredWidth と同じ数え方（最後のボタンの右端 ＋ 2）。先頭の gap の分は末尾に足した gap で数えている
        FullWidth = buttons.Count == 0 ? 0 : fullRight + Scaled(2);

        _buttons = buttons;
        _currentIndex = -1;   // 添字が変わるので付け直しを待つ
        LoadIconsInBackground();
        Invalidate();
        LayoutNeeded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>応答しないドライブでも UI を固まらせないため、アイコンは背景で取る（N-05）。</summary>
    private void LoadIconsInBackground()
    {
        var size = IconSize;
        // M-4: デスクトップを先に読む。応答しないネットワークドライブがあっても
        // デスクトップボタンが空欄のまま待たされない
        var paths = _buttons.OrderBy(b => b.DriveLetter is null ? 0 : 1).Select(b => b.Path).ToList();

        Task.Run(() =>
        {
            using var icons = new ShellIcons(size);
            var loaded = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
                if (icons.ForPath(path) is { } bitmap) loaded[path] = new Bitmap(bitmap);
            return loaded;
        }).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully) return;
            // 窓ができる前に読み終えても BeginInvoke は例外になる。捨てられたタスクの例外として記録に載せない（R-126）
            if (IsDisposed || !IsHandleCreated) { DisposeAll(task.Result); return; }
            // 参照の差し替えは UI スレッドで行う（描画中の辞書を書き換えない）
            BeginInvoke(() =>
            {
                var previous = _icons;
                _icons = task.Result;
                // R-11: 古い Bitmap は GDI ハンドルごと残る。DPI・フォント・表示ドライブを
                // 変えるたびに読み直すので、捨てないと積み上がる
                DisposeAll(previous);

                // B-15: 文字の無いボタンのアイコンが取れなければ、文字の幅で組み直す。
                // 組み直しでもう一度読むが、そのボタンには文字が付くので繰り返さない
                var missing = _buttons.Where(b => b.Label.Length == 0 && !_icons.ContainsKey(b.Path)).Select(b => b.Path).ToList();
                if (missing.Count > 0)
                {
                    _iconMissing.UnionWith(missing);
                    Rebuild();
                    return;
                }
                Invalidate();
            });
        });
    }

    private static void DisposeAll(Dictionary<string, Bitmap>? icons)
    {
        if (icons is null) return;
        foreach (var icon in icons.Values) icon.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAll(_icons);
            _tooltip.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        var gap = Scaled(2);

        for (var i = 0; i < _buttons.Count; i++)
        {
            var button = _buttons[i];
            if (!IsShown(button)) continue;   // 「»」に隠れる
            if (i == _focusIndex && Focused)
            {
                // フォーカスのあるドライブは卓駆と同じように凸型の枠で示す。DrawButton はダークでも地を白く
                // 塗って文字が消えるので、地は塗らず枠だけ描く（R-108-4）
                ControlPaint.DrawBorder3D(e.Graphics, button.Bounds, Border3DStyle.Raised);
            }
            else if (i == _currentIndex)
            {
                // 今いるドライブは凹ませる。卓駆はこれで現在地を示している
                ControlPaint.DrawBorder3D(e.Graphics, button.Bounds, Border3DStyle.Sunken);
            }
            else if (i == _hoverIndex)
            {
                // 14.1 節「バーのボタンをフラットスタイルにする」= 常時は枠なし、ホバーで浮かせる
                using var brush = new SolidBrush(SystemColors.ControlLight);
                e.Graphics.FillRectangle(brush, button.Bounds);
                e.Graphics.DrawRectangle(SystemPens.ControlDark, button.Bounds);
            }

            var iconSize = IconSize;
            // 文字の無いボタン（デスクトップ）はアイコンを中央に置く
            var iconX = button.Label.Length == 0
                ? button.Bounds.X + (button.Bounds.Width - iconSize) / 2
                : button.Bounds.X + gap;
            var iconRect = new Rectangle(iconX, button.Bounds.Y + (button.Bounds.Height - iconSize) / 2, iconSize, iconSize);

            if (!button.ShowIcon)
            {
                TextRenderer.DrawText(e.Graphics, button.Label, Font, button.Bounds, ForeColor,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
                continue;
            }
            if (_icons?.TryGetValue(button.Path, out var icon) == true) e.Graphics.DrawImage(icon, iconRect);

            if (button.Label.Length == 0) continue;
            var textRect = new Rectangle(
                iconRect.Right + gap, button.Bounds.Y,
                button.Bounds.Right - iconRect.Right - gap, button.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, button.Label, Font, textRect, ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }

        if (Clipped)
        {
            // 入りきらないボタンは「»」から選ばせる（ToolStrip の「»」と同じ役割）
            using var big = new Font(Font.FontFamily, Font.Size * 1.4f);   // ToolStrip の「»」（ToolStripExtras）と同じ大きさ
            TextRenderer.DrawText(e.Graphics, "»", big, OverflowBounds, ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
        }
    }

    // R-78: DragEnter でも同じ設定をしないと、入った直後の説明とカーソルが出ない
    // R-111-2: 4 つの受け口はすべて DropButton.Guard を通す（FileListView と同じ理由。INV-RIGHT-DROP-SAME-ROUTE）。
    // 素通しで例外が漏れると OLE が以後 DragLeave を呼ばなくなり、右ボタンの印が次のドロップへ残る
    protected override void OnDragEnter(DragEventArgs e) =>
        DropButton.Guard(e, () => { base.OnDragEnter(e); DropButton.Enter(e); SetDropEffect(e); }, ResetHover);

    protected override void OnDragOver(DragEventArgs e) =>
        DropButton.Guard(e, () => { base.OnDragOver(e); DropButton.Over(e); SetDropEffect(e); }, ResetHover);

    private void SetDropEffect(DragEventArgs e)
    {
        var point = PointToClient(new Point(e.X, e.Y));
        var index = _buttons.FindIndex(b => b.Bounds.Contains(point) && IsShown(b));

        // 落とせるボタンの上にいることを、ホバーと同じ見た目で示す
        if (index != _hoverIndex) { _hoverIndex = index; Invalidate(); }

        if (index < 0) { DropFeedback.Apply(e, null, ""); return; }
        var button = _buttons[index];
        DropFeedback.Apply(e, button.Path,
            button.DriveLetter is { } letter ? $"{char.ToUpperInvariant(letter)}:" : DesktopLabel);
    }

    protected override void OnDragLeave(EventArgs e) =>
        DropButton.Guard(null, () => { base.OnDragLeave(e); DropButton.Leave(); ResetHover(); }, ResetHover);

    protected override void OnDragDrop(DragEventArgs e) => DropButton.Guard(e, () =>
    {
        base.OnDragDrop(e);
        DropButton.Drop(e, () =>
        {
            ResetHover();

            // 表示中に None だった所（「»」の下に隠れたボタン）へ落ちても、別の宛先を拾わない
            var point = PointToClient(new Point(e.X, e.Y));
            if (e.Effect == DragDropEffects.None
                || _buttons.FirstOrDefault(b => b.Bounds.Contains(point) && IsShown(b)) is not { } button) return;
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
            {
                // R-146-1: 書庫の中など、パスを持たない項目
                if (VirtualDropped is { } handler && DropData.CaptureVirtual(e.Data) is { } items) handler(this, (button.Path, items, e.AllowedEffect));
                return;
            }
            var (ctrl, shift) = DropFeedback.Modifiers(e);
            FilesDropped?.Invoke(this, (button.Path, files, e.AllowedEffect, ctrl, shift));
        });
    }, ResetHover);

    /// <summary>ドラッグ中のホバー表示を元に戻す。DropButton.Guard の後始末としても使う。</summary>
    private void ResetHover()
    {
        _hoverIndex = -1;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) switch
    {
        Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.Enter or Keys.Escape => true,
        _ => base.IsInputKey(keyData),
    };

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_buttons.Count == 0) return;

        switch (e.KeyCode)
        {
            case Keys.Left: _focusIndex = Math.Max(0, Math.Min(_focusIndex, LastShown + 1) - 1); break;
            case Keys.Right: _focusIndex = Math.Min(LastShown, _focusIndex + 1); break;
            case Keys.Home: _focusIndex = 0; break;
            case Keys.End: _focusIndex = LastShown; break;

            // フォーカスがある時は 1〜9 でも対応するドライブへ変更できる
            case >= Keys.D1 and <= Keys.D9:
            case >= Keys.NumPad1 and <= Keys.NumPad9:
                var number = e.KeyCode >= Keys.NumPad1 ? e.KeyCode - Keys.NumPad0 : e.KeyCode - Keys.D0;
                var letter = (char)('A' + number - 1);
                if (_buttons.FirstOrDefault(b => b.DriveLetter == letter) is { } target)
                    PathSelected?.Invoke(this, target.Path);
                e.Handled = true;
                return;

            // 卓駆と同じく、ドライブ名の文字でそのドライブへ移る（L のあと C で C:）。
            // 無いドライブの文字なら、エラーは出さずにフォーカスだけ返す
            case >= Keys.A and <= Keys.Z:
                if (_buttons.FirstOrDefault(b => b.DriveLetter is { } d && char.ToUpperInvariant(d) == (char)e.KeyCode) is { } picked)
                    PathSelected?.Invoke(this, picked.Path);
                else
                    Cancelled?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;

            case Keys.Enter:
                PathSelected?.Invoke(this, _buttons[Math.Clamp(_focusIndex, 0, LastShown)].Path);
                e.Handled = true;
                return;

            case Keys.Escape:
                Cancelled?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;

            default:
                return;
        }

        e.Handled = true;
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        _focusIndex = -1;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var index = _buttons.FindIndex(b => b.Bounds.Contains(e.Location) && IsShown(b));
        if (index == _hoverIndex) return;
        _hoverIndex = index;
        // B-15 / P-02: DriveBar は 1 つのコントロールにボタンを描いているので、乗っているボタンで文言を差し替える
        var button = index >= 0 ? _buttons[index] : null;
        _tooltip.SetToolTip(this, button is null ? ""
            : button.DriveLetter is { } letter && _driveTooltips.TryGetValue(letter, out var known) ? known : button.Tooltip);
        if (button?.DriveLetter is { } drive) LoadDriveTooltip(drive, button.Path);
        Invalidate();
    }

    /// <summary>
    /// R-32-4: ドライブの名前と容量を裏で取り、まだそのドライブの上にいれば説明を差し替える。
    /// 乗るたびに取り直すのは、転送で減った空きをすぐ見せるため。
    /// </summary>
    private void LoadDriveTooltip(char letter, string root)
    {
        if (!_loadingTooltips.Add(letter)) return;
        Task.Run(() =>
        {
            var name = ShellIcons.DisplayName(root) ?? $"{char.ToUpperInvariant(letter)}:";
            try
            {
                var drive = new DriveInfo(root);
                return drive.IsReady ? Display.DriveTooltip(name, drive.TotalSize, drive.AvailableFreeSpace) : name;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return name;
            }
        }).ContinueWith(task =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    _loadingTooltips.Remove(letter);
                    if (!task.IsCompletedSuccessfully) return;
                    _driveTooltips[letter] = task.Result;
                    if (_buttons.ElementAtOrDefault(_hoverIndex)?.DriveLetter == letter) _tooltip.SetToolTip(this, task.Result);
                });
            }
            catch (InvalidOperationException) { }   // 確かめた直後に閉じた。捨てられたタスクの例外として記録に載せない（R-126）
        });
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverIndex = -1;
        _tooltip.SetToolTip(this, "");
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (Clipped && OverflowBounds.Contains(e.Location))
        {
            if (e.Button == MouseButtons.Left) OverflowClicked?.Invoke(this, PointToScreen(new Point(OverflowBounds.Left, OverflowBounds.Bottom)));
            return;
        }
        var button = _buttons.FirstOrDefault(b => b.Bounds.Contains(e.Location) && IsShown(b));
        if (button is null) return;

        if (e.Button == MouseButtons.Right) RightClicked?.Invoke(this, (button.Path, PointToScreen(e.Location)));
        else if (e.Button == MouseButtons.Left) PathSelected?.Invoke(this, button.Path);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Rebuild();   // R-66: 再起動なしで追従する
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Rebuild();
    }
}
