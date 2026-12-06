using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageSource = System.Windows.Media.ImageSource;

namespace FSRestore;

public static class IconHelper
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<ImageSource?>>> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extracting an icon can touch the shell and the executable on disk. Do
    /// it once, away from WPF's dispatcher, then reuse the frozen image.
    /// </summary>
    public static Task<ImageSource?> GetIconAsync(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return Task.FromResult<ImageSource?>(null);
        }

        return Cache.GetOrAdd(processPath, path => new Lazy<Task<ImageSource?>>(
            () => Task.Run(() => ExtractIcon(path)),
            LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private static ImageSource? ExtractIcon(string processPath)
    {
        IntPtr largeIcon = IntPtr.Zero;
        IntPtr smallIcon = IntPtr.Zero;
        try
        {
            var large = new IntPtr[1];
            var small = new IntPtr[1];
            var count = ExtractIconEx(processPath, 0, large, small, 1);
            largeIcon = large[0];
            smallIcon = small[0];
            var icon = largeIcon != IntPtr.Zero ? largeIcon : smallIcon;
            if (count > 0 && icon != IntPtr.Zero)
            {
                return CreateFrozenBitmap(icon);
            }

            // Some packaged and Chromium executables don't expose their icon
            // through ExtractIconEx. Shell lookup is the Windows fallback
            // used by Explorer and covers those cases.
            return GetShellIcon(processPath);
        }
        catch
        {
            return GetShellIcon(processPath);
        }
        finally
        {
            if (largeIcon != IntPtr.Zero)
            {
                DestroyIcon(largeIcon);
            }
            if (smallIcon != IntPtr.Zero && smallIcon != largeIcon)
            {
                DestroyIcon(smallIcon);
            }
        }
    }

    private static ImageSource? GetShellIcon(string processPath)
    {
        try
        {
            var result = SHGetFileInfo(processPath, 0, out var info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                ShgfiIcon | ShgfiSmallIcon);
            if (result != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                try
                {
                    return CreateFrozenBitmap(info.hIcon);
                }
                finally
                {
                    DestroyIcon(info.hIcon);
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static ImageSource CreateFrozenBitmap(IntPtr icon)
    {
        var src = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(20, 20));
        src.Freeze();
        return src;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiSmallIcon = 0x000000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);
}
