using System;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;

namespace AndroidSyncControl.UI.Controls
{
    /// <summary>
    /// Pure WPF HwndHost container for embedding the native SDL2 scrcpy window.
    /// Eliminates WindowsFormsHost 200x100 DefaultSize clipping, DPI drift, and airspace repaint bugs.
    /// </summary>
    public sealed class ScrcpyHwndHost : HwndHost
    {
        private IntPtr _hostHwnd = IntPtr.Zero;
        private IntPtr _scrcpyHwnd = IntPtr.Zero;
        private int _lastWidth;
        private int _lastHeight;

        public IntPtr ScrcpyHwnd => _scrcpyHwnd;
        public string? LastAttachError { get; private set; }

        public event Action<int, int>? HostResized;

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            _hostHwnd = CreateWindowEx(
                0,
                "static",
                string.Empty,
                WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                0, 0, 1, 1,
                hwndParent.Handle,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);

            if (_scrcpyHwnd != IntPtr.Zero)
            {
                AttachInternal(_scrcpyHwnd);
            }

            return new HandleRef(this, _hostHwnd);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            _scrcpyHwnd = IntPtr.Zero;
            if (hwnd.Handle != IntPtr.Zero)
            {
                DestroyWindow(hwnd.Handle);
            }
            _hostHwnd = IntPtr.Zero;
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);

            // Win32 child sizes are physical pixels; WPF bounding boxes are DIPs.
            if (!GetClientRect(_hostHwnd, out RECT client)) return;
            int w = client.Right - client.Left;
            int h = client.Bottom - client.Top;
            if (w <= 0 || h <= 0) return;

            bool sizeChanged = w != _lastWidth || h != _lastHeight;
            _lastWidth = w;
            _lastHeight = h;

            if (_scrcpyHwnd != IntPtr.Zero)
            {
                ResizeChild(_scrcpyHwnd, w, h);
            }

            if (sizeChanged) HostResized?.Invoke(w, h);
        }

        public bool AttachScrcpy(IntPtr scrcpyHwnd)
        {
            if (scrcpyHwnd == IntPtr.Zero) return false;
            _scrcpyHwnd = scrcpyHwnd;

            if (_hostHwnd != IntPtr.Zero)
            {
                return AttachInternal(scrcpyHwnd);
            }

            return true;
        }

        public void SyncSize()
        {
            if (_scrcpyHwnd == IntPtr.Zero || _hostHwnd == IntPtr.Zero) return;

            if (GetClientRect(_hostHwnd, out RECT rc))
            {
                int w = rc.Right - rc.Left;
                int h = rc.Bottom - rc.Top;
                if (w > 10 && h > 10)
                {
                    ResizeChild(_scrcpyHwnd, w, h);
                    return;
                }
            }

            if (_lastWidth > 10 && _lastHeight > 10)
            {
                ResizeChild(_scrcpyHwnd, _lastWidth, _lastHeight);
            }
        }

        private bool AttachInternal(IntPtr scrcpyHwnd)
        {
            LastAttachError = null;
            try
            {
                int style = GetWindowLong(scrcpyHwnd, GWL_STYLE);
                style = (style & ~(unchecked((int)0x80000000) | 0x00C00000 | 0x00040000 | 0x00020000 | 0x00010000 | 0x00080000))
                        | WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS;
                SetWindowLong(scrcpyHwnd, GWL_STYLE, style);

                int exStyle = GetWindowLong(scrcpyHwnd, GWL_EXSTYLE);
                exStyle &= ~(0x00000001 | 0x00000100 | 0x00000200 | 0x00020000);
                SetWindowLong(scrcpyHwnd, GWL_EXSTYLE, exStyle);

                // SDL and WPF can run under different DPI awareness contexts.
                // Switch only for the cross-process reparent call, then restore WPF's context.
                IntPtr oldDpiContext = IntPtr.Zero;
                try
                {
                    IntPtr childDpiContext = GetWindowDpiAwarenessContext(scrcpyHwnd);
                    if (childDpiContext != IntPtr.Zero)
                        oldDpiContext = SetThreadDpiAwarenessContext(childDpiContext);

                    SetLastError(0);
                    SetParent(scrcpyHwnd, _hostHwnd);
                    if (GetParent(scrcpyHwnd) != _hostHwnd)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not embed scrcpy window");
                }
                finally
                {
                    if (oldDpiContext != IntPtr.Zero)
                        SetThreadDpiAwarenessContext(oldDpiContext);
                }
                SetWindowPos(scrcpyHwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

                ShowWindowAsync(scrcpyHwnd, SW_SHOWNOACTIVATE);
                SyncSize();
                return true;
            }
            catch (Exception ex)
            {
                _scrcpyHwnd = IntPtr.Zero;
                LastAttachError = ex.Message;
                System.Diagnostics.Trace.WriteLine($"Scrcpy HWND embed failed: {ex}");
                return false;
            }
        }

        private static void ResizeChild(IntPtr childHwnd, int width, int height)
        {
            SetWindowPos(childHwnd, IntPtr.Zero, 0, 0, width, height,
                SWP_NOZORDER | SWP_NOACTIVATE);
        }

        #region Win32 P/Invoke

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_CHILD = 0x40000000;
        private const int WS_VISIBLE = 0x10000000;
        private const int WS_CLIPCHILDREN = 0x02000000;
        private const int WS_CLIPSIBLINGS = 0x04000000;
        private const int SW_SHOWNOACTIVATE = 4;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_ASYNCWINDOWPOS = 0x4000;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll", EntryPoint = "CreateWindowEx", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            int dwExStyle, string lpszClassName, string lpszWindowName, int style,
            int x, int y, int width, int height,
            IntPtr hwndParent, IntPtr hMenu, IntPtr hInst, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint dwErrCode);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        #endregion
    }
}

