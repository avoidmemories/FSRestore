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
        try
        {
            var large = new IntPtr[1];
            var small = new IntPtr[1];
            var count = ExtractIconEx(processPath, 0, large, small, 1);
            var icon = large[0] != IntPtr.Zero ? large[0] : small[0];
            if (count > 0 && icon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(20, 20));
                src.Freeze();
                DestroyIcon(large[0]);
                DestroyIcon(small[0]);
                return src;
            }
        }
        catch
        {
        }
        return null;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
