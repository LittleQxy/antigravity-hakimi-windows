using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace HakimiDesktop
{
    internal static class Appearance
    {
        internal const string Owner = "HakimiDesktop-Windows-30d5f05e-1a73-48d0-9e9d-aa8e400ec99e";
        private const string Marker = ".hakimi-desktop-owner";
        private const int MaxBytes = 16 * 1024 * 1024;
        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HakimiDesktop", "Appearance");
        private static readonly string Current = Path.Combine(Folder, "launcher.ico");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int Shell_GetCachedImageIndexW(string path, int index, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void SHUpdateImageW(string path, int index, uint flags, int imageIndex);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void SHChangeNotify(int change, uint flags, string path, IntPtr unused);

        internal static Icon LoadIcon()
        {
            return LoadCurrentIcon(32);
        }

        private static Icon LoadCurrentIcon(int size)
        {
            try {
                RequireOwner(Folder);
                return ReadIcon(ReadFile(Current), size);
            } catch (Exception) {
                // Launching the desktop must still work when an icon or folder was removed.
                try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? (Icon)SystemIcons.Application.Clone(); }
                catch (Exception) { return (Icon)SystemIcons.Application.Clone(); }
            }
        }

        internal static bool Choose(IWin32Window owner)
        {
            try {
                using (OpenFileDialog dialog = new OpenFileDialog()) {
                    dialog.Title = "选择哈基米图标";
                    dialog.Filter = "图标和图片 (*.ico;*.png;*.jpg;*.jpeg)|*.ico;*.png;*.jpg;*.jpeg";
                    dialog.CheckFileExists = true;
                    dialog.Multiselect = false;
                    dialog.RestoreDirectory = true;
                    if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
                    byte[] file = ReadFile(dialog.FileName);
                    byte[] icon = String.Equals(Path.GetExtension(dialog.FileName), ".ico", StringComparison.OrdinalIgnoreCase)
                        ? file : MakeIcon(file);
                    return ConfirmAndSave(owner, icon, "使用新图标");
                }
            } catch (Exception error) {
                MessageBox.Show(owner, error.Message, "更换图标失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        internal static bool Restore(IWin32Window owner)
        {
            try {
                RequireOwner(Program.InstallDir);
                return ConfirmAndSave(owner, ReadFile(Path.Combine(Program.InstallDir, "hakimi.ico")), "还原默认图标");
            } catch (Exception error) {
                MessageBox.Show(owner, error.Message, "还原图标失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private static void PlainPath(string path)
        {
            for (string part = Path.GetFullPath(path); !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part)) {
                try {
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("路径含有重定向或链接：" + part);
                } catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        private static void RequireOwner(string directory)
        {
            string marker = Path.Combine(directory, Marker);
            PlainPath(marker);
            FileInfo info = new FileInfo(marker);
            if (!info.Exists || info.Length > 200 || File.ReadAllText(marker) != Owner)
                throw new IOException("外观文件夹或安装目录未通过所有权检查。请重新运行哈基米安装器。");
        }

        private static byte[] ReadFile(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(full)).DriveType == DriveType.Network)
                throw new IOException("请选择本机上的图标或图片。");
            PlainPath(path);
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (BinaryReader reader = new BinaryReader(file)) {
                if (file.Length == 0 || file.Length > MaxBytes) throw new InvalidDataException("请选择 16 MB 以内的非空图片。");
                int length = (int)file.Length;
                byte[] bytes = reader.ReadBytes(length);
                if (bytes.Length != length) throw new IOException("读取图片时文件发生了变化，请重试。");
                return bytes;
            }
        }

        private static Icon ReadIcon(byte[] bytes, int size)
        {
            if (bytes.Length < 22 || BitConverter.ToUInt16(bytes, 0) != 0 || BitConverter.ToUInt16(bytes, 2) != 1)
                throw new InvalidDataException("ICO 文件头无效。");
            int count = BitConverter.ToUInt16(bytes, 4);
            int header = 6 + 16 * count;
            if (count == 0 || count > 128 || header > bytes.Length) throw new InvalidDataException("ICO 图像目录无效。");
            for (int i = 0; i < count; i++) {
                int entry = 6 + 16 * i;
                uint length = BitConverter.ToUInt32(bytes, entry + 8), offset = BitConverter.ToUInt32(bytes, entry + 12);
                if (offset < header || length < 12 || (long)offset + length > bytes.Length)
                    throw new InvalidDataException("ICO 图像数据不完整。");
                int start = (int)offset;
                int width = bytes[entry] == 0 ? 256 : bytes[entry], height = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
                // Check dimensions in the payload as well as those in the ICO directory.
                if (bytes[start] == 137 && bytes[start + 1] == 80) {
                    if (length < 24 || BigEndian(bytes, start + 16) != width || BigEndian(bytes, start + 20) != height)
                        throw new InvalidDataException("ICO 内嵌 PNG 的尺寸无效。");
                } else {
                    uint dib = BitConverter.ToUInt32(bytes, start);
                    int w = dib == 12 ? BitConverter.ToUInt16(bytes, start + 4) : BitConverter.ToInt32(bytes, start + 4);
                    int h = dib == 12 ? BitConverter.ToUInt16(bytes, start + 6) : BitConverter.ToInt32(bytes, start + 8);
                    if (dib < 12 || dib > length || w != width || (long)Math.Abs((long)h) != 2 * height)
                        throw new InvalidDataException("ICO 位图尺寸无效。");
                }
            }
            using (MemoryStream stream = new MemoryStream(bytes, false))
            using (Icon icon = new Icon(stream, size, size)) { return (Icon)icon.Clone(); }
        }

        private static int BigEndian(byte[] bytes, int offset)
        {
            return bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3];
        }

        private static byte[] MakeIcon(byte[] bytes)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
            List<byte[]> frames = new List<byte[]>();
            using (MemoryStream input = new MemoryStream(bytes, false))
            using (Image source = Image.FromStream(input, false, false)) {
                if (source.RawFormat.Guid != ImageFormat.Png.Guid && source.RawFormat.Guid != ImageFormat.Jpeg.Guid)
                    throw new InvalidDataException("请选择 ICO、PNG 或 JPEG 图片。");
                if (source.Width > 8192 || source.Height > 8192 || (long)source.Width * source.Height > 32000000L)
                    throw new InvalidDataException("图片尺寸过大。请缩小到 8192 像素和 3200 万像素以内。");
                foreach (int size in sizes) {
                    double scale = (double)size / Math.Max(source.Width, source.Height);
                    int w = Math.Max(1, (int)Math.Round(source.Width * scale)), h = Math.Max(1, (int)Math.Round(source.Height * scale));
                    using (Bitmap frame = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                    using (MemoryStream png = new MemoryStream()) {
                        using (Graphics g = Graphics.FromImage(frame)) {
                            g.Clear(Color.Transparent);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(source, new Rectangle((size - w) / 2, (size - h) / 2, w, h), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
                        }
                        frame.Save(png, ImageFormat.Png);
                        frames.Add(png.ToArray());
                    }
                }
            }
            using (MemoryStream output = new MemoryStream())
            using (BinaryWriter writer = new BinaryWriter(output)) {
                writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
                int offset = 6 + sizes.Length * 16;
                for (int i = 0; i < sizes.Length; i++) {
                    byte dimension = (byte)(sizes[i] == 256 ? 0 : sizes[i]);
                    writer.Write(dimension); writer.Write(dimension); writer.Write((ushort)0);
                    writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(frames[i].Length); writer.Write(offset);
                    offset += frames[i].Length;
                }
                foreach (byte[] frame in frames) writer.Write(frame);
                return output.ToArray();
            }
        }

        private static bool ConfirmAndSave(IWin32Window owner, byte[] bytes, string action)
        {
            using (Icon before = LoadCurrentIcon(96))
            using (Icon after = ReadIcon(bytes, 96))
            using (Bitmap left = before.ToBitmap())
            using (Bitmap right = after.ToBitmap())
            using (Form preview = new Form()) {
                preview.Text = "哈基米图标预览";
                preview.StartPosition = FormStartPosition.CenterScreen;
                preview.FormBorderStyle = FormBorderStyle.FixedDialog;
                preview.MinimizeBox = preview.MaximizeBox = false;
                preview.ClientSize = new Size(340, 190);
                AddPreview(preview, 16, "当前图标", left);
                AddPreview(preview, 176, "新图标", right);
                Button apply = new Button { Text = action, Location = new Point(125, 149), Size = new Size(108, 28), DialogResult = DialogResult.OK };
                Button cancel = new Button { Text = "取消", Location = new Point(241, 149), Size = new Size(80, 28), DialogResult = DialogResult.Cancel };
                preview.Controls.Add(apply); preview.Controls.Add(cancel);
                preview.AcceptButton = apply; preview.CancelButton = cancel;
                if (preview.ShowDialog(owner) != DialogResult.OK) return false;
            }
            string mutexName;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                mutexName = "Global\\" + Owner + "-" + identity.User.Value;
            using (Mutex mutex = new Mutex(false, mutexName)) {
                bool held;
                try { held = mutex.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("哈基米正在维护，请稍后重试。");
                try {
                    RequireOwner(Folder);
                    PlainPath(Current);
                    string temp = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
                    try {
                        using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                            stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
                        }
                        if (File.Exists(Current)) File.Replace(temp, Current, null);
                        else File.Move(temp, Current);
                    } finally { if (File.Exists(temp)) File.Delete(temp); }
                } finally { mutex.ReleaseMutex(); }
            }
            NotifyExplorer();
            return true;
        }

        private static void AddPreview(Form dialog, int x, string title, Image image)
        {
            dialog.Controls.Add(new Label { Text = title, Location = new Point(x, 10), Size = new Size(146, 22), TextAlign = ContentAlignment.MiddleCenter });
            dialog.Controls.Add(new PictureBox { Image = image, Location = new Point(x, 35), Size = new Size(146, 104),
                SizeMode = PictureBoxSizeMode.CenterImage, BackColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle });
        }

        private static void NotifyExplorer()
        {
            try {
                int index = Shell_GetCachedImageIndexW(Current, 0, 0);
                if (index >= 0) SHUpdateImageW(Current, 0, 0, index);
            } catch (EntryPointNotFoundException) { }
            string menu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            foreach (string path in new string[] { Current, Path.Combine(menu, "哈基米.lnk"), Path.Combine(menu, "哈基米用量.lnk"),
                Path.Combine(menu, "哈基米维护.lnk"), Path.Combine(desktop, "哈基米.lnk") }) {
                if (File.Exists(path)) SHChangeNotify(0x2000, 0x5, path, IntPtr.Zero);
            }
        }
    }
}
