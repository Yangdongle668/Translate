using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Translate
{
    internal sealed class ClipboardMonitor
    {
        private const int ClipboardUpdateMessage = 0x031D;
        private const string OwnCopyFormat = "Translate.CopiedText";
        private const string ExcludedFormat = "ExcludeClipboardContentFromMonitorProcessing";

        private readonly Window window;
        private readonly Action<string> onText;
        private readonly DispatcherTimer readTimer;
        private HwndSource host;
        private uint lastSequence;
        private int readAttempts;

        internal ClipboardMonitor(Window window, Action<string> onText)
        {
            this.window = window;
            this.onText = onText;
            readTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(80)
            };
            readTimer.Tick += ReadClipboard;
        }

        internal bool SetEnabled(bool enabled)
        {
            if (!enabled)
            {
                Stop();
                return true;
            }
            if (host != null) return true;

            var source = PresentationSource.FromVisual(window) as HwndSource;
            if (source == null || !AddClipboardFormatListener(source.Handle)) return false;

            host = source;
            IgnoreCurrent();
            host.AddHook(OnWindowMessage);
            return true;
        }

        internal void IgnoreCurrent()
        {
            readTimer.Stop();
            if (host != null) lastSequence = GetClipboardSequenceNumber();
        }

        internal static void MarkOwnCopy(IDataObject data)
        {
            data.SetData(OwnCopyFormat, "1");
        }

        internal static void CopyText(string text)
        {
            var data = new DataObject(DataFormats.UnicodeText, text);
            MarkOwnCopy(data);
            Clipboard.SetDataObject(data, true);
        }

        private IntPtr OnWindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == ClipboardUpdateMessage && host != null && GetClipboardSequenceNumber() != lastSequence)
            {
                readAttempts = 0;
                readTimer.Stop();
                readTimer.Start();
            }
            return IntPtr.Zero;
        }

        private void ReadClipboard(object sender, EventArgs args)
        {
            readTimer.Stop();
            if (host == null) return;

            var sequence = GetClipboardSequenceNumber();
            if (sequence == lastSequence) return;

            string text;
            try
            {
                var data = Clipboard.GetDataObject();
                text = data == null || data.GetDataPresent(OwnCopyFormat, false) || data.GetDataPresent(ExcludedFormat, false)
                    ? null
                    : data.GetData(DataFormats.UnicodeText, false) as string
                        ?? data.GetData(DataFormats.Text, false) as string;
            }
            catch (ExternalException)
            {
                if (++readAttempts < 4) readTimer.Start();
                return;
            }

            if (host == null || sequence == lastSequence) return;

            // Clipboard owners can provide data lazily. Read again if the sequence changed.
            if (GetClipboardSequenceNumber() != sequence)
            {
                readAttempts = 0;
                readTimer.Start();
                return;
            }
            lastSequence = sequence;
            if (!string.IsNullOrWhiteSpace(text)) onText(text);
        }

        internal void Stop()
        {
            readTimer.Stop();
            if (host == null) return;

            var source = host;
            host = null;
            if (source.Handle != IntPtr.Zero) RemoveClipboardFormatListener(source.Handle);
            source.RemoveHook(OnWindowMessage);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AddClipboardFormatListener(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveClipboardFormatListener(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();
    }
}
