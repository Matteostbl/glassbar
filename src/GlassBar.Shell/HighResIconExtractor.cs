using System.Runtime.InteropServices;

namespace GlassBar.Shell;

/// <summary>
/// Extracts true high-resolution (256x256) HICONs from executables, .ico files, and shortcuts,
/// avoiding the blurry 32x32 icons returned by WM_GETICON and SHGetFileInfo(SHGFI_LARGEICON).
/// </summary>
public static class HighResIconExtractor
{
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const int SHIL_JUMBO = 0x4;
    private const int SHIL_EXTRALARGE = 0x2;
    private const uint ILD_TRANSPARENT = 0x00000001;
    private const uint SHGFI_SYSICONINDEX = 0x000004000;

    private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    public static nint ExtractBestIcon(string? path, string? customIconPath = null, int desiredSize = 256)
    {
        // 1. Explicit custom .ico file (e.g. Chrome/Brave profile icon)
        if (!string.IsNullOrWhiteSpace(customIconPath) && File.Exists(customIconPath))
        {
            nint hCustom = LoadIcoHighRes(customIconPath, desiredSize);
            if (hCustom != 0)
                return hCustom;
        }

        if (string.IsNullOrWhiteSpace(path))
            return 0;

        string targetPath = path;
        string? resolvedIco = null;

        // 2. Resolve .lnk shortcut target to get the real .exe or .ico with full 256x256 resources
        if (targetPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath))
        {
            var resolved = StartMenuAppsScanner.ResolveLaunchTarget(targetPath);
            if (!string.IsNullOrWhiteSpace(resolved.IconPath) && File.Exists(resolved.IconPath))
                resolvedIco = resolved.IconPath;
            if (!string.IsNullOrWhiteSpace(resolved.ExecutablePath) && File.Exists(resolved.ExecutablePath))
                targetPath = resolved.ExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(resolvedIco))
        {
            nint hLnkIco = LoadIcoHighRes(resolvedIco, desiredSize);
            if (hLnkIco != 0)
                return hLnkIco;
        }

        // 3. Steam CEF helper -> use parent steam.exe for crisp 256x256 icon
        if (Path.GetFileName(targetPath).Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetDirectoryName(targetPath);
            for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
            {
                string steamExe = Path.Combine(dir, "steam.exe");
                if (File.Exists(steamExe))
                {
                    targetPath = steamExe;
                    break;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }

        // 4. Direct .ico file
        if (targetPath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath))
        {
            nint hIco = LoadIcoHighRes(targetPath, desiredSize);
            if (hIco != 0)
                return hIco;
        }

        // 5. Extract native 256x256 / 128x128 / 64x64 icon straight from PE executable resources
        if (File.Exists(targetPath) &&
            !Path.GetFileName(targetPath).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            nint hPe = ExtractFromPe(targetPath, desiredSize);
            if (hPe != 0)
                return hPe;
        }

        // 6. Shell Jumbo (256x256) / ExtraLarge (48x48) system image list fallback
        nint hShell = ExtractFromShellImageList(path);
        if (hShell != 0)
            return hShell;

        // 7. Final classic SHGetFileInfo fallback
        var shfi = new NativeWin32.SHFILEINFOW();
        nint res = NativeWin32.SHGetFileInfoW(
            path, 0, ref shfi, (uint)Marshal.SizeOf<NativeWin32.SHFILEINFOW>(),
            NativeWin32.SHGFI_ICON | NativeWin32.SHGFI_LARGEICON);
        return res != 0 ? shfi.hIcon : 0;
    }

    private static nint LoadIcoHighRes(string icoPath, int desiredSize)
    {
        nint h = LoadImageW(0, icoPath, IMAGE_ICON, desiredSize, desiredSize, LR_LOADFROMFILE);
        if (h != 0) return h;
        return LoadImageW(0, icoPath, IMAGE_ICON, 128, 128, LR_LOADFROMFILE);
    }

    private static nint ExtractFromPe(string filePath, int desiredSize)
    {
        int[] sizes = desiredSize >= 256 ? [256, 128, 64] : [desiredSize, 128, 64];
        var icons = new nint[1];
        var ids = new uint[1];

        foreach (int sz in sizes)
        {
            icons[0] = 0;
            uint count = PrivateExtractIconsW(filePath, 0, sz, sz, icons, ids, 1, 0);
            if (count > 0 && count != 0xFFFFFFFF && icons[0] != 0)
                return icons[0];
        }
        return 0;
    }

    private static nint ExtractFromShellImageList(string filePath)
    {
        try
        {
            var shfi = new NativeWin32.SHFILEINFOW();
            nint res = NativeWin32.SHGetFileInfoW(
                filePath, 0, ref shfi, (uint)Marshal.SizeOf<NativeWin32.SHFILEINFOW>(),
                SHGFI_SYSICONINDEX);
            if (res == 0)
                return 0;

            foreach (int shil in new[] { SHIL_JUMBO, SHIL_EXTRALARGE })
            {
                Guid iid = IID_IImageList;
                if (SHGetImageList(shil, ref iid, out object? obj) == 0 && obj is IImageList imgList)
                {
                    try
                    {
                        if (imgList.GetIcon(shfi.iIcon, ILD_TRANSPARENT, out nint hIcon) == 0 && hIcon != 0)
                            return hIcon;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(imgList);
                    }
                }
            }
        }
        catch { }

        return 0;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(
        string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        [Out] nint[] phicon, [Out] uint[] piconid, uint nIcons, uint flags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(nint hbmImage, nint hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, nint hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, nint hbmImage, nint hbmMask);
        [PreserveSig] int AddMasked(nint hbmImage, uint crMask, ref int pi);
        [PreserveSig] int Draw(nint pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, uint flags, out nint picon);
    }
}
