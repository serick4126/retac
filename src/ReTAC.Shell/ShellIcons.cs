using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;

namespace ReTAC.Shell;

/// <summary>
/// R-66-2: 表示する寸法に対応した解像度のアイコンをシェルから取得する。小さなアイコンを引き伸ばさない。
/// 取得結果は拡張子（＝アイコンを共有できる単位）でキャッシュする。
/// </summary>
public sealed class ShellIcons : IDisposable
{
    /// <summary>実行ファイル自身がアイコンを持つため、拡張子ではなくパスでキャッシュする種別。</summary>
    private static readonly HashSet<string> SelfIconed =
        new(StringComparer.OrdinalIgnoreCase) { ".exe", ".ico", ".lnk", ".cur", ".ani", ".scr", ".dll" };

    private readonly Dictionary<string, Bitmap> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _size;

    /// <param name="size">描画する 1 辺のピクセル数。DPI から算出した値を渡す。</param>
    public ShellIcons(int size) => _size = size;

    public int Size => _size;

    /// <summary>
    /// 汎用のフォルダアイコン（黄色いフォルダ）。
    /// ドライブルート（<c>C:\</c>）を渡すとシェルがドライブとして解決してディスクのアイコンを返すため、
    /// ドライブルートではないパスを渡す。SHGFI_USEFILEATTRIBUTES 付きなので実在しなくてよい。
    /// </summary>
    public Bitmap? ForFolder() => Get("__folder__", @"C:\__retac_folder__", FILE_ATTRIBUTE_DIRECTORY, useFileAttributes: true);

    /// <summary>
    /// ドライブバー用。実パスをシェルに渡し、そのパス固有のアイコンを得る
    /// （ドライブルートならディスク、デスクトップフォルダならデスクトップの絵。B-15）。
    /// 応答しないドライブで待たされることがあるので、UI スレッドから呼ばないこと（N-05）。
    /// </summary>
    /// <remarks>
    /// 名前だけ（<c>notepad.exe</c>）は、外部ツールの起動と同じく PATH と App Paths から探す（<see cref="ExecutableResolver"/>）。
    /// そのまま渡すとシェルは作業フォルダからの相対パスとして探し、アイコンが取れない。探すのでディスクに触れる。
    /// 呼び出し側はどれも裏のスレッドで呼んでいる（N-05）
    /// </remarks>
    public Bitmap? ForPath(string path)
    {
        var target = path.Contains('\\') || path.Contains('/') ? path : ExecutableResolver.Resolve(path) ?? path;
        return Get("path:" + path, target, 0, useFileAttributes: false);
    }

    /// <summary>
    /// R-32-4: エクスプローラーが出す名前（<c>ローカル ディスク (C:)</c>）。取れなければ null。
    /// ドライブに触れるので、UI スレッドから呼ばないこと（N-05）。
    /// </summary>
    public static string? DisplayName(string path) =>
        SHGetFileInfo(path, 0, out var info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_DISPLAYNAME) != IntPtr.Zero
        && !string.IsNullOrEmpty(info.szDisplayName) ? info.szDisplayName : null;

    /// <summary>
    /// N-05: 指定すると、パスで決まるアイコン（実行ファイル・ショートカットなど）をこの文脈の外の背景のスレッドで取る。
    /// 届くまでは拡張子の共通のアイコンを返し、届いたらこの文脈で <see cref="PathIconArrived"/> を知らせる。
    /// 描画（UI スレッド）から使うときに渡す。null なら従来どおりその場で取る（背景のスレッドから使う呼び出し側）。
    /// </summary>
    public SynchronizationContext? PathIconsOn { get; init; }

    /// <summary>背景で取ったアイコンがキャッシュに入った（<see cref="PathIconsOn"/> の文脈で呼ばれる）。</summary>
    public event Action? PathIconArrived;

    private readonly HashSet<string> _loading = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public Bitmap? ForFile(string fullPath)
    {
        var extension = Path.GetExtension(fullPath);
        // SHGFI_USEFILEATTRIBUTES を使うため、拡張子キーのときは実ファイルに触れない
        // （応答しないネットワークドライブで固まらせないため。N-05）
        if (!SelfIconed.Contains(extension)) return Get(extension, "x" + extension, FILE_ATTRIBUTE_NORMAL, useFileAttributes: true);
        if (PathIconsOn is not { } ui || _cache.ContainsKey(fullPath))
            return Get(fullPath, fullPath, FILE_ATTRIBUTE_NORMAL, useFileAttributes: true);

        // N-05: パスで決まるアイコンはファイルの中身を読む。描画の途中で読むと、ネットワークやクラウドのフォルダでは
        // 1 件ごとに待たされ、その間画面全体が止まっていた（クラウドでは手元に無いファイルの取り寄せも起こしうる）
        if (_loading.Add(fullPath)) PathIconLoader.Enqueue(this, fullPath, ui);
        return Get(extension, "x" + extension, FILE_ATTRIBUTE_NORMAL, useFileAttributes: true);
    }

    /// <summary>背景で取ったアイコンを受け取る（PathIconsOn の文脈）。閉じた後なら捨てる。</summary>
    private void Accept(string fullPath, Bitmap? bitmap)
    {
        _loading.Remove(fullPath);
        if (_disposed) { bitmap?.Dispose(); return; }
        if (_cache.Count >= PathKeyLimit) DropPathKeyed();   // Get と同じく、入れる前に捨てる
        _cache[fullPath] = bitmap!;
        PathIconArrived?.Invoke();
    }

