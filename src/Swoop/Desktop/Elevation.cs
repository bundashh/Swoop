using System.Runtime.InteropServices;

namespace Swoop.Desktop;

/// <summary>
/// Windows (UIPI) silently drops input sent to a window of a higher integrity level, typically one run as administrator,
/// while SendInput still reports success. This only detects that, so it can be said; there is no way around it here.
/// </summary>
public static class Elevation
{
    static readonly Lazy<int?> Own = new(() => Level((uint)Environment.ProcessId));

    /// <summary>Unknown levels never block: a wrong refusal would be worse than the old silence.</summary>
    public static bool Above(int? own, int? target) => own is { } mine && target is { } theirs && theirs > mine;

    public static bool IsAbove(nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out uint pid) != 0 && Above(Own.Value, Level(pid));

    public static string Message(string window) =>
        $"'{window}' runs as administrator, so Windows drops Swoop's input. Do not retry; tell the owner.";

    /// <summary>The name of the window that input would go to, if Windows would drop it; else null.</summary>
    /// <param name="at">A screen point for the mouse; null for the keyboard, which goes to the foreground window.</param>
    internal static string? Blocker(Point? at)
    {
        nint window = at is { } p ? WindowFromPoint(new NativePoint { X = p.X, Y = p.Y }) : GetForegroundWindow();
        if (window != 0 && GetAncestor(window, 2) is var root && root != 0) window = root;
        if (!IsAbove(window)) return null;
        var buffer = new char[80];
        int length = InternalGetWindowText(window, buffer, buffer.Length); // never waits on the other process
        return length > 0 ? new string(buffer, 0, length) : "this window";
    }

    /// <summary>Mandatory integrity level (0x2000 medium, 0x3000 high); null when it cannot be told.</summary>
    public static int? Level(uint pid)
    {
        nint process = OpenProcess(0x1000, false, pid); // QUERY_LIMITED_INFORMATION
        if (process == 0) return null;
        nint token = 0, buffer = 0;
        try
        {
            // Refused the token of a process we could open: it is another, more privileged, security context.
            if (!OpenProcessToken(process, 0x8, out token)) return Marshal.GetLastPInvokeError() == 5 ? int.MaxValue : null;
            buffer = Marshal.AllocHGlobal(256);
            if (!GetTokenInformation(token, 25, buffer, 256, out _)) return null; // TokenIntegrityLevel
            nint sid = Marshal.ReadIntPtr(buffer);
            int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            return Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
        }
        finally
        {
            if (buffer != 0) Marshal.FreeHGlobal(buffer);
            if (token != 0) CloseHandle(token);
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")] static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int InternalGetWindowText(nint window, [Out] char[] text, int max);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(nint token, int kind, nint info, int length, out int needed);
    [DllImport("advapi32.dll")] static extern nint GetSidSubAuthority(nint sid, int index);
    [DllImport("advapi32.dll")] static extern nint GetSidSubAuthorityCount(nint sid);
}
