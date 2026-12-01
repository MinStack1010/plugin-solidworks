using System;
using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using PluginSynode.Synode;

namespace PluginSynode
{
    /// <summary>
    /// Small modal progress dialog (label, progress bar, Cancel) that runs a work delegate on a background thread,
    /// so the SolidWorks window keeps repainting while the add-in waits for the browser login or uploads.
    /// The work must not call the SolidWorks API. Its exception (or OperationCanceledException) is rethrown
    /// on the calling (UI) thread.
    /// </summary>
    internal sealed class ProgressForm : Form
    {
        private readonly Label _label;
        private readonly SynodeProgressBar _bar;
        private readonly Button _cancelButton;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly object _sync = new object();
        private string _message;
        private int _percent = -1;
        private bool _finished;

        private ProgressForm(string title, string message)
        {
            _message = message;
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 140);
            Font = SystemFonts.MessageBoxFont;

            _label = new Label { Left = 12, Top = 12, Width = 416, Height = 54, Text = message, AutoEllipsis = true };
            _bar = new SynodeProgressBar { Left = 12, Top = 72, Width = 416, Height = 20 };
            _cancelButton = new Button { Text = "Cancel", Width = 90, Height = 28, Left = 338, Top = 102 };
            _cancelButton.Click += (sender, e) => RequestCancel();
            CancelButton = _cancelButton;
            Controls.Add(_label);
            Controls.Add(_bar);
            Controls.Add(_cancelButton);

            _timer = new System.Windows.Forms.Timer { Interval = 100 };
            _timer.Tick += (sender, e) => UpdateStatus();
        }

