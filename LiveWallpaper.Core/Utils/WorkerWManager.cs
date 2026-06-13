using System;
using System.Runtime.InteropServices;
using System.Text;

namespace LiveWallpaper.Core.Utils
{
    public static class WorkerWManager
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(IntPtr windowHandle, uint Msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string className, string windowTitle);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        public enum WindowMode { Progman, WorkerW, Unknown }

        public static (IntPtr parent, IntPtr defView, WindowMode mode) FindDesktopHost()
        {
            // First ensure WorkerW is spawned by sending message to Progman
            IntPtr progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero)
            {
                SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
            }

            // Strategy 1: Progman (most common on older/unmodified Windows)
            if (progman != IntPtr.Zero)
            {
                IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero)
                    return (progman, defView, WindowMode.Progman);
            }

            // Strategy 2: WorkerW (alternative layout, modern Windows)
            IntPtr workerW = IntPtr.Zero;
            EnumWindows((hwnd, lParam) =>
            {
                IntPtr defView = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero)
                {
                    workerW = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (workerW != IntPtr.Zero)
            {
                IntPtr defView = FindWindowEx(workerW, IntPtr.Zero, "SHELLDLL_DefView", null);
                // The window to attach to is often the sibling WorkerW behind the icons WorkerW
                IntPtr siblingWorkerW = FindWindowEx(IntPtr.Zero, workerW, "WorkerW", null);
                
                if (siblingWorkerW != IntPtr.Zero)
                    return (siblingWorkerW, defView, WindowMode.WorkerW);
                else
                    return (workerW, defView, WindowMode.WorkerW);
            }

            return (IntPtr.Zero, IntPtr.Zero, WindowMode.Unknown);
        }
    }
}
