using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace TrulaAutoPause;

internal enum TrayState { Ready, Holding, Disabled, Offline }

internal sealed class TrayIcons : IDisposable
{
    private readonly Dictionary<TrayState, Icon> icons = new()
    {
        [TrayState.Ready] = Make(Color.FromArgb(86, 220, 147)),
        [TrayState.Holding] = Make(Color.FromArgb(89, 180, 255)),
        [TrayState.Disabled] = Make(Color.FromArgb(155, 164, 181)),
        [TrayState.Offline] = Make(Color.FromArgb(255, 104, 119))
    };

    public Icon this[TrayState state] => icons[state];

    private static Icon Make(Color dot)
    {
        using var bitmap = new Bitmap(32, 32);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var background = new SolidBrush(Color.FromArgb(32, 42, 56));
        using var outline = new Pen(Color.FromArgb(104, 123, 145), 1.5f);
        using var waveform = new Pen(Color.FromArgb(228, 239, 251), 2f)
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
        };
        using var indicator = new SolidBrush(dot);
        graphics.FillEllipse(background, 1, 1, 29, 29);
        graphics.DrawEllipse(outline, 1, 1, 29, 29);
        Point[] points = [new(5, 15), new(9, 15), new(12, 9), new(16, 22), new(20, 12), new(24, 12)];
        graphics.DrawLines(waveform, points);
        graphics.FillEllipse(background, 19, 19, 12, 12);
        graphics.FillEllipse(indicator, 21, 21, 9, 9);
        IntPtr handle = bitmap.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        foreach (Icon icon in icons.Values)
            icon.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr instance);
}
