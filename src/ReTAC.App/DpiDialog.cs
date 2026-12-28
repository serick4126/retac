using System.Drawing;
using System.Windows.Forms;

namespace ReTAC.App;

/// <summary>
/// R-66-5: ダイアログの土台。起動後に拡大率が変わっていると、窓ができたときに枠ごと比例で拡大される。
/// 枠の大きさは拡大率に比例しないので、中身の分が足りなくなって下のボタンが切れる。中身の大きさを決め直す。
/// </summary>
public abstract class DpiDialog : Form
{
    protected override void CreateHandle()
    {
        PerformAutoScale();   // 起動時の DPI への拡大がまだなら済ませる。済んでいれば何も起きない
        var (dpi, client) = (DeviceDpi, ClientSize);
        base.CreateHandle();
        if (DeviceDpi == dpi) return;
        ClientSize = new Size((int)Math.Round((double)client.Width * DeviceDpi / dpi), (int)Math.Round((double)client.Height * DeviceDpi / dpi));
    }
}