        /// <summary>Runs <paramref name="work"/> on a background thread while a modal progress dialog is shown.</summary>
        public static T Run<T>(IWin32Window owner, string title, string message, Func<ProgressCallback, CancellationToken, T> work)
        {
            using (var form = new ProgressForm(title, message))
            {
                T result = default(T);
                Exception error = null;
                ProgressCallback progress = (percent, text) =>
                {
                    lock (form._sync)
                    {
                        form._percent = percent;
                        if (text != null)
                        {
                            form._message = text;
                        }
                    }
                };
                var thread = new Thread(() =>
                {
                    try
                    {
                        result = work(progress, form._cancel.Token);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }
                    finally
                    {
                        lock (form._sync)
                        {
                            form._finished = true;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "SynodeWorker"
                };
                thread.SetApartmentState(ApartmentState.MTA);
                form.Shown += (sender, e) =>
                {
                    thread.Start();
                    form._timer.Start();
                };
                if (owner != null)
                {
                    form.ShowDialog(owner);
                }
                else
                {
                    form.ShowDialog();
                }
                form._timer.Stop();
                thread.Join();
                if (error != null)
                {
                    ExceptionDispatchInfo.Capture(error).Throw();
                }
                return result;
            }
        }

        public static void Run(IWin32Window owner, string title, string message, Action<ProgressCallback, CancellationToken> work)
        {
            Run<object>(owner, title, message, (progress, cancel) =>
            {
                work(progress, cancel);
                return null;
            });
        }

        /// <summary>
        /// Runs <paramref name="solidWorksStep"/> on the calling (SolidWorks) thread - it may call the SolidWorks API,
        /// e.g. the GLB export - and then <paramref name="work"/> on a background thread, behind one progress dialog.
        /// The dialog runs on its own UI thread, so its animation keeps moving while the SolidWorks thread is busy;
        /// the SolidWorks window is disabled meanwhile (as for a modal dialog). Cancel during the SolidWorks step takes
        /// effect when the step returns (a COM export cannot be interrupted). <paramref name="doneMessage"/> is shown
        /// briefly at 100% after a successful run.
        /// </summary>
        public static T RunStaged<T>(IWin32Window owner, string title, string message, string doneMessage,
            Action<ProgressCallback, CancellationToken> solidWorksStep, Func<ProgressCallback, CancellationToken, T> work)
        {
            IntPtr ownerHandle = owner != null ? owner.Handle : IntPtr.Zero;
            ProgressForm form = null;
            Exception formError = null;
            using (var shown = new ManualResetEvent(false))
            using (var closed = new ManualResetEvent(false))
            {
                var uiThread = new Thread(() =>
                {
                    try
                    {
                        form = new ProgressForm(title, message);
                        // No cross-thread owner (it would make this thread wait for the busy SolidWorks thread):
                        // the dialog stays on top and is centred on the SolidWorks window instead.
                        form.TopMost = true;
                        form.StartPosition = FormStartPosition.Manual;
                        form.Location = CenteredOn(ownerHandle, form.Size);
                        form.Shown += (sender, e) =>
                        {
                            form._timer.Start();
                            shown.Set();
                        };
                        form.ShowDialog();
                        form.Dispose(); // on the thread that created it
                    }
                    catch (Exception ex)
                    {
                        formError = ex;
                    }
                    finally
                    {
                        shown.Set();
                        closed.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "SynodeProgress"
                };
                uiThread.SetApartmentState(ApartmentState.STA);
                uiThread.Start();
                shown.WaitOne(10000);
                if (form == null || formError != null)
                {
                    throw new InvalidOperationException("The progress dialog could not be shown.", formError);
                }

                ProgressCallback progress = form.Report;
                CancellationToken cancel = form._cancel.Token;
                bool ownerWasDisabled = ownerHandle != IntPtr.Zero && EnableWindow(ownerHandle, false);
                try
                {
                    solidWorksStep(progress, cancel);
                    cancel.ThrowIfCancellationRequested();

                    T result = default(T);
                    Exception error = null;
                    using (var done = new ManualResetEvent(false))
                    {
                        var worker = new Thread(() =>
                        {
                            try
                            {
                                result = work(progress, cancel);
                            }
                            catch (Exception ex)
                            {
                                error = ex;
                            }
                            finally
                            {
                                done.Set();
                            }
                        })
                        {
                            IsBackground = true,
                            Name = "SynodeWorker"
                        };
                        worker.SetApartmentState(ApartmentState.MTA);
                        worker.Start();
                        // Keep the (disabled) SolidWorks window painting while the worker runs.
                        while (!done.WaitOne(20))
                        {
                            Application.DoEvents();
                        }
                    }
                    if (error != null)
                    {
                        ExceptionDispatchInfo.Capture(error).Throw();
                    }
                    if (!string.IsNullOrEmpty(doneMessage))
                    {
                        progress(100, doneMessage);
                        DateTime until = DateTime.UtcNow.AddMilliseconds(900);
                        while (DateTime.UtcNow < until)
                        {
                            Application.DoEvents();
                            Thread.Sleep(20);
                        }
                    }
                    return result;
                }
                finally
                {
                    lock (form._sync)
                    {
                        form._finished = true; // the dialog's timer closes it
                    }
                    closed.WaitOne(5000);
                    if (ownerHandle != IntPtr.Zero && !ownerWasDisabled)
                    {
                        EnableWindow(ownerHandle, true);
                        SetForegroundWindow(ownerHandle);
                    }
                }
            }
        }

        private void Report(int percent, string text)
        {
            lock (_sync)
            {
                _percent = percent;
                if (text != null && !_cancel.IsCancellationRequested)
                {
                    _message = text;
                }
            }
        }

        private static Point CenteredOn(IntPtr ownerHandle, Size size)
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            RECT rect;
            if (ownerHandle != IntPtr.Zero && GetWindowRect(ownerHandle, out rect) && rect.Right > rect.Left)
            {
                area = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            }
            var location = new Point(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2);
            Rectangle screen = Screen.FromRectangle(area).WorkingArea;
            location.X = Math.Max(screen.Left, Math.Min(location.X, screen.Right - size.Width));
            location.Y = Math.Max(screen.Top, Math.Min(location.Y, screen.Bottom - size.Height));
            return location;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnableWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private void RequestCancel()
        {
            if (!_cancel.IsCancellationRequested)
            {
                _cancel.Cancel();
                _cancelButton.Enabled = false;
                lock (_sync)
                {
                    _message = "Cancelling...";
                }
                UpdateStatus();
            }
        }

        private void UpdateStatus()
        {
            string message;
            int percent;
            bool finished;
            lock (_sync)
            {
                message = _message;
                percent = _percent;
                finished = _finished;
            }
            if (finished)
            {
                _timer.Stop();
                DialogResult = DialogResult.OK; // closes the modal dialog
                return;
            }
            if (_label.Text != message)
            {
                _label.Text = message;
            }
            _bar.Value = percent; // negative = marquee
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            bool finished;
            lock (_sync)
            {
                finished = _finished;
            }
            if (!finished)
            {
                // Closing the window (X / Esc) cancels the work; the dialog closes when the worker has stopped.
                e.Cancel = true;
                RequestCancel();
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _cancel.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
