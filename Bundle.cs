using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Windows.Forms;

namespace ClickyLocal;

// Clicky's engines (speech recognition, voice, built-in AI) travel inside ClickyLocal.exe as a payload appended to the file.
// The first launch unpacks it to %APPDATA%\ClickyLocal; later launches find everything in place and skip this.
public static class Bundle
{
    const string Magic = "CLKYPAY1";

    // Reads a slice of the exe as its own seekable stream.
    sealed class SliceStream : Stream
    {
        readonly Stream inner; readonly long start, length; long pos;
        public SliceStream(Stream inner, long start, long length) { this.inner = inner; this.start = start; this.length = length; }
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => pos; set => pos = value; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (pos >= length) return 0;
            inner.Position = start + pos;
            int n = inner.Read(buffer, offset, (int)Math.Min(count, length - pos));
            pos += n; return n;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            pos = origin == SeekOrigin.Begin ? offset : origin == SeekOrigin.Current ? pos + offset : length + offset;
            return pos;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static string Target => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal");

    // Returns false only if unpacking was needed and failed.
    public static bool EnsureUnpacked()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null || !File.Exists(exe)) return true;
            using var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 16) return true;
            var trailer = new byte[16];
            fs.Position = fs.Length - 16;
            fs.ReadExactly(trailer);
            if (System.Text.Encoding.ASCII.GetString(trailer, 8, 8) != Magic) return true; // a plain build with no payload
            long size = BitConverter.ToInt64(trailer, 0);
            long start = fs.Length - 16 - size;
            using var zip = new ZipArchive(new SliceStream(fs, start, size), ZipArchiveMode.Read);

            // Which files are missing or the wrong size?
            var todo = new System.Collections.Generic.List<ZipArchiveEntry>();
            long bytes = 0;
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/')) continue;
                var dest = Path.Combine(Target, e.FullName.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(dest) || new FileInfo(dest).Length != e.Length) { todo.Add(e); bytes += e.Length; }
            }
            if (todo.Count == 0) return true;

            using var form = new Form
            {
                Text = "Clicky", FormBorderStyle = FormBorderStyle.FixedToolWindow, StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(420, 90), TopMost = true, BackColor = Color.FromArgb(24, 24, 28), ForeColor = Color.White
            };
            var label = new Label { Left = 14, Top = 12, Width = 392, Height = 22, Text = "Setting up Clicky for the first time..." };
            var bar = new ProgressBar { Left = 14, Top = 42, Width = 392, Height = 20, Maximum = 1000 };
            form.Controls.Add(label); form.Controls.Add(bar);
            form.Show();

            long done = 0;
            var buffer = new byte[1 << 20];
            foreach (var e in todo)
            {
                var dest = Path.Combine(Target, e.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                label.Text = "Unpacking " + Path.GetFileName(dest) + "...";
                var tmp = dest + ".part";
                using (var src = e.Open())
                using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    int n;
                    while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        dst.Write(buffer, 0, n);
                        done += n;
                        bar.Value = (int)Math.Min(1000, done * 1000 / Math.Max(1, bytes));
                        Application.DoEvents();
                    }
                }
                File.Move(tmp, dest, true);
            }
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show("Clicky could not unpack its files: " + ex.Message, "Clicky", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }
}
