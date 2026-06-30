using System;
using System.Runtime.InteropServices;
using System.Text;

namespace LiveWallpaper.Core.Utils
{
    public static class WorkerWManager
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr windowHandle, uint Msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string className, string windowTitle);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        public static IntPtr GetWallpaperHost()
        {
            IntPtr progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero)
                SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

            IntPtr defViewParent = IntPtr.Zero;
            EnumWindows((hwnd, lParam) =>
            {
                if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                {
                    defViewParent = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (defViewParent != IntPtr.Zero)
            {
                var sb = new StringBuilder(256);
                GetClassName(defViewParent, sb, sb.Capacity);
                if (sb.ToString() == "WorkerW")
                {
                    IntPtr sibling = FindWindowEx(IntPtr.Zero, defViewParent, "WorkerW", null);
                    if (sibling != IntPtr.Zero)
                        return sibling;
                }
                return defViewParent;
            }

            return progman;
        }
    }
}
