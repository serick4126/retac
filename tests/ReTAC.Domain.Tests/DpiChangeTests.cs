using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ReTAC.App;
using ReTAC.App.Rendering;
using ReTAC.Domain.Listing;
using SortOrder = ReTAC.Domain.Listing.SortOrder;

namespace ReTAC.Domain.Tests;

/// <summary>
/// R-66 / R-66-5: 開いたままの拡大率の変更。Windows の設定は変えず、届くのと同じメッセージを送って再現する
/// （WinForms はメッセージに入っている dpi を先に読む）。窓は作るが、画面には出さない。
/// </summary>
public class DpiChangeTests
{
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, ref Rect lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private static void RunPerMonitor(Action action) => Sta.Run(() =>
    {
        Assert.NotEqual(0, SetThreadDpiAwarenessContext(-4));   // PerMonitorV2。testhost は DPI 非対応なので、このスレッドだけ変える
        // WinForms は、対応しているかを最初に触れたスレッドで決めて覚える。ほかのテストが先に走ると非対応になるので、ここで立てる。
        // 立てても、実際に働くのは上の設定をしたスレッドだけ
        var scale = typeof(Control).Assembly.GetReferencedAssemblies().Select(Assembly.Load)
            .Select(a => a.GetType("System.Windows.Forms.ScaleHelper")).First(t => t is not null)!;
        scale.GetField("s_processPerMonitorAware", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, true);
        action();
    });

    private static Form Host(params Control[] controls)
    {
        var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ClientSize = new Size(1200, 800) };
        form.Controls.AddRange(controls);
        CreateHandles(form);
        return form;
    }

    private static void CreateHandles(Control control)
    {
        _ = control.Handle;
        foreach (var child in control.Controls.Cast<Control>().ToList()) CreateHandles(child);
    }

    private static void ChangeDpi(Form form, int dpi)
    {
        const uint WM_DPICHANGED = 0x02E0;
        foreach (var child in form.Controls.Cast<Control>().ToList()) DpiMessages.SendBeforeParent(child, dpi);
        var bounds = form.Bounds;
        var rect = new Rect
        {
            Left = bounds.Left, Top = bounds.Top,
            Right = bounds.Left + bounds.Width * dpi / form.DeviceDpi, Bottom = bounds.Top + bounds.Height * dpi / form.DeviceDpi,
        };
        SendMessage(form.Handle, WM_DPICHANGED, dpi | dpi << 16, ref rect);
        foreach (var child in form.Controls.Cast<Control>().ToList()) DpiMessages.SendAfterParent(child, dpi);
    }

    private static FileListView List(FileViewMode mode)
    {
        var list = new FileListView { Size = new Size(800, 600) };
        list.SetView(mode, new FileViewSettings(), new Dictionary<string, int?>(), SortOrder.Default);
        list.SetEntries(Enumerable.Range(0, 30).Select(i => TestEntries.File($"file{i:D2}.txt")).ToList());
        return list;
    }

    [Theory]
    [InlineData(96, 16f)]
    [InlineData(144, 24f)]
    public void ピクセル数はポイント数とdpiで決まる(int dpi, float pixels)
    {
        using var font = DpiFont.Create("メイリオ", 12f, dpi);
        Assert.Equal(GraphicsUnit.Pixel, font.Unit);
        Assert.Equal(pixels, font.Size);
    }

    [Theory]
    [InlineData(FileViewMode.List)]
    [InlineData(FileViewMode.Details)]
    [InlineData(FileViewMode.MediumIcons)]
    [InlineData(FileViewMode.Tiles)]
    [InlineData(FileViewMode.Content)]
    public void 拡大率が変わるとファイルリストの文字と行が変わり元に戻る(FileViewMode mode) => RunPerMonitor(() =>
    {
        using var list = List(mode);
        using var form = Host(list);
        var dpi = list.DeviceDpi;
        var (width, height) = (list.ZeroWidth, list.Layout.ItemBounds(0).Height);

        ChangeDpi(form, dpi * 2);
        Assert.Equal(dpi * 2, list.DeviceDpi);
        Assert.InRange((double)list.ZeroWidth / width, 1.8, 2.2);
        Assert.InRange((double)list.Layout.ItemBounds(0).Height / height, 1.8, 2.2);

        ChangeDpi(form, dpi);
        Assert.Equal((width, height), (list.ZeroWidth, list.Layout.ItemBounds(0).Height));
    });

    [Fact]
    public void 拡大率が変わってもカーソルとマークは残る() => RunPerMonitor(() =>
    {
        using var list = List(FileViewMode.List);
        using var form = Host(list);
        list.State.MoveCursor(7);
        list.State.ToggleMark(3);

        ChangeDpi(form, list.DeviceDpi * 2);

        Assert.Equal(7, list.State.CursorIndex);
        Assert.Contains(3, list.State.Marks);
    });

    /// <summary>
    /// 変わった後に開いたウィンドウの経路。部品は窓ができる前と後で拡大率が変わり、変更の知らせは来ない。
    /// 画面の拡大率に左右されないよう、2 倍を知らせてから窓だけを作り直し、画面の拡大率へ戻る形で確かめる。
    /// </summary>
    private static void RecreateHandle(Control control) =>
        typeof(Control).GetMethod("RecreateHandle", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);

    [Fact]
    public void 窓ができて拡大率が決まったときも文字を作り直す() => RunPerMonitor(() =>
    {
        using var list = List(FileViewMode.List);
        using var form = Host(list);
        var (dpi, width, height) = (list.DeviceDpi, list.ZeroWidth, list.Layout.ItemBounds(0).Height);
        ChangeDpi(form, dpi * 2);

        RecreateHandle(list);

        Assert.Equal(dpi, list.DeviceDpi);
        Assert.Equal((width, height), (list.ZeroWidth, list.Layout.ItemBounds(0).Height));
    });
}