    /// <summary>
    /// N-05: パスで決まるアイコンを取る 1 本の STA のスレッド（プロセスで共有）。
    /// shortcut: 応答しないパスが 1 件あると後ろの要求も待つ。その間は拡張子のアイコンのまま描けるので、画面は止まらない
    /// </summary>
    private static class PathIconLoader
    {
        private static readonly System.Collections.Concurrent.BlockingCollection<(ShellIcons Owner, string Path, SynchronizationContext Ui)> Queue = new();
        private static readonly Lazy<Thread> Worker = new(() =>
        {
            var thread = new Thread(Work) { IsBackground = true, Name = "ShellIcons" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return thread;
        });

        public static void Enqueue(ShellIcons owner, string path, SynchronizationContext ui)
        {
            _ = Worker.Value;
            Queue.Add((owner, path, ui));
        }

        private static void Work()
        {
            foreach (var (owner, path, ui) in Queue.GetConsumingEnumerable())
            {
                Bitmap? bitmap = null;
                try { bitmap = owner.Load(path, FILE_ATTRIBUTE_NORMAL, useFileAttributes: true); }
                catch (Exception) { }   // 1 件の失敗でスレッドを落とさない。拡張子のアイコンのままになるだけ
                try { ui.Post(_ => owner.Accept(path, bitmap), null); }
                catch (Exception) { bitmap?.Dispose(); }   // 窓が閉じた後は届け先が無い
            }
        }
    }

    /// <summary>
    /// パス単位で覚えるものの上限（R-12）。実行ファイルだらけのフォルダを渡り歩くと際限なく増える。
    /// ponytail: 超えたらパス単位のものを丸ごと捨てる。LRU にする価値が出るのは
    /// 上限を超える枚数を何度も往復して使う場合だけ
    /// </summary>
    private const int PathKeyLimit = 512;

    private Bitmap? Get(string cacheKey, string pathForShell, uint attributes, bool useFileAttributes)
    {
        if (_cache.TryGetValue(cacheKey, out var cached)) return cached;

        // 上限を超えるなら、今回の分を「入れる前に」捨てる。入れた後に捨てると、
        // パスでキャッシュする種別（.dll / .exe など）では今追加したキーも
        // DropPathKeyed の対象になり、これから返す Bitmap ごと Dispose してしまう。
        // 呼び出し側が描くと GDI+ が "Parameter is not valid." を投げる（System32 で実機再現）
        if (_cache.Count >= PathKeyLimit) DropPathKeyed();

        var bitmap = Load(pathForShell, attributes, useFileAttributes);
        _cache[cacheKey] = bitmap!;
        return bitmap;
    }

    /// <summary>拡張子で共有できるものは残し、パスで覚えたものだけ捨てる。</summary>
    private void DropPathKeyed()
    {
        foreach (var key in _cache.Keys.Where(key => key.Contains(Path.DirectorySeparatorChar)).ToList())
        {
            _cache[key]?.Dispose();
            _cache.Remove(key);
        }
    }

    private Bitmap? Load(string path, uint attributes, bool useFileAttributes)
    {
        // R-66-2: 表示寸法に対応した解像度を選ぶ。16px 表示に 32px を縮小するとにじむため、
        // 16px までは SMALLICON（等倍）、32px までは LARGEICON（32px）から縮小する。
        // R-66-2 / R-117: 33px 以上はシステムのイメージリスト（48px・256px）から縮める。
        // SHIL_JUMBO は小さな絵しか持たない種類でも 256px の枠の中央に小さく描いたものを返すことがある（OS の仕様）。
        if (_size > 32) return LoadLarge(path, attributes, useFileAttributes);
        var flags = SHGFI_ICON
                  | (useFileAttributes ? SHGFI_USEFILEATTRIBUTES : 0)
                  | (_size <= 16 ? SHGFI_SMALLICON : SHGFI_LARGEICON);
        if (SHGetFileInfo(path, attributes, out var info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) == IntPtr.Zero)
            return null;
        if (info.hIcon == IntPtr.Zero) return null;

        try
        {
            return Scale(info.hIcon);
        }
        finally
        {
            DestroyIcon(info.hIcon);
        }
    }

    private Bitmap? LoadLarge(string path, uint attributes, bool useFileAttributes)
    {
        var flags = ShellImageInterop.SHGFI_SYSICONINDEX | (useFileAttributes ? SHGFI_USEFILEATTRIBUTES : 0);
        if (SHGetFileInfo(path, attributes, out var info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) == IntPtr.Zero)
            return null;
        return ShellImageInterop.WithImageList(_size <= 48 ? ShellImageInterop.SHIL_EXTRALARGE : ShellImageInterop.SHIL_JUMBO, images =>
        {
            if (images.GetIcon(info.iIcon, ShellImageInterop.ILD_TRANSPARENT, out var hicon) != 0 || hicon == IntPtr.Zero) return null;
            try { return Scale(hicon); }
            finally { DestroyIcon(hicon); }
        }, (Bitmap?)null);
    }

    private Bitmap Scale(IntPtr hicon)
    {
        using var icon = Icon.FromHandle(hicon);
        using var source = icon.ToBitmap();
        // 等倍ならリサンプルせずにそのまま返す（にじみを出さない）
        if (source.Width == _size && source.Height == _size) return new Bitmap(source);

        var bitmap = new Bitmap(_size, _size);
        using var g = Graphics.FromImage(bitmap);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(source, 0, 0, _size, _size);
        return bitmap;
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var bitmap in _cache.Values) bitmap?.Dispose();
        _cache.Clear();
    }

    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint SHGFI_DISPLAYNAME = 0x000000200;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    // ByValTStr を含む構造体は LibraryImport のソース生成が扱えないため DllImport を使う
    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
