using System.Runtime.InteropServices;

namespace Politer.Core.Office;

internal static partial class ComHelper
{
    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void CLSIDFromProgID(string progId, out Guid clsid);

    [DllImport("oleaut32.dll", PreserveSig = false)]
    private static extern void GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    /// <summary>Replacement for Marshal.GetActiveObject (removed in .NET Core).</summary>
    public static object? TryGetActiveObject(string progId)
    {
        try
        {
            CLSIDFromProgID(progId, out var clsid);
            GetActiveObject(ref clsid, IntPtr.Zero, out var obj);
            return obj;
        }
        catch (COMException) { return null; }
    }

    private const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001);
    private const int RPC_E_SERVERCALL_RETRYLATER = unchecked((int)0x8001010A);

    /// <summary>Retries a COM call while the Office app reports it is busy.</summary>
    public static T Retry<T>(Func<T> call, int attempts = 10)
    {
        for (int i = 0; ; i++)
        {
            try { return call(); }
            catch (COMException ex) when (i < attempts && (ex.HResult == RPC_E_CALL_REJECTED || ex.HResult == RPC_E_SERVERCALL_RETRYLATER))
            {
                Thread.Sleep(100);
            }
        }
    }
}
