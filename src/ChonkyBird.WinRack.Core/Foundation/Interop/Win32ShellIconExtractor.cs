using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ChonkyBird.WinRack.Core.Foundation.Interop;

/// <summary>
/// Pure managed BGRA32 icon bitmap payload extracted from a Windows executable or shell item.
/// </summary>
/// <param name="Width">Icon width in pixels.</param>
/// <param name="Height">Icon height in pixels.</param>
/// <param name="Bgra32Pixels">Top-down BGRA32 pixel buffer (<c>Width * Height * 4</c> bytes).</param>
public sealed record ExtractedIcon(int Width, int Height, byte[] Bgra32Pixels);

/// <summary>
/// Extracts Shell icons into pure managed BGRA32 pixel buffers without GDI/USER handle leaks or UI dependencies.
/// </summary>
public static partial class Win32ShellIconExtractor
{
    private const uint ShgfiIcon = 0x00000100u;
    private const uint ShgfiLargeIcon = 0x00000000u;
    private const uint ShgfiSmallIcon = 0x00000001u;
    private const uint CoinitApartmentThreaded = 0x2u;
    private const uint CoinitDisableOle1Dde = 0x4u;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int MaxIconDimension = 1024;
    private const uint BiRgb = 0u;
    private const uint DibRgbColors = 0u;

    /// <summary>
    /// Attempts to extract the Shell icon associated with <paramref name="filePath"/> as a BGRA32 buffer.
    /// </summary>
    /// <param name="filePath">Target file or directory path.</param>
    /// <param name="smallIcon">When <see langword="true"/>, requests the small Shell icon variant.</param>
    /// <returns>The extracted BGRA32 icon payload, or <see langword="null"/> if extraction failed.</returns>
    public static ExtractedIcon? TryExtractIcon(string filePath, bool smallIcon = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return null;
        }

        var coInitHr = CoInitializeEx(0, CoinitApartmentThreaded | CoinitDisableOle1Dde);
        var shouldUninitialize = coInitHr is 0 or 1;
        if (coInitHr < 0 && coInitHr != RpcEChangedMode)
        {
            return null;
        }

        try
        {
            return ExtractIconCore(fullPath, smallIcon);
        }
        finally
        {
            if (shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }

    private static ExtractedIcon? ExtractIconCore(string fullPath, bool smallIcon)
    {
        var shfiByteCount = nint.Size + sizeof(int) + sizeof(uint) + (260 * sizeof(char)) + (80 * sizeof(char));
        var shfiBuffer = new byte[shfiByteCount];
        var flags = ShgfiIcon | (smallIcon ? ShgfiSmallIcon : ShgfiLargeIcon);

        if (SHGetFileInfoW(fullPath, 0, shfiBuffer, (uint)shfiBuffer.Length, flags) == 0)
        {
            return null;
        }

        var rawIconHandle = nint.Size == 8
            ? (nint)BinaryPrimitives.ReadInt64LittleEndian(shfiBuffer)
            : BinaryPrimitives.ReadInt32LittleEndian(shfiBuffer);
        if (rawIconHandle == 0)
        {
            return null;
        }

        using var iconHandle = new SafeIconHandle(rawIconHandle);
        if (!GetIconInfo(iconHandle, out var iconInfo))
        {
            return null;
        }

        using var maskHandle = new SafeGdiObjectHandle(iconInfo.HbmMask);
        using var colorHandle = new SafeGdiObjectHandle(iconInfo.HbmColor);

        var hasColor = !colorHandle.IsInvalid;
        var dimensionSource = hasColor ? colorHandle : maskHandle;
        if (dimensionSource.IsInvalid)
        {
            return null;
        }

        if (!TryGetBitmapDimensions(dimensionSource, out var width, out var rawHeight))
        {
            return null;
        }

        var height = hasColor ? rawHeight : rawHeight / 2;
        if (width <= 0 || height <= 0 || width > MaxIconDimension || height > MaxIconDimension)
        {
            return null;
        }

        using var screenDc = new SafeScreenDcHandle(GetDC(0));
        if (screenDc.IsInvalid)
        {
            return null;
        }

        if (!hasColor)
        {
            return ExtractMonochromeIconPixels(screenDc, maskHandle, width, height);
        }

        var colorPixels = ReadTopDownBgra32(screenDc, colorHandle, width, height);
        if (colorPixels is null)
        {
            return null;
        }

        if (!HasAnyNonZeroAlpha(colorPixels) && !maskHandle.IsInvalid)
        {
            var maskPixels = ReadTopDownBgra32(screenDc, maskHandle, width, height);
            if (maskPixels is not null)
            {
                ApplyMaskAlphaFallback(colorPixels, maskPixels);
            }
        }

        return new ExtractedIcon(width, height, colorPixels);
    }

    private static bool TryGetBitmapDimensions(SafeGdiObjectHandle bitmapHandle, out int width, out int height)
    {
        var readBytes = GetObjectW(bitmapHandle, Marshal.SizeOf<GdiBitmap>(), out var bitmap);
        width = bitmap.BmWidth;
        height = Math.Abs(bitmap.BmHeight);
        return readBytes > 0;
    }

    private static byte[]? ReadTopDownBgra32(SafeScreenDcHandle screenDc, SafeGdiObjectHandle bitmapHandle, int width, int height)
    {
        var buffer = new byte[checked(width * height * 4)];
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = BiRgb,
            },
        };

