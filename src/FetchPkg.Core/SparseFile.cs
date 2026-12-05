using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FetchPkg.Core;

/// <summary>
/// Requests sparse storage for the output file.
///
/// On Windows an NTFS file must be marked sparse explicitly through
/// <c>FSCTL_SET_SPARSE</c>; otherwise setting the logical length eagerly
/// allocates (zero-fills) the whole file.
///
/// On Linux and macOS the common file systems (ext4, Btrfs, XFS, APFS, …)
/// create sparse files automatically: extending a file with SetLength and then
/// writing only some ranges leaves the untouched ranges as holes that are not
/// backed by physical blocks. No system call is required, so the cross-platform
/// path simply reports success.
/// </summary>
internal static class SparseFile
{
    private const uint FsctlSetSparse = 0x000900C4;

    public static bool TryEnable(SafeFileHandle handle, out string? error)
    {
        error = null;

        if (!OperatingSystem.IsWindows())
        {
            // Sparse allocation is the default behaviour of the file systems used
            // on Linux and macOS, so there is nothing to toggle here.
            return true;
        }

        if (DeviceIoControl(
                handle,
                FsctlSetSparse,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero))
        {
            return true;
        }

        error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
