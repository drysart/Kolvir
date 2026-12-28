using System.Reflection;
using System.Text;
using Kolvir;
using Kolvir.Multiline;
using SkiaSharp;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// A drag is a stream of pointer moves faster than the loop drains them. Windows hands out
/// <c>WM_PAINT</c> only when the queue is empty, so without the pacer the window paints once when
/// the pointer stops and never during the drag.
/// </summary>
/// <remarks>
/// Creating a real window cannot run in the automated suite, which has no desktop; the pacing rule
/// it relies on is covered by <see cref="Win32PaintPacingTests"/>. Run this method by hand on a
/// desktop to check the loop wiring it covers.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32InputPaintTests
{
    private static string BigText()
    {
        var sb = new StringBuilder();
        var rnd = new Random(11);
        while (sb.Length < 59702)
        {
            sb.Append("word");
            for (int i = 0; i < 6; i++) sb.Append((char)('a' + rnd.Next(26)));
            sb.Append(rnd.Next(12) == 0 ? "\r\n" : " ");
        }
        return sb.ToString();
    }

    [TestMethod]
    [Timeout(60000)]
    [Ignore("Opens a real Win32 window; disabled so the automated suite does not create windows.")]
    public void FramesAppearWhileAPostedPointerBurstKeepsTheQueueBusy()
    {
        var application = new Application(new Win32ApplicationBackend());
        long framesDuringBurst = -1;

        try
        {
            var box = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                Text = BigText(),
            };
            var panel = new Panel { Dock = DockStyle.Fill };
            panel.Controls.Add(box);
            var window = new Window("drag paint", panel) { ClientSize = new SKSize(900f, 600f) };

            window.AddShownHandler(_ =>
            {
                var backend = (Win32WindowBackend)window.Backend;
                var hwnd = backend.Handle;
                float scale = NativeMethods.GetDpiForWindow(hwnd) / 96f;

                window.Host.PerformLayout();
                box.Focus();
                box.SelectAll();
                window.Host.PerformLayout();
                window.Host.Invalidate();
                NativeMethods.UpdateWindow(hwnd);

                var bar = box.VerticalScrollBar!;
                var thumb = (SKRect)typeof(ScrollBar)
                    .GetField("_thumbRect", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(bar)!;
                var track = (SKRect)typeof(ScrollBar)
                    .GetField("_trackRect", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(bar)!;
                var origin = bar.GetPositionInHost();

                IntPtr Point(float logicalX, float logicalY)
                {
                    int x = (int)MathF.Round(logicalX * scale);
                    int y = (int)MathF.Round(logicalY * scale);
                    return new IntPtr((y << 16) | (x & 0xFFFF));
                }

                float x = origin.X + thumb.MidX;
                float startY = origin.Y + thumb.MidY;
                long before = window.Host.FrameCount;

                NativeMethods.PostMessageW(hwnd, NativeMethods.WmLButtonDown, new IntPtr(1), Point(x, startY));

                for (int i = 0; i < 3000; i++)
                {
                    float y = origin.Y + track.Top + 5 + ((i * 7) % (int)MathF.Max(1, track.Height - 10));
                    NativeMethods.PostMessageW(hwnd, NativeMethods.WmMouseMove, new IntPtr(1), Point(x, y));
                }

                NativeMethods.PostMessageW(hwnd, NativeMethods.WmLButtonUp, IntPtr.Zero, Point(x, startY));

                Task.Run(async () =>
                {
                    // wall-clock-exempt: the Win32 message loop has no injected clock; the delay
                    // only bounds how long the posted burst is given to drain before frames count.
                    await Task.Delay(600);
                    application.BeginInvoke(() =>
                    {
                        framesDuringBurst = window.Host.FrameCount - before;
                        application.Exit();
                    });
                });
            });

            window.Show();
            application.Run();
        }
        finally
        {
            application.Dispose();
        }

        Assert.IsTrue(
            framesDuringBurst > 1,
            $"the window should paint while the pointer queue stays busy, painted {framesDuringBurst} frame(s)");
    }
}
