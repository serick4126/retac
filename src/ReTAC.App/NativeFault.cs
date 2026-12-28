using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ReTAC.App;

/// <summary>
/// R-126: ReTAC の外（IME やシェル拡張の DLL）で投げられた例外は、.NET には SEHException として届き、
/// メッセージにもスタックにも投げた DLL が残らない。届いた直後に、投げた DLL と呼び出しの経路を例外に添えておく。
/// ベクトル化例外ハンドラーは使わない。.NET の普通の例外（NullReferenceException など）でもマネージドのコードが呼ばれ、
/// プロセスが落ちる。ここではスタックを読むだけで、例外の流れは変えない。
/// </summary>
internal static class NativeFault
{
    private const string Key = "ReTAC.NativeFault";
    private const uint CppException = 0xE06D7363;
    private const int MaxFrames = 40, MaxScan = 256 * 1024, TrailLimit = 10;

    private sealed record Frame(string Path, long Offset)
    {
        public override string ToString() => $"{System.IO.Path.GetFileName(Path)}+0x{Offset:X}";
    }

    private sealed record Capture(DateTime When, uint Code, Frame? Thrower, IReadOnlyList<Frame> Callers);

    internal static void Attach() => AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
    {
        if (e.Exception is not SEHException || e.Exception.Data.Contains(Key)) return;
        try { e.Exception.Data[Key] = Read(); }
        catch (Exception) { }   // ここから例外を出すと、元の例外の処理を壊す
    };

    /// <summary>直前に開いた・閉じた入力ダイアログ。窓を持つスレッドごと。</summary>
    [ThreadStatic] private static Queue<string>? s_trail;

    /// <summary>入力ダイアログの出来事を覚える。入力した文字・ファイル名は渡さない。</summary>
    internal static void Note(string text)
    {
        s_trail ??= new Queue<string>();
        if (s_trail.Count >= TrailLimit) s_trail.Dequeue();
        s_trail.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {text}");
    }

    /// <summary>記録に添える文。ReTAC の外で投げられた例外でなければ空。</summary>
    internal static string Describe(Exception exception)
    {
        if (exception is not SEHException) return "";
        var text = new StringBuilder();
        if (exception.Data[Key] is Capture c)
        {
            text.AppendLine($"ネイティブの例外: 0x{c.Code:X8} {c.When:HH:mm:ss.fff}");
            text.AppendLine($"投げた DLL: {(c.Thrower is { } t ? Path.GetFileName(t.Path) : "不明")}");
            // スタックに残った番地から拾うので、終わった呼び出しが混ざることがある
            text.AppendLine($"呼び出しの経路（新しい順・推定）: {string.Join(" < ", c.Callers)}");
            var files = c.Callers.Append(c.Thrower).OfType<Frame>().Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase);
            text.AppendLine($"DLL の版: {string.Join(", ", files.Select(f => $"{Path.GetFileName(f)} {Version(f)}"))}");
        }
        text.AppendLine($"入力ダイアログ: {(s_trail is { Count: > 0 } trail ? string.Join(" / ", trail) : "なし")}");
        return text.ToString();
    }

    private static string Version(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileVersion ?? "?"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "?"; }
    }

    private static Capture? Read()
    {
        var pointers = Marshal.GetExceptionPointers();
        // EXCEPTION_RECORD と CONTEXT の並びは x64 のもの
        if (pointers == IntPtr.Zero || RuntimeInformation.ProcessArchitecture != Architecture.X64) return null;
        var record = Marshal.ReadIntPtr(pointers);
        var code = (uint)Marshal.ReadInt32(record);
        var address = Marshal.ReadIntPtr(record, 16);
        // C++ の例外は、4 つ目の引数に投げた DLL の先頭の番地を持つ
        var thrower = code == CppException && Marshal.ReadInt32(record, 24) >= 4 ? FrameOf(Marshal.ReadIntPtr(record, 56)) : null;

        // 例外の記録より上、.NET の呼び出し元（CONTEXT の Rsp）より下に、投げた側のスタックがそのまま残っている
        GetCurrentThreadStackLimits(out var low, out var high);
        var end = Math.Min(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointers, 8), 0x98), high);
        var callers = new List<Frame>();
        if (record >= low && end - record <= MaxScan)
        {
            for (var at = (record + 7) & ~(nint)7; at < end; at += 8)
            {
                var value = Marshal.ReadIntPtr(at);
                if (value == address) callers.Clear();   // 投げた場所の番地。これより手前は例外を配る処理の残り
                if (RtlLookupFunctionEntry(value, out _, IntPtr.Zero) == IntPtr.Zero || FrameOf(value) is not { } frame) continue;
                callers.Add(frame);
            }
        }
        return new Capture(DateTime.Now, code, thrower, callers.Take(MaxFrames).ToList());
    }

    private static Frame? FrameOf(IntPtr address)
    {
        const uint FromAddress = 0x4, UnchangedRefCount = 0x2;
        if (address == IntPtr.Zero || !GetModuleHandleEx(FromAddress | UnchangedRefCount, address, out var module)) return null;
        var path = new StringBuilder(1024);
        return GetModuleFileName(module, path, path.Capacity) == 0 ? null : new Frame(path.ToString(), address - module);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern void GetCurrentThreadStackLimits(out nint low, out nint high);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern IntPtr RtlLookupFunctionEntry(IntPtr address, out IntPtr imageBase, IntPtr history);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, IntPtr address, out IntPtr module);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileName(IntPtr module, StringBuilder path, int size);
}
