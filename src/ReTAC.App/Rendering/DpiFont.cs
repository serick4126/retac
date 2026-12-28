using System.Drawing;
using System.Windows.Forms;

namespace ReTAC.App.Rendering;

/// <summary>
/// R-66-5: 利用者が選ぶフォント（ポイント数）を、表示先の拡大率のフォントにする。
/// ポイント単位の Font は、描く先の DPI ではなくプロセスの起動時の拡大率でピクセル数が決まる。
/// 拡大率が変わった後に作り直しても大きさが変わらないので、ピクセル単位で作る。
/// </summary>
internal static class DpiFont
{
    /// <param name="dpi">フォントを当てるコントロール自身の DeviceDpi。窓ができる前の値でもよい（できたときに WinForms が比で直す）。</param>
    public static Font Create(string family, float points, int dpi) =>
        new(family, points * dpi / 72f, GraphicsUnit.Pixel);

    /// <summary>Windows のメニューの文字。ToolStrip は開いたまま拡大率が変わると、文字を前の大きさのまま持ち続ける（WinForms の不具合）。</summary>
    public static Font Menu(int dpi)
    {
        using var font = SystemInformation.GetMenuFontForDpi(dpi);   // Size はピクセル数
        return new Font(font.FontFamily, font.Size, font.Style, GraphicsUnit.Pixel);
    }
}
