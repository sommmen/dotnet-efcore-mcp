using System.Runtime.InteropServices;

namespace DotnetEfCoreMcp.Server.Cli.Daemon;

internal static class NativeHandles
{
    private const int StandardInput = -10;
    private const int StandardOutput = -11;
    private const int StandardError = -12;
    private const uint InheritFlag = 1;

    /// <summary>On Windows a spawned child inherits every inheritable handle of its parent, including the pipe a caller reads
    /// this process's stdout through, so the daemon would keep that pipe open and the caller would never see end of output.
    /// The standard handles are made non-inheritable while the daemon is spawned.</summary>
    internal static IDisposable WithoutInheritableStandardHandles()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new Restore([]);
        }

        List<IntPtr> changed = [];
        foreach (var id in new[] { StandardInput, StandardOutput, StandardError })
        {
            var handle = GetStdHandle(id);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1) && GetHandleInformation(handle, out var flags) && (flags & InheritFlag) != 0 && SetHandleInformation(handle, InheritFlag, 0))
            {
                changed.Add(handle);
            }
        }

        return new Restore(changed);
    }

    private sealed class Restore(List<IntPtr> handles) : IDisposable
    {
        public void Dispose()
        {
            foreach (var handle in handles)
            {
                SetHandleInformation(handle, InheritFlag, InheritFlag);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(IntPtr handle, out uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
