using System;
using System.Runtime.InteropServices;

namespace Kasir.Avalonia.Infrastructure;

// What a second copy of the program says before it exits (see SingleInstanceGuard). Shown before
// the user interface exists, so it is the system's own message box on Windows and the error
// output elsewhere. The first copy may be hung with no window in sight, so the notice also says
// what to do about it.
public static class AlreadyRunningNotice
{
    public const string Message =
        "Program kasir sudah terbuka.\n\n" +
        "Kalau jendelanya tidak terlihat, tunggu 10 detik lalu buka lagi.\n" +
        "Kalau tetap begini, matikan lalu nyalakan ulang komputer.";

    // MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND
    private const uint BoxType = 0x00000000 | 0x00000040 | 0x00010000;

    internal static void Show()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                MessageBoxW(IntPtr.Zero, Message, "Kasir", BoxType);
                return;
            }
        }
        catch
        {
            // Falls back to the error output below: the message must never be what stops the exit.
        }
        Console.Error.WriteLine(Message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
