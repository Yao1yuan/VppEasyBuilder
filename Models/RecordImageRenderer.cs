using System;
using System.Drawing;
using System.Windows.Forms;
using Cognex.VisionPro;
using Cognex.VisionPro.Display;

namespace VppEasyBuilder
{
    /// <summary>
    /// Renders an ICogRecord (the image PLUS its graphic subrecords) to a flat bitmap using a
    /// headless, off-screen CogRecordDisplay. This is how we get the annotated picture
    /// (blob boundaries, caliper marks, fixtures, …) that <see cref="ICogImage.ToBitmap"/>
    /// alone does NOT include — the raw image and the overlay graphics are stored separately
    /// in the record tree, and only a display control composites them.
    /// </summary>
    public sealed class RecordImageRenderer : IDisposable
    {
        private Form _host;
        private CogRecordDisplay _display;

        private void EnsureControl()
        {
            if (_display != null) return;

            _display = new CogRecordDisplay { Dock = DockStyle.Fill };
            _host = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000), // park well off any screen
                Size = new Size(320, 320)
            };
            _host.Controls.Add(_display);

            // CreateContentBitmap requires the control to be in a valid ActiveX state,
            // i.e. its window handle must exist. Showing the (off-screen) host realizes it.
            _host.Show();
        }

        /// <summary>
        /// Returns a standalone bitmap of the record's image WITH graphics annotations.
        /// Caller owns the returned bitmap and must dispose it. Throws if rendering fails.
        /// </summary>
        public Bitmap RenderAnnotated(ICogRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            EnsureControl();

            _display.Record = record;
            _display.Fit(true);
            Application.DoEvents(); // let the display lay out / attach graphics

            // Image mode = full unscaled image with graphics clipped at the image bounds.
            // contentRect / bitmapSize are ignored in this mode, so pass null / 0.
            using (Image rendered = _display.CreateContentBitmap(CogDisplayContentBitmapConstants.Image, null, 0))
            {
                return new Bitmap(rendered);
            }
        }

        public void Dispose()
        {
            try { _display?.Dispose(); } catch { }
            try { _host?.Dispose(); } catch { }
            _display = null;
            _host = null;
        }
    }
}
