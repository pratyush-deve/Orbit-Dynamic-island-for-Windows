using System.Runtime.InteropServices;
using Orbit.UI.Mascot;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;

namespace Orbit.Services;

/// <summary>
/// Privacy-preserving clipboard metadata inspector for mascot curiosity reactions.
/// Inspects only format category and approximate size without persisting, logging, or transmitting content.
/// </summary>
public static class ClipboardMetadataDetector
{
    private const uint CF_UNICODETEXT = 13;
    public const int LargeTextCharThreshold = 200;

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    /// <summary>
    /// Classifies clipboard metadata from a DataObject or live Windows clipboard without storing content.
    /// </summary>
    public static ClipboardContentCategory DetectCurrentClipboardCategory()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                return ClipboardContentCategory.Image;
            }

            if (Clipboard.ContainsFileDropList())
            {
                return ClipboardContentCategory.File;
            }

            if (Clipboard.ContainsData("UniformResourceLocatorW") || Clipboard.ContainsData("UniformResourceLocator"))
            {
                return ClipboardContentCategory.Url;
            }

            if (Clipboard.ContainsText())
            {
                int approxChars = GetUnicodeTextApproximateLength();
                if (approxChars >= LargeTextCharThreshold)
                {
                    return ClipboardContentCategory.LargeText;
                }

                // Only check URL prefix in-memory for short text when URL format wasn't explicitly set
                if (approxChars > 0 && approxChars <= 2048)
                {
                    string? text = Clipboard.GetText();
                    if (IsHttpUrl(text))
                    {
                        return ClipboardContentCategory.Url;
                    }
                }

                return ClipboardContentCategory.SmallText;
            }
        }
        catch
        {
            // Clipboard may be temporarily locked by another process; ignore safely
        }

        return ClipboardContentCategory.None;
    }

    public static DragContentKind DetectDragContentKind(System.Windows.IDataObject? data)
    {
        if (data == null) return DragContentKind.Unsupported;

        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop))
            {
                return DragContentKind.File;
            }

            if (data.GetDataPresent(DataFormats.Bitmap) ||
                data.GetDataPresent("PNG") ||
                data.GetDataPresent("DeviceIndependentBitmap"))
            {
                return DragContentKind.Image;
            }

            if (data.GetDataPresent("UniformResourceLocatorW") ||
                data.GetDataPresent("UniformResourceLocator"))
            {
                return DragContentKind.Url;
            }

            if (data.GetDataPresent(DataFormats.UnicodeText) ||
                data.GetDataPresent(DataFormats.Text))
            {
                var text = (data.GetData(DataFormats.UnicodeText) ?? data.GetData(DataFormats.Text)) as string;
                return IsHttpUrl(text) ? DragContentKind.Url : DragContentKind.Text;
            }
        }
        catch
        {
            return DragContentKind.Unsupported;
        }

        return DragContentKind.Unsupported;
    }

    public static bool IsHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        return (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
               Uri.TryCreate(trimmed, UriKind.Absolute, out _);
    }

    private static int GetUnicodeTextApproximateLength()
    {
        if (!OpenClipboard(IntPtr.Zero)) return -1;
        try
        {
            IntPtr handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero) return 0;
            ulong bytes = GlobalSize(handle).ToUInt64();
            if (bytes <= 2) return 0;
            return (int)Math.Min(int.MaxValue, (bytes - 2) / 2);
        }
        finally
        {
            CloseClipboard();
        }
    }
}
