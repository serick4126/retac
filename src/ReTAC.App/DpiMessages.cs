using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ReTAC.App;

/// <summary>
/// R-66-5: 拡大率の変更を、Windows が子の窓へ知らせるのと同じメッセージで伝える。
/// 主ウィンドウから外してある左パネルのビューには、Windows の知らせが届かない。
/// 同じ拡大率をもう一度知らせても WinForms は何もしないので、後から本物が届いてもよい。
/// </summary>
internal static class DpiMessages
{
    private const uint WM_DPICHANGED_BEFOREPARENT = 0x02E2, WM_DPICHANGED_AFTERPARENT = 0x02E3;

    public static void Send(Control root, int dpi)
    {
        SendBeforeParent(root, dpi);
        SendAfterParent(root, dpi);
    }

    /// <summary>子から親の順。窓の無いものは、窓ができたときに自分で合わせるので飛ばす。</summary>
    internal static void SendBeforeParent(Control root, int dpi)
    {
        foreach (var child in root.Controls.Cast<Control>().ToList()) SendBeforeParent(child, dpi);
        if (root.IsHandleCreated) SendMessage(root.Handle, WM_DPICHANGED_BEFOREPARENT, dpi | dpi << 16, 0);
    }

    /// <summary>親から子の順。</summary>
    internal static void SendAfterParent(Control root, int dpi)
    {
        if (root.IsHandleCreated) SendMessage(root.Handle, WM_DPICHANGED_AFTERPARENT, dpi | dpi << 16, 0);
        foreach (var child in root.Controls.Cast<Control>().ToList()) SendAfterParent(child, dpi);
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}
