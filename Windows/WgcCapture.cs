using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using WinForms = System.Windows.Forms;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;

namespace KoePilot.Windows
{
    // Windows Graphics Capture (WGC) + Direct3D 11 live frame source.
    // Only used while a realtime call with screen sharing is active. Any
    // initialization failure silently falls back to the GDI latest-frame slot.
    internal static partial class Desktop
    {
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356")]
        private interface IGraphicsCaptureItemInterop
        {
            [PreserveSig] int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);
            [PreserveSig] int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d")]
        private interface IMemoryBufferByteAccess
        {
            [PreserveSig] int GetBuffer(out IntPtr buffer, out uint capacity);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorPoint { public int X, Y; }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);
        [DllImport("d3d11.dll")]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        private static extern int WindowsCreateString(string source, uint length, out IntPtr hstring);
        [DllImport("combase.dll")]
        private static extern int WindowsDeleteString(IntPtr hstring);
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(MonitorPoint point, uint flags);

        static readonly object wgcGate = new object();
        static Bitmap wgcLatest;
        static IntPtr wgcForeground;
        static string wgcTitle;
        static int wgcTick, wgcMaxEdge, wgcWidth, wgcHeight;
        static IntPtr wgcMonitor;
        static Rectangle wgcMonitorBounds;
        static Direct3D11CaptureFramePool wgcPool;
        static GraphicsCaptureSession wgcSession;
        static GraphicsCaptureItem wgcItem;
        static IDirect3DDevice wgcDevice;
        static TypedEventHandler<Direct3D11CaptureFramePool, object> wgcHandler;
        static bool wgcStopping;
        static string wgcStatus = "not-started";
        static int wgcFrames;

        internal static string WgcStatus { get { lock (wgcGate) return wgcStatus; } }
        internal static int WgcFrameCount { get { lock (wgcGate) return wgcFrames; } }
        internal static Rectangle WgcMonitorBounds { get { lock (wgcGate) return wgcMonitorBounds; } }

        static IntPtr MonitorForScreen(Rectangle bounds)
        {
            return MonitorFromPoint(new MonitorPoint {
                X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2
            }, 2);
        }

        static Rectangle MonitorBounds(IntPtr monitor)
        {
            foreach (var screen in WinForms.Screen.AllScreens)
                if (MonitorForScreen(screen.Bounds) == monitor) return screen.Bounds;
            return WinForms.Screen.PrimaryScreen.Bounds;
        }

        static IntPtr WantedMonitor()
        {
            IntPtr fg = Foreground();
            if (fg != IntPtr.Zero && !IsOwnWindow(fg)) return MonitorFromWindow(fg, 2);
            IntPtr external = TopExternalWindow(IntPtr.Zero);
            if (external != IntPtr.Zero) return MonitorFromWindow(external, 2);
            System.Drawing.Point cursor;
            if (GetCursorPos(out cursor))
                return MonitorFromPoint(new MonitorPoint { X = cursor.X, Y = cursor.Y }, 1);
            return MonitorFromPoint(new MonitorPoint { X = 0, Y = 0 }, 1);
        }

