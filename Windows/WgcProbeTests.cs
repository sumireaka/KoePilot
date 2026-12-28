using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace KoePilot.Windows
{
    // Verify the WGC source itself, not a successful GDI fallback. Use a
    // synthetic full-screen target and never print a user's window title.
    internal static class WgcProbeTests
    {
        public static int Run()
        {
            var form = new Form {
                Text = "KoePilot WGC Probe", FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual, Bounds = Screen.PrimaryScreen.Bounds,
                BackColor = Color.SteelBlue, TopMost = true
            };
            form.Paint += (s, e) => e.Graphics.FillRectangle(Brushes.OrangeRed,
                form.ClientSize.Width / 2, form.ClientSize.Height / 2,
                form.ClientSize.Width / 2, form.ClientSize.Height / 2);
            try
            {
                form.Show();
                form.Activate();
                Desktop.BringWindowToFront(form.Handle);
                form.Refresh();
                Application.DoEvents();
                if (Desktop.Foreground() != form.Handle)
                    throw new Exception("The synthetic fixture does not have foreground focus");
                Console.WriteLine("WGC supported before start: " + GraphicsCaptureProxySupported());
                Desktop.StartLiveFrameSlot();
                if (!Desktop.EnsureWgcForBounds(Screen.PrimaryScreen.Bounds, 960))
                    throw new Exception("Cannot capture the fixture monitor");
                for (int i = 0; i < 60 && Desktop.WgcFrameCount == 0; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(50);
                }
                Console.WriteLine("WGC status=" + Desktop.WgcStatus + " frames=" + Desktop.WgcFrameCount);
                if (Desktop.WgcStatus != "running" || Desktop.WgcFrameCount == 0)
                    throw new Exception("WGC did not produce a frame; status=" + Desktop.WgcStatus);
                var frame = new DesktopFrame();
                if (Desktop.Foreground() != form.Handle)
                    throw new Exception("The synthetic fixture lost foreground focus during WGC capture");
                using (var stale = Desktop.TakeWgcBitmap(960, Screen.PrimaryScreen.Bounds, new IntPtr(-1), ""))
                    if (stale != null) throw new Exception("WGC reused pixels from a different foreground window");
                using (var stale = Desktop.TakeWgcBitmap(960, Screen.PrimaryScreen.Bounds, form.Handle, "different"))
                    if (stale != null) throw new Exception("WGC reused pixels from a different title");
                using (var preview = Desktop.TakeWgcBitmap(960, Screen.PrimaryScreen.Bounds, form.Handle, ""))
                {
                    if (preview == null) throw new Exception("No fresh WGC frame on the fixture monitor");
                    Desktop.EncodeLivePreview(frame, preview);
                }
                using (var stream = new System.IO.MemoryStream(frame.Jpeg))
                using (var image = new Bitmap(stream))
                {
                    if (Math.Max(image.Width, image.Height) > 960) throw new Exception("Oversized WGC preview");
                    var upper = image.GetPixel(image.Width / 4, image.Height / 4);
                    var lower = image.GetPixel(image.Width * 3 / 4, image.Height * 3 / 4);
                    if (upper.B <= upper.R + 40 || lower.R <= lower.B + 100)
                        throw new Exception("WGC did not preserve both corners of the test pattern");
                    Console.WriteLine("WGC full monitor pattern verified: " + image.Width + "x" + image.Height);
                }
                if (!Desktop.EnsureWgcForBounds(Desktop.WgcMonitorBounds, 960))
                    throw new Exception("Same-monitor WGC ensure failed");
                var screens = Screen.AllScreens;
                if (screens.Length > 1)
                {
                    var other = screens[0].Bounds == Desktop.WgcMonitorBounds ? screens[1].Bounds : screens[0].Bounds;
                    if (!Desktop.EnsureWgcForBounds(other, 960)) throw new Exception("WGC monitor switch failed");
                    // Frame count restarts at zero for each new pool.
                    for (int i = 0; i < 60 && Desktop.WgcFrameCount == 0; i++) { Application.DoEvents(); Thread.Sleep(50); }
                    if (Desktop.WgcMonitorBounds != other || Desktop.WgcFrameCount == 0)
                        throw new Exception("WGC monitor switch did not produce a frame for the new monitor");
                    Console.WriteLine("WGC switched monitor: " + other + " frames=" + Desktop.WgcFrameCount);
                }
                else Console.WriteLine("Single monitor: WGC monitor-switch path compiled; multi-monitor switch not exercised on this machine.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("WGC probe failed: " + ex);
                return 1;
            }
            finally
            {
                Desktop.StopLiveFrameSlot();
                form.Close();
                form.Dispose();
            }
        }

        static bool GraphicsCaptureProxySupported()
        {
            try { return global::Windows.Graphics.Capture.GraphicsCaptureSession.IsSupported(); }
            catch (Exception) { return false; }
        }
    }
}
