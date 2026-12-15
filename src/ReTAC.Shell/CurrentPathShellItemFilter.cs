using System.Runtime.InteropServices;
using static ReTAC.Shell.NameSpaceTreeInterop;

namespace ReTAC.Shell;

/// <summary>R-97: 非表示項目を除きつつ、現在位置へ至る枝だけは列挙できるようにする。</summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class CurrentPathShellItemFilter(
    string currentPath, ShellTreeVisibility visibility, bool allowVirtualItems = false) : IShellItemFilter
{
    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const uint SfgaoSystem = 0x00001000;
    private const uint SfgaoHidden = 0x00080000;
    private const uint SfgaoStream = 0x00400000;
    private const uint SfgaoFolder = 0x20000000;
    private string _currentPath = currentPath;

    internal ShellTreeVisibility Visibility => visibility;

    internal string UpdateCurrentPath(string path)
    {
        var previous = _currentPath;
        _currentPath = path;
        return previous;
    }

    /// <summary>
    /// R-97: ドライブのルートの隠し・システム属性は Windows が付けたもので、利用者が隠したフォルダではない。
    /// 除くとデスクトップツリーの PC の下からそのドライブが消え、今のフォルダが別のドライブにある間に列挙された後は、
    /// そのドライブへ移っても辿れない（例外の枝の判定はドライブの下の段から見るので、作り直しも起きない）。
    /// </summary>
    private static bool IsDriveRoot(string path) =>
        !string.IsNullOrEmpty(path) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path) ?? ""),
            Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase);

    internal bool RequiresException(string path)
    {
        if (IsDriveRoot(path)) return false;
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.Directory) == 0
                || (!visibility.ShowHidden && (attributes & FileAttributes.Hidden) != 0)
                || (!visibility.ShowSystem && (attributes & FileAttributes.System) != 0);
        }
        catch (Exception)
        {
            return true;
        }
    }

    internal bool IncludesPath(string path) =>
        NameSpaceTreePolicy.IsCurrentPathOrAncestor(path, _currentPath) || !RequiresException(path);

    internal bool IncludesBranch(string path) =>
        ShellItemPath.ParentPathsFromRoot(path).Append(path).All(IncludesPath);

    public int IncludeItem(IntPtr item)
    {
        try
        {
            var path = ShellItemPath.FileSystemPathOf(item);
            // R-97: デスクトップツリーは「PC」「ネットワーク」等、実パスを持たない仮想項目も辿れる必要がある。
            if (path is null) return allowVirtualItems ? S_OK : S_FALSE;
            var (isFolder, hidden, system) = EnumeratedAttributes(item);
            if (!isFolder) return S_FALSE;
            if (NameSpaceTreePolicy.IsCurrentPathOrAncestor(path, _currentPath) || IsDriveRoot(path)) return S_OK;
            if (!visibility.ShowHidden && hidden) return S_FALSE;
            if (!visibility.ShowSystem && system) return S_FALSE;
            return S_OK;
        }
        catch (Exception)
        {
            // Shell の属性取得失敗でツリー全体の列挙まで止めない。
            return S_FALSE;
        }
    }

    /// <summary>
    /// N-05: 列挙のときシェル項目が受け取った属性。File.GetAttributes はファイルへ問い合わせ直すので、
    /// ネットワークやクラウドのフォルダでは項目ごとに待たされ、その間ツリーと画面全体が止まっていた。
    /// 識別子に入っている検索結果（WIN32_FIND_DATA）を読む。シェルの SFGAO はシステム属性だけのフォルダを区別しないので、
    /// 検索結果を持たない項目（ドライブ・共有のルート）にだけ使う。
    /// </summary>
    private static (bool IsFolder, bool Hidden, bool System) EnumeratedAttributes(IntPtr item)
    {
        if (FindDataAttributes(item) is { } attributes)
            return ((attributes & FileAttributes.Directory) != 0,
                    (attributes & FileAttributes.Hidden) != 0, (attributes & FileAttributes.System) != 0);

        var shellItem = (IShellItem)Marshal.GetObjectForIUnknown(item);
        try
        {
            Marshal.ThrowExceptionForHR(shellItem.GetAttributes(SfgaoFolder | SfgaoStream | SfgaoHidden | SfgaoSystem, out var sfgao));
            // フォルダとして辿れても中身がファイル（zip など）のものは出さない
            return ((sfgao & SfgaoFolder) != 0 && (sfgao & SfgaoStream) == 0, (sfgao & SfgaoHidden) != 0, (sfgao & SfgaoSystem) != 0);
        }
        finally { Marshal.ReleaseComObject(shellItem); }
    }

    private static FileAttributes? FindDataAttributes(IntPtr item)
    {
        if (SHGetIDListFromObject(item, out var pidl) < 0 || pidl == IntPtr.Zero) return null;
        try
        {
            var iid = ShellFolderIid;
            if (SHBindToParent(pidl, ref iid, out var folder, out var child) < 0 || folder == IntPtr.Zero) return null;
            var data = Marshal.AllocCoTaskMem(FindDataSize);
            try
            {
                return SHGetDataFromIDListW(folder, child, SHGDFIL_FINDDATA, data, FindDataSize) < 0
                    ? null
                    : (FileAttributes)Marshal.ReadInt32(data);   // dwFileAttributes は先頭
            }
            finally { Marshal.FreeCoTaskMem(data); Marshal.Release(folder); }   // child は pidl の中を指すので解放しない
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    private static readonly Guid ShellFolderIid = new("000214E6-0000-0000-C000-000000000046");
    private const int SHGDFIL_FINDDATA = 1;
    private const int FindDataSize = 592;   // WIN32_FIND_DATAW

    [DllImport("shell32.dll")]
    private static extern int SHGetIDListFromObject(IntPtr unknown, out IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid iid, out IntPtr folder, out IntPtr child);

    [DllImport("shell32.dll")]
    private static extern int SHGetDataFromIDListW(IntPtr folder, IntPtr child, int format, IntPtr data, int size);

    public int GetEnumFlagsForItem(IntPtr item, out uint flags)
    {
        var value = EnumFlags.Folders;
        try
        {
            var path = ShellItemPath.FileSystemPathOf(item);
            if (path is not null && NameSpaceTreePolicy.IsCurrentPathOrAncestor(path, _currentPath))
            {
                value |= EnumFlags.IncludeHidden | EnumFlags.IncludeSuperHidden;
            }
            else
            {
                if (visibility.ShowHidden) value |= EnumFlags.IncludeHidden;
                if (visibility.ShowSystem) value |= EnumFlags.IncludeSuperHidden;
            }
        }
        catch (Exception)
        {
            // 列挙フラグを最小構成へ戻せば、取得できる通常フォルダは使い続けられる。
        }

        flags = (uint)value;
        return S_OK;
    }
}