        static bool TryStartWgcFrameSlot(int maxEdge, IntPtr monitor)
        {
            lock (wgcGate)
            {
                if (wgcSession != null)
                {
                    if (wgcMonitor == monitor && wgcMaxEdge == maxEdge) return true;
                }
            }
            StopWgcFrameSlot();
            try
            {
                if (!GraphicsCaptureSession.IsSupported()) { lock (wgcGate) wgcStatus = "unsupported"; return false; }
                if (monitor == IntPtr.Zero) monitor = WantedMonitor();
                Guid itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
                string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
                IntPtr hstr;
                if (WindowsCreateString(className, (uint)className.Length, out hstr) != 0) return false;
                Guid interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
                IntPtr factoryPtr;
                int hr = RoGetActivationFactory(hstr, ref interopIid, out factoryPtr);
                WindowsDeleteString(hstr);
                if (hr != 0 || factoryPtr == IntPtr.Zero) { lock (wgcGate) wgcStatus = "factory-" + hr.ToString("X8"); return false; }
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
                Marshal.Release(factoryPtr);
                IntPtr itemPtr;
                hr = interop.CreateForMonitor(monitor, ref itemIid, out itemPtr);
                if (hr != 0 || itemPtr == IntPtr.Zero) { lock (wgcGate) wgcStatus = "item-" + hr.ToString("X8"); return false; }
                var item = (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(itemPtr);
                Marshal.Release(itemPtr);

                IntPtr d3d, ctx;
                int level;
                hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out d3d, out level, out ctx);
                if (ctx != IntPtr.Zero) Marshal.Release(ctx);
                if (hr != 0 || d3d == IntPtr.Zero) { lock (wgcGate) wgcStatus = "d3d-" + hr.ToString("X8"); return false; }
                Guid dxgiIid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
                IntPtr dxgi;
                hr = Marshal.QueryInterface(d3d, ref dxgiIid, out dxgi);
                Marshal.Release(d3d);
                if (hr != 0 || dxgi == IntPtr.Zero) { lock (wgcGate) wgcStatus = "dxgi-" + hr.ToString("X8"); return false; }
                IntPtr inspectable;
                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable);
                Marshal.Release(dxgi);
                if (hr != 0 || inspectable == IntPtr.Zero) { lock (wgcGate) wgcStatus = "inspectable-" + hr.ToString("X8"); return false; }
                var device = (IDirect3DDevice)Marshal.GetObjectForIUnknown(inspectable);
                Marshal.Release(inspectable);

                SizeInt32 size = item.Size;
                if (size.Width <= 0 || size.Height <= 0) { lock (wgcGate) wgcStatus = "size"; return false; }
                int width, height;
                AlignViTDimensions(size.Width, size.Height, maxEdge, out width, out height);
                // WGC clips to the frame pool, it does not rescale. Keep the full
                // monitor surface until the copy into our bounded preview slot.
                var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                var session = pool.CreateCaptureSession(item);
                try { session.IsCursorCaptureEnabled = false; } catch (Exception) { }
                try { session.IsBorderRequired = false; } catch (Exception) { }
                try { session.MinUpdateInterval = TimeSpan.FromMilliseconds(200); } catch (Exception) { }
                var handler = new TypedEventHandler<Direct3D11CaptureFramePool, object>(OnWgcFrameArrived);
                lock (wgcGate)
                {
                    wgcLatest = null;
                    wgcTick = 0;
                    wgcMaxEdge = maxEdge;
                    wgcWidth = width;
                    wgcHeight = height;
                    wgcMonitor = monitor;
                    wgcMonitorBounds = MonitorBounds(monitor);
                    wgcPool = pool;
                    wgcSession = session;
                    wgcItem = item;
                    wgcDevice = device;
                    wgcHandler = handler;
                    wgcStopping = false;
                    wgcStatus = "running";
                    wgcFrames = 0;
                }
                pool.FrameArrived += handler;
                session.StartCapture();
                return true;
            }
            catch (Exception ex)
            {
                StopWgcFrameSlot();
                lock (wgcGate) wgcStatus = "error-" + ex.GetType().Name;
                return false;
            }
        }

