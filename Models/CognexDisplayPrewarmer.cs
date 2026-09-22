using System;
using System.Drawing;
using System.Windows.Forms;
using Cognex.VisionPro;
using Cognex.VisionPro.Display;

namespace VppEasyBuilder
{
    /// <summary>
    /// Warms up the Cognex display COM subsystem once, at startup, in a guarded context.
    ///
    /// Symptom this fixes: on the FIRST launch of the app the embedded Cognex editor fails to show
    /// the image and throws a COMException (0x80004005) deep in the display's grey-colormap init —
    ///   CogDisplay.GetImage8GreyColorMap → ColormapRecalculateSet → ColorMapFromString
    ///   → CogToolEditControlBaseV2.RecordsDisplay_RecordChange
    /// — but after restarting the app it works every time. That's the classic cold-start signature
    /// of the display ActiveX/OCX: its colormap subsystem isn't initialized until something first
    /// drives it through an 8-bit grey image, and on the very first process that init races / fails.
    ///
    /// Because that failure surfaces from a WinForms WndProc callback (a combo SelectionChange), it
    /// bypasses our try/catch around the editor and — in a Debug build, where WinForms marks WndProc
    /// exceptions "debuggable" and does NOT route them to Application.ThreadException — tears down the
    /// whole app with the unhandled-exception dialog.
    ///
    /// So we trigger that exact cold path ourselves here: realize an off-screen CogDisplay, feed it a
    /// tiny 8-bit grey image, and force the colormap to compute — all swallowed. After this the shared
    /// COM display subsystem is warm, so the editor's first real RecordChange takes the warm path.
    /// </summary>
    public static class CognexDisplayPrewarmer
    {
        private static bool _done;

        /// <summary>Idempotent; must be called on the UI thread (creates and shows a WinForms control).</summary>
        public static void Prewarm(Action<string> log = null)
        {
            if (_done) return;
            _done = true;

            Form host = null;
            CogDisplay display = null;
            try
            {
                display = new CogDisplay { Dock = DockStyle.Fill };
                host = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(-32000, -32000), // park well off any screen
                    Size = new Size(64, 64)
                };
                host.Controls.Add(display);
                host.Show(); // realizes the ActiveX window handle (required before it will render)

                // A small 8-bit grey image drives exactly the GetImage8GreyColorMap path that fails
                // cold. Two passes: if the first internal colormap attempt throws, the retry lands on
                // the now-initialized subsystem.
                var img = new CogImage8Grey(64, 64);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        display.Image = img;
                        display.Fit(true);
                        Application.DoEvents(); // let the OCX paint / compute its colormap
                    }
                    catch
                    {
                        // expected on the cold attempt — swallow and let the loop retry
                    }
                }

                log?.Invoke("[System] Cognex display subsystem pre-warmed.");
            }
            catch (Exception ex)
            {
                // Never fatal: if pre-warm fails, the editor will simply hit the cold path itself.
                log?.Invoke($"[System] Display pre-warm skipped ({ex.GetType().Name}: {ex.Message}).");
            }
            finally
            {
                try { display?.Dispose(); } catch { }
                try { host?.Dispose(); } catch { }
            }
        }
    }
}
