using System.Windows.Forms;

namespace ReTAC.App;

/// <summary>
/// R-66 / R-66-5: ListView の列幅は、WinForms の自動の拡大の対象にならない。
/// 作ったときの DPI で決めた列幅を、窓ができて DPI が決まったとき（変わった後に開いたダイアログ）と、開いたまま変わったときに直す。
/// </summary>
internal static class DpiColumns
{
    public static void Follow(ListView list)
    {
        var dpi = list.DeviceDpi;
        void Apply()
        {
            if (list.DeviceDpi == dpi) return;
            foreach (ColumnHeader column in list.Columns) column.Width = (int)Math.Round((double)column.Width * list.DeviceDpi / dpi);
            dpi = list.DeviceDpi;
        }
        list.HandleCreated += (_, _) => Apply();
        list.DpiChangedAfterParent += (_, _) => Apply();
    }
}