        static void OnWgcFrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            try
            {
                using (var frame = sender.TryGetNextFrame())
                {
                    if (frame == null) return;
                    IntPtr foreground = Foreground();
                    if (foreground == IntPtr.Zero) return;
                    int width, height;
                    lock (wgcGate)
                    {
                        if (wgcStopping || sender != wgcPool ||
                            frame.ContentSize.Width != wgcMonitorBounds.Width ||
                            frame.ContentSize.Height != wgcMonitorBounds.Height) return;
                        width = wgcWidth;
                        height = wgcHeight;
                    }
                    // The window can change while the GPU copy is pending. A
                    // later capture request must not relabel old pixels.
                    string title = CheckForegroundNotSensitive(foreground);
                    if (!LiveFocusSafe() || Foreground() != foreground) return;
                    var operation = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
                    while (operation.Status == AsyncStatus.Started) Thread.Sleep(1);
                    if (operation.Status != AsyncStatus.Completed) return;
                    using (var bitmap = operation.GetResults())
                    {
                        int sourceWidth = frame.ContentSize.Width, sourceHeight = frame.ContentSize.Height;
                        if (bitmap.PixelWidth < sourceWidth || bitmap.PixelHeight < sourceHeight) return;
                        Bitmap managed;
                        using (var buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read))
                        using (var reference = buffer.CreateReference())
                        {
                            IntPtr data;
                            uint capacity;
                            int hr = ((IMemoryBufferByteAccess)reference).GetBuffer(out data, out capacity);
                            if (hr != 0 || data == IntPtr.Zero) return;
                            var desc = buffer.GetPlaneDescription(0);
                            if (desc.StartIndex < 0 || desc.Stride < sourceWidth * 4L ||
                                desc.StartIndex + (sourceHeight - 1L) * desc.Stride + sourceWidth * 4L > capacity) return;
                            // This view borrows the locked buffer only for Resize.
                            using (var view = new Bitmap(sourceWidth, sourceHeight, desc.Stride,
                                PixelFormat.Format32bppRgb, IntPtr.Add(data, desc.StartIndex)))
                                managed = Resize(view, new Rectangle(0, 0, sourceWidth, sourceHeight), width, height);
                        }
                        lock (wgcGate)
                        {
                            if (wgcStopping || wgcSession == null || sender != wgcPool || Foreground() != foreground)
                            { managed.Dispose(); return; }
                            var old = wgcLatest;
                            wgcForeground = foreground;
                            wgcTitle = title;
                            wgcLatest = managed;
                            wgcTick = Environment.TickCount;
                            wgcFrames++;
                            if (old != null) old.Dispose();
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        internal static Bitmap TakeWgcBitmap(int maxEdge, Rectangle expectedBounds, IntPtr expectedForeground, string expectedTitle)
        {
            lock (wgcGate)
            {
                if (wgcLatest == null || wgcSession == null || wgcMaxEdge != maxEdge) return null;
                int age = unchecked(Environment.TickCount - wgcTick);
                if (age < 0 || age > 1200) return null;
                if (wgcMonitorBounds != expectedBounds || expectedForeground != wgcForeground ||
                    expectedTitle != wgcTitle) return null;
                return new Bitmap(wgcLatest);
            }
        }

        // Switch the WGC capture item when the foreground work moves to another
        // monitor. Called from the GDI fallback path before taking a slot frame;
        // the first frame after a switch may still come from GDI until the new
        // WGC session produces one.
        internal static bool EnsureWgcForBounds(Rectangle bounds, int maxEdge)
        {
            IntPtr monitor = MonitorForScreen(bounds);
            lock (wgcGate)
            {
                if (wgcSession == null) return false;
                if (wgcMonitor == monitor && wgcMonitorBounds == bounds && wgcMaxEdge == maxEdge) return true;
            }
            StopWgcFrameSlot();
            return TryStartWgcFrameSlot(maxEdge, monitor);
        }

        static void StopWgcFrameSlot()
        {
            GraphicsCaptureSession session;
            Direct3D11CaptureFramePool pool;
            IDirect3DDevice device;
            TypedEventHandler<Direct3D11CaptureFramePool, object> handler;
            Bitmap latest;
            lock (wgcGate)
            {
                if (wgcSession == null && wgcLatest == null) return;
                wgcStopping = true;
                session = wgcSession; pool = wgcPool; device = wgcDevice; handler = wgcHandler; latest = wgcLatest;
                wgcSession = null; wgcPool = null; wgcItem = null; wgcDevice = null; wgcHandler = null; wgcLatest = null;
                wgcForeground = IntPtr.Zero; wgcTitle = null;
                wgcTick = 0; wgcStatus = "stopped";
            }
            try { if (pool != null && handler != null) pool.FrameArrived -= handler; } catch (Exception) { }
            try { if (session != null) { session.Dispose(); } } catch (Exception) { }
            try { if (pool != null) pool.Dispose(); } catch (Exception) { }
            try { var disposable = device as IDisposable; if (disposable != null) disposable.Dispose(); } catch (Exception) { }
            try { if (latest != null) latest.Dispose(); } catch (Exception) { }
        }
    }
}
