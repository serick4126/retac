using System.Drawing;
using System.Windows.Forms;
using ReTAC.Domain.Navigation;

namespace ReTAC.App;

/// <summary>
/// 「アクセスフォルダの追加」（16.2 節）。タイトル欄 ＋ フォルダ欄の 2 項目。
/// 使えるキー操作を画面に印字し（R-47）、入力の誤りは中止せず入力欄に戻す（R-48）。
/// </summary>
public sealed class QuickAccessEntryDialog : DpiDialog
{
    private readonly TextBox _title = new();
    private readonly TextBox _path = new();
    private readonly string _currentFolder;
    private readonly string? _presetStored;   // 書き換えていない欄は、この保存した値を一字も変えずに返す

    /// <param name="preset">入力欄の初期値。null なら空とカレントフォルダ</param>
    /// <param name="isEdit">既存項目の変更なら true。見出しだけが変わる</param>
    /// <param name="presetIsRealPath">preset のパスが実パスなら true（「現在のフォルダを追加」）。false なら保存した値で、欄には印を外して出す。文字からは見分けない</param>
    public QuickAccessEntryDialog(QuickAccessEntry? preset, string currentFolder, bool isEdit = false, bool presetIsRealPath = false)
    {
        ImeBlock.OwnContext(this);   // R-143-1: 固まった変換をこのダイアログの中で終わらせる（理由は ImeBlock）
        _currentFolder = currentFolder;
        _presetStored = presetIsRealPath ? null : preset?.Path;
        Text = isEdit ? "アクセスフォルダの変更" : "アクセスフォルダの追加";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;   // ダイアログはタスクバーに出さない（既定は true）
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(440, 150);

        _path.Text = InitialPathText(preset, currentFolder, presetIsRealPath);
        // 卓駆と同じく、タイトルの初期値はフォルダ名。設定ダイアログの「追加」は preset を
        // 持たないので、埋めるのは呼び出し側ではなくここ（どの経路から来ても同じになる）
        _title.Text = preset?.Title is { Length: > 0 } title ? title : TitleFrom(_path.Text);

        var titleLabel = new Label { Text = "タイトル(&T):", AutoSize = true, Location = new Point(12, 18) };
        _title.SetBounds(110, 15, 310, 23);
        var pathLabel = new Label { Text = "フォルダ(&F):", AutoSize = true, Location = new Point(12, 50) };
        _path.SetBounds(110, 47, 310, 23);
        var hint = new Label
        {
            Text = "※ Shift + Enter : フォルダ参照",   // R-47 / N-07
            AutoSize = true,
            Location = new Point(110, 76),
        };

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Bounds = new Rectangle(110, 108, 90, 28) };
        var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(210, 108, 90, 28) };
        var browse = new Button { Text = "参照(&B)...", Bounds = new Rectangle(320, 108, 100, 28) };
        browse.Click += (_, _) => Browse();

        Controls.AddRange([titleLabel, _title, pathLabel, _path, hint, ok, cancel, browse]);
        AcceptButton = ok;
        CancelButton = cancel;

        // R-46: プリセットは全選択で渡す
        Shown += (_, _) => { _title.Focus(); _title.SelectAll(); };
        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            if (StoredPath().Error is not { } error) return;
            // R-48: 誤りは操作を中止せず入力欄に戻す
            MessageBox.Show(this, error, "ReTAC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            e.Cancel = true;
            _path.Focus();
            _path.SelectAll();
        };

        // C-1: AutoScaleMode の代入はその場で PerformAutoScale を走らせる。ClientSize と
        // Controls が揃ってからでないと、まだ 96 DPI のレイアウトを拡大できない
        AutoScaleDimensions = new SizeF(96F, 96F);   // B-16: 座標と大きさは 96 DPI（100%）で書いてある
        AutoScaleMode = AutoScaleMode.Dpi;   // R-66: DPI に追従させる
    }

    /// <summary>R-147: Path は設定ファイルの形（OK の確認を通った後で読む。欄の文字ではない）。</summary>
    public QuickAccessEntry Entry => new(InputText.TrimEdge(_title.Text), StoredPath().Stored ?? _presetStored ?? "");

    private (string? Stored, string? Error) StoredPath() =>
        QuickAccessPath.FromField(_presetStored, _path.Text, Environment.GetEnvironmentVariable, Directory.Exists);

    /// <summary>
    /// R-147: 欄の初期値。保存した値は印を外すだけ（式のまま）、実パス（今のフォルダを含む）は式に書く。
    /// 保存した値に書く形をもう一度かけると `%` が増えるので、取り違えない。
    /// </summary>
    internal static string InitialPathText(QuickAccessEntry? preset, string currentFolder, bool presetIsRealPath) =>
        preset is null ? PathField.Text(currentFolder)
        : presetIsRealPath ? PathField.Text(preset.Path)
        : PathExpression.Display(preset.Path);

    /// <summary>
    /// フォルダ名をタイトルの初期値にする。ドライブ直下は名前が無いのでパスをそのまま。
    /// 欄の文字は式なので、`%%` を戻すために環境変数は置き換えずに読む（R-147。BookmarkRules.DisplayName と同じ）。
    /// </summary>
    internal static string TitleFrom(string fieldText)
    {
        var path = PathExpression.Expand(fieldText, static _ => null);
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        return name.Length > 0 ? name : path;
    }

    private void Browse()
    {
        var start = PathField.BrowseStartFromField(_path.Text, _currentFolder, Environment.GetEnvironmentVariable);   // R-52-2
        if (FolderBrowser.Select(this, start, _currentFolder) is { } selected)
        {
            _path.Text = PathField.Text(selected);   // R-52-3 / R-147: 選んだ結果は式に書いて入力欄へ流し込む
            _path.SelectAll();
        }
    }

    /// <summary>
    /// AcceptButton を置くと Enter は ProcessDialogKey の段階で確定ボタンに食われ、
    /// 入力欄の KeyDown には届かない。Shift+Enter はここで先に受ける（N-07）。
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != (Keys.Enter | Keys.Shift)) return base.ProcessCmdKey(ref msg, keyData);
        Browse();
        return true;
    }
}
