using System.Runtime.InteropServices;
using System.Windows.Forms;
using ReTAC.App;

namespace ReTAC.Domain.Tests;

/// <summary>R-126: ReTAC の外で投げられた例外に、投げた DLL・呼び出しの経路・直前の入力ダイアログを添える。</summary>
public sealed class NativeFaultTests
{
    /// <summary>C++ の例外（std::length_error）を投げる、Windows に入っている DLL の関数。</summary>
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("msvcp_win.dll", EntryPoint = "?_Xlength_error@std@@YAXPEBD@Z")]
    private static extern void ThrowCpp([MarshalAs(UnmanagedType.LPStr)] string message);

    private sealed class FaultDialog : Form { public FaultDialog() => ImeBlock.OwnContext(this); }

    static NativeFaultTests() => NativeFault.Attach();

    private static string Log(Action action)
    {
        try { action(); }
        catch (Exception e) { return ErrorLog.Format(e, "ui", new DateTime(2026, 12, 28)); }
        throw new InvalidOperationException("例外が出なかった");
    }

    [Fact]
    public void 外のDLLが投げた例外は_投げたDLLと経路と版を書く()
    {
        var text = Log(() => ThrowCpp("x"));

        Assert.Contains("System.Runtime.InteropServices.SEHException", text);
        Assert.Contains("ネイティブの例外: 0xE06D7363", text);
        Assert.Contains("投げた DLL: msvcp_win.dll", text);
        Assert.Matches(@"経路[^\r\n]*msvcp_win\.dll\+0x", text);
        Assert.Matches(@"DLL の版: [^\r\n]*msvcp_win\.dll \d", text);
        Assert.EndsWith(Environment.NewLine + Environment.NewLine, text);
    }

    [Fact]
    public void 普通の例外の記録は変わらない()
    {
        var text = Log(() => throw new InvalidOperationException("boom"));
        Assert.DoesNotContain("ネイティブ", text);
        Assert.DoesNotContain("入力ダイアログ", text);
    }

    [Fact]
    public void 直前の入力ダイアログの閉じ方を書き_題や入力した文字は書かない() => Sta.Run(() =>
    {
        using (var normal = new FaultDialog { Text = "secret-title" })
        {
            normal.Controls.Add(new TextBox { Text = "secret-input" });
            _ = normal.Handle;
            normal.DialogResult = DialogResult.Cancel;
            normal.Close();
        }
        var text = Log(() =>
        {
            using var torn = new FaultDialog();
            _ = torn.Handle;
            ThrowCpp("x");
        });

        Assert.Contains("FaultDialog 開いた", text);
        Assert.Contains("FaultDialog 閉じた Cancel（未確定の文字なし）", text);
        Assert.Contains("FaultDialog 閉じる処理を通らずに破棄（未確定の文字なし）", text);
        Assert.DoesNotContain("secret", text);
    });
}
