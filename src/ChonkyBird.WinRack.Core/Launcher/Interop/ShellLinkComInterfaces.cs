using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace ChonkyBird.WinRack.Core.Launcher.Interop;

/// <summary>
/// Native Windows <c>SHELL_LINK_DATA_FLAGS</c> controlling shell link tracking, environment blocks, and MSI bindings.
/// </summary>
[Flags]
public enum ShellLinkDataOptions
{
    /// <summary>
    /// Default option state (<c>0</c>).
    /// </summary>
    None = 0x00000000,

    /// <summary>
    /// Link was saved with an item ID list (<c>SLDF_HAS_ID_LIST</c>).
    /// </summary>
    HasIdList = 0x00000001,

    /// <summary>
    /// Link was saved with distributed tracking info (<c>SLDF_HAS_LINK_INFO</c>).
    /// </summary>
    HasLinkInfo = 0x00000002,

    /// <summary>
    /// Disables storing <c>LinkInfo</c> volume/path tracking data (<c>SLDF_FORCE_NO_LINKINFO</c>).
    /// </summary>
    ForceNoLinkInfo = 0x00000100,

    /// <summary>
    /// Link contains an <c>EXP_SZ_LINK</c> expandable environment string block (<c>SLDF_HAS_EXP_SZ</c>).
    /// </summary>
    HasExpSz = 0x00000200,

    /// <summary>
    /// Link represents an MSI advertised Darwin descriptor (<c>SLDF_HAS_DARWINID</c>).
    /// </summary>
    HasDarwinId = 0x00001000,

    /// <summary>
    /// Link contains an <c>EXP_SZ_LINK</c> expandable icon path block (<c>SLDF_HAS_EXP_ICON_SZ</c>).
    /// </summary>
    HasExpIconSz = 0x00004000,

    /// <summary>
    /// Disables object ID distributed link tracking (<c>SLDF_FORCE_NO_LINKTRACK</c>).
    /// </summary>
    ForceNoLinkTrack = 0x00040000,

    /// <summary>
    /// Disables Shell link path tracking so NTFS junctions (such as Scoop <c>current</c>) are preserved verbatim (<c>SLDF_DISABLE_LINK_PATH_TRACKING</c>).
    /// </summary>
    DisableLinkPathTracking = 0x00100000,

    /// <summary>
    /// Combined WinRack tracking-suppression mask preserving Scoop <c>current</c> NTFS junctions across package upgrades.
    /// </summary>
    WinRackPreservedJunction = ForceNoLinkInfo | ForceNoLinkTrack | DisableLinkPathTracking,
}

internal static class ShellLinkConstants
{
    public const int MaxPathChars = 260;
    public const int MaxBufferChars = 4096;
    public const int ExpSzLinkStructBytes = 4 + 4 + MaxPathChars + (MaxPathChars * sizeof(char));
    public const int ExpSzAnsiOffset = 8;
    public const int ExpSzUnicodeOffset = 8 + MaxPathChars;
    public const uint ExpSzLinkSignature = 0xA0000001u;
    public const uint ExpSzIconSignature = 0xA0000007u;
    public const uint SlgpRawPath = 0x0004u;
    public const uint StgmRead = 0x00000000u;
    public const uint ClsctxInprocServer = 0x1u;
    public const uint CoinitApartmentThreaded = 0x2u;
    public const uint CoinitDisableOle1Dde = 0x4u;
    public const uint SigdnDesktopAbsoluteParsing = 0x80028000u;
    public const int RpcEChangedMode = unchecked((int)0x80010106);

    public static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    public static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16)]
[Guid("000214F9-0000-0000-C000-000000000046")]
internal partial interface IShellLinkW
{
    [PreserveSig]
    int GetPath(nint pszFile, int cch, nint pfd, uint fFlags);

    [PreserveSig]
    int GetIDList(out nint ppidl);

    [PreserveSig]
    int SetIDList(nint pidl);

    [PreserveSig]
    int GetDescription(nint pszName, int cch);

    [PreserveSig]
    int SetDescription(string pszName);

    [PreserveSig]
    int GetWorkingDirectory(nint pszDir, int cch);

    [PreserveSig]
    int SetWorkingDirectory(string pszDir);

    [PreserveSig]
    int GetArguments(nint pszArgs, int cch);

    [PreserveSig]
    int SetArguments(string pszArgs);

    [PreserveSig]
    int GetHotkey(out ushort pwHotkey);

    [PreserveSig]
    int SetHotkey(ushort wHotkey);

    [PreserveSig]
    int GetShowCmd(out int piShowCmd);

    [PreserveSig]
    int SetShowCmd(int iShowCmd);

    [PreserveSig]
    int GetIconLocation(nint pszIconPath, int cch, out int piIcon);

    [PreserveSig]
    int SetIconLocation(string pszIconPath, int iIcon);

    [PreserveSig]
    int SetRelativePath(string pszPathRel, uint dwReserved);

    [PreserveSig]
    int Resolve(nint hwnd, uint fFlags);

    [PreserveSig]
    int SetPath(string pszFile);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16)]
[Guid("0000010B-0000-0000-C000-000000000046")]
internal partial interface IPersistFile
{
    [PreserveSig]
    int GetClassID(out Guid pClassID);

    [PreserveSig]
    int IsDirty();

    [PreserveSig]
    int Load(string pszFileName, uint dwMode);

    [PreserveSig]
    int Save(string? pszFileName, int fRemember);

    [PreserveSig]
    int SaveCompleted(string? pszFileName);

    [PreserveSig]
    int GetCurFile(out nint ppszFileName);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("45E2B4AE-B1C3-11D0-B92F-00A0C90312E1")]
internal partial interface IShellLinkDataList
{
    [PreserveSig]
    int AddDataBlock(nint pDataBlock);

    [PreserveSig]
    int CopyDataBlock(uint dwSig, out nint ppDataBlock);

    [PreserveSig]
    int RemoveDataBlock(uint dwSig);

    [PreserveSig]
    int GetFlags(out uint pdwFlags);

    [PreserveSig]
    int SetFlags(uint dwFlags);
}

internal static partial class ShellLinkNativeMethods
{
    internal static readonly StrategyBasedComWrappers ComWrappersInstance = new();

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32.dll")]
    internal static partial void CoTaskMemFree(nint pv);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial nint LocalFree(nint hMem);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Source-generated LibraryImport marshalling.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("shell32.dll")]
    internal static partial int SHGetNameFromIDList(nint pidl, uint sigdnName, out nint ppszName);
}
