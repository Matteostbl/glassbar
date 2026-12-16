using System.Runtime.InteropServices;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace GlassBar.Rendering;

public static unsafe class CompositionInterop
{
    private static readonly Guid IID_ICompositorDesktopInterop = new("29E691FA-4567-4DCA-B319-D0F207EB6807");
    private static readonly Guid IID_ICompositorInterop = new("25297D5C-3AD4-4C9C-B5CF-E36A38512330");
    private static readonly Guid IID_ICompositionDrawingSurfaceInterop = new("FD04E6E3-FE0C-4C3C-AB19-A07601A576EE");
    public static readonly Guid IID_ID2D1DeviceContext = new("e8f7fe7a-191c-466d-ad95-975678bda998");

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int Width;
        public int Height;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        out nint dispatcherQueueController);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS pMarInset);

    private const uint DWMWA_USE_HOSTBACKDROPBRUSH = 17;

    /// <summary>
    /// Grants Windows.UI.Composition HostBackdropBrush permission to sample live desktop & window pixels
    /// behind a Win32 HWND on Windows 11. Extends DWM frame into full client area + enables
    /// DWMWA_USE_HOSTBACKDROPBRUSH (17) so every popup/menu gets genuine live blurred glassmorphism!
    /// </summary>
    public static int EnableHostBackdropBrush(nint hwnd)
    {
        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        int useHostBackdrop = 1;
        return DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, ref useHostBackdrop, sizeof(int));
    }

    public static nint EnsureDispatcherQueueController()
    {
        var options = new DispatcherQueueOptions
        {
            dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
            threadType = 2,    // DQTYPE_THREAD_CURRENT
            apartmentType = 0  // DQTAT_COM_NONE
        };

        int hr = CreateDispatcherQueueController(options, out nint controller);
        Marshal.ThrowExceptionForHR(hr);
        return controller;
    }

    public static DesktopWindowTarget CreateDesktopWindowTarget(Compositor compositor, nint hwnd, bool isTopmost = true)
    {
        // CRITICAL for Windows 11: enable DWMWA_USE_HOSTBACKDROPBRUSH so HostBackdropBrush samples live desktop pixels!
        EnableHostBackdropBrush(hwnd);

        nint unk = MarshalInspectable<Compositor>.FromManaged(compositor);
        try
        {
            Guid iid = IID_ICompositorDesktopInterop;
            int hr = Marshal.QueryInterface(unk, in iid, out nint interopPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                nint* vtable = *(nint**)interopPtr;
                var createTarget = (delegate* unmanaged[Stdcall]<nint, nint, int, out nint, int>)vtable[3];
                hr = createTarget(interopPtr, hwnd, isTopmost ? 1 : 0, out nint targetPtr);
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    return MarshalInspectable<DesktopWindowTarget>.FromAbi(targetPtr);
                }
                finally
                {
                    Marshal.Release(targetPtr);
                }
            }
            finally
            {
                Marshal.Release(interopPtr);
            }
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public static CompositionGraphicsDevice CreateGraphicsDevice(Compositor compositor, nint d2dDevicePtr)
    {
        nint unk = MarshalInspectable<Compositor>.FromManaged(compositor);
        try
        {
            Guid iid = IID_ICompositorInterop;
            int hr = Marshal.QueryInterface(unk, in iid, out nint interopPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                nint* vtable = *(nint**)interopPtr;
                var createDevice = (delegate* unmanaged[Stdcall]<nint, nint, out nint, int>)vtable[5];
                hr = createDevice(interopPtr, d2dDevicePtr, out nint graphicsDevicePtr);
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    return MarshalInspectable<CompositionGraphicsDevice>.FromAbi(graphicsDevicePtr);
                }
                finally
                {
                    Marshal.Release(graphicsDevicePtr);
                }
            }
            finally
            {
                Marshal.Release(interopPtr);
            }
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public static nint BeginDraw(CompositionDrawingSurface surface, out POINT offset)
    {
        nint unk = MarshalInspectable<CompositionDrawingSurface>.FromManaged(surface);
        try
        {
            Guid iid = IID_ICompositionDrawingSurfaceInterop;
            int hr = Marshal.QueryInterface(unk, in iid, out nint interopPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                nint* vtable = *(nint**)interopPtr;
                var beginDraw = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, out nint, out POINT, int>)vtable[3];
                Guid dcIid = IID_ID2D1DeviceContext;
                hr = beginDraw(interopPtr, 0, &dcIid, out nint dcPtr, out offset);
                Marshal.ThrowExceptionForHR(hr);
                return dcPtr;
            }
            finally
            {
                Marshal.Release(interopPtr);
            }
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public static void EndDraw(CompositionDrawingSurface surface)
    {
        nint unk = MarshalInspectable<CompositionDrawingSurface>.FromManaged(surface);
        try
        {
            Guid iid = IID_ICompositionDrawingSurfaceInterop;
            int hr = Marshal.QueryInterface(unk, in iid, out nint interopPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                nint* vtable = *(nint**)interopPtr;
                var endDraw = (delegate* unmanaged[Stdcall]<nint, int>)vtable[4];
                int hrEnd = endDraw(interopPtr);
                Marshal.ThrowExceptionForHR(hrEnd);
            }
            finally
            {
                Marshal.Release(interopPtr);
            }
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public static void ResizeSurface(CompositionDrawingSurface surface, int widthPx, int heightPx)
    {
        nint unk = MarshalInspectable<CompositionDrawingSurface>.FromManaged(surface);
        try
        {
            Guid iid = IID_ICompositionDrawingSurfaceInterop;
            int hr = Marshal.QueryInterface(unk, in iid, out nint interopPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                nint* vtable = *(nint**)interopPtr;
                var resize = (delegate* unmanaged[Stdcall]<nint, SIZE, int>)vtable[5];
                int hrResize = resize(interopPtr, new SIZE { Width = Math.Max(1, widthPx), Height = Math.Max(1, heightPx) });
                Marshal.ThrowExceptionForHR(hrResize);
            }
            finally
            {
                Marshal.Release(interopPtr);
            }
        }
        finally
        {
            Marshal.Release(unk);
        }
    }
}
