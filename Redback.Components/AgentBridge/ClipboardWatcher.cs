using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Redback.Components.AgentBridge
{
    /// <summary>
    /// Listens for clipboard changes through a hidden message-only window (no polling).
    /// Must be created and disposed on the UI thread. Raises <see cref="TextCopied"/> with the new text,
    /// after a short debounce (apps often write the clipboard in several steps).
    /// </summary>
    internal sealed class ClipboardWatcher : NativeWindow, IDisposable
    {
        const int WM_CLIPBOARDUPDATE = 0x031D;
        static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        readonly Timer _debounce = new Timer { Interval = 200 };
        bool _disposed;

        public event Action<string> TextCopied;

        public ClipboardWatcher()
        {
            CreateHandle(new CreateParams { Parent = HWND_MESSAGE });
            if (!AddClipboardFormatListener(Handle))
                throw new InvalidOperationException("Could not listen for clipboard changes (error " + Marshal.GetLastWin32Error() + ").");
            _debounce.Tick += (s, e) => { _debounce.Stop(); Raise(); };
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                _debounce.Stop();
                _debounce.Start();
            }
            base.WndProc(ref m);
        }

        void Raise()
        {
            string text = null;
            // The clipboard can be locked for a moment by the app that just wrote it.
            for (int i = 0; i < 5 && text == null; i++)
            {
                try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); else return; }
                catch { System.Threading.Thread.Sleep(40); }
            }
            if (!string.IsNullOrEmpty(text)) TextCopied?.Invoke(text);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _debounce.Stop();
            _debounce.Dispose();
            try { RemoveClipboardFormatListener(Handle); } catch { }
            DestroyHandle();
        }
    }
}