        var copiedRows = GetDIBits(screenDc, bitmapHandle, 0, (uint)height, buffer, ref info, DibRgbColors);
        return copiedRows == 0 ? null : buffer;
    }

    private static ExtractedIcon? ExtractMonochromeIconPixels(SafeScreenDcHandle screenDc, SafeGdiObjectHandle maskHandle, int width, int height)
    {
        var doubleHeightMask = ReadTopDownBgra32(screenDc, maskHandle, width, height * 2);
        if (doubleHeightMask is null)
        {
            return null;
        }

        var rowBytes = width * 4;
        var halfOffset = height * rowBytes;
        var output = new byte[halfOffset];

        for (var i = 0; i < halfOffset; i += 4)
        {
            var andIsWhite = doubleHeightMask[i] != 0;
            var xorIsWhite = doubleHeightMask[halfOffset + i] != 0;

            if (andIsWhite && !xorIsWhite)
            {
                continue;
            }

            var channel = xorIsWhite ? (byte)255 : (byte)0;
            output[i] = channel;
            output[i + 1] = channel;
            output[i + 2] = channel;
            output[i + 3] = 255;
        }

        return new ExtractedIcon(width, height, output);
    }

    private static bool HasAnyNonZeroAlpha(byte[] bgraPixels)
    {
        for (var i = 3; i < bgraPixels.Length; i += 4)
        {
            if (bgraPixels[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyMaskAlphaFallback(byte[] colorPixels, byte[] maskPixels)
    {
        var length = Math.Min(colorPixels.Length, maskPixels.Length);
        for (var i = 0; i < length; i += 4)
        {
            var isTransparent = maskPixels[i] != 0 && maskPixels[i + 1] != 0 && maskPixels[i + 2] != 0;
            colorPixels[i + 3] = isTransparent ? (byte)0 : (byte)255;
        }
    }

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nuint SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        [In, Out] byte[] psfi,
        uint cbFileInfo,
        uint uFlags);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetIconInfo(SafeIconHandle hIcon, out IconInfo piconinfo);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hWnd);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hWnd, nint hDc);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    private static partial int GetObjectW(SafeGdiObjectHandle hObject, int c, out GdiBitmap pv);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(
        SafeScreenDcHandle hdc,
        SafeGdiObjectHandle hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BitmapInfo lpbmi,
        uint usage);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint hObject);

    private sealed class SafeIconHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeIconHandle(nint existingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => DestroyIcon(handle);
    }

    private sealed class SafeGdiObjectHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeGdiObjectHandle(nint existingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => DeleteObject(handle);
    }

    private sealed class SafeScreenDcHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeScreenDcHandle(nint existingHandle)
            : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle() => ReleaseDC(0, handle) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int FIcon;
        public uint XHotspot;
        public uint YHotspot;
        public nint HbmMask;
        public nint HbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiBitmap
    {
        public int BmType;
        public int BmWidth;
        public int BmHeight;
        public int BmWidthBytes;
        public ushort BmPlanes;
        public ushort BmBitsPixel;
        public nint BmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }
}
