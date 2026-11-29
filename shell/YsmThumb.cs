// YSM 模型管理器：檔案總管 .ysm 縮圖外掛（IThumbnailProvider）
//
// 不讀取、不解密 .ysm 內容：只用和管理器相同的方式計算檔案特徵碼
// （SHA-1（檔案大小 + 前 256 KB + 最後 64 KB）前 20 碼），
// 再到同一資料夾的 thumbs.tsv（由管理器產生：特徵碼<TAB>縮圖路徑）查出管理器已經做好的縮圖。
//
// 編譯（Windows 內建 .NET Framework 4）：
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:library /r:System.Drawing.dll /out:YsmThumb.dll YsmThumb.cs
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

[assembly: AssemblyTitle("YSM Model Manager thumbnail provider")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: ComVisible(false)]

namespace YsmThumb
{
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f")]
    public interface IInitializeWithStream
    {
        [PreserveSig] int Initialize(IStream pstream, uint grfMode);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("e357fccd-a995-4576-b01f-234630154e96")]
    public interface IThumbnailProvider
    {
        [PreserveSig] int GetThumbnail(uint cx, out IntPtr phbmp, out uint pdwAlpha);
    }

    [ComVisible(true), Guid("A22102A4-A5CE-4A27-8D08-EA964B5D32A9"), ClassInterface(ClassInterfaceType.None)]
    public class YsmThumbProvider : IInitializeWithStream, IThumbnailProvider
    {
        const int S_OK = 0;
        const int E_FAIL = unchecked((int)0x80004005);
        const int E_ALREADY_INITIALIZED = unchecked((int)0x8007139F);
        const uint WTSAT_ARGB = 2;

        IStream stream;

        public int Initialize(IStream pstream, uint grfMode)
        {
            if (stream != null) return E_ALREADY_INITIALIZED;
            stream = pstream;
            return S_OK;
        }

        public int GetThumbnail(uint cx, out IntPtr phbmp, out uint pdwAlpha)
        {
            phbmp = IntPtr.Zero;
            pdwAlpha = 0;
            try
            {
                if (stream == null || cx == 0) return E_FAIL;
                string png = Index.Lookup(ContentKey(stream));
                if (png == null) return E_FAIL;  // 沒有縮圖：檔案總管會顯示一般圖示
                using (Bitmap src = LoadBitmap(png))
                {
                    phbmp = ToHBitmap(src, (int)cx);
                }
                if (phbmp == IntPtr.Zero) return E_FAIL;
                pdwAlpha = WTSAT_ARGB;
                return S_OK;
            }
            catch
            {
                return E_FAIL;
            }
            finally
            {
                if (stream != null)
                {
                    Marshal.ReleaseComObject(stream);
                    stream = null;
                }
            }
        }

        // ---- 特徵碼：與 manager_app.py 的 content_key() 相同 ----
        static string ContentKey(IStream s)
        {
            System.Runtime.InteropServices.ComTypes.STATSTG st;
            s.Stat(out st, 1 /* STATFLAG_NONAME */);
            long size = st.cbSize;
            using (SHA1 sha = SHA1.Create())
            {
                byte[] sz = Encoding.ASCII.GetBytes(size.ToString());
                sha.TransformBlock(sz, 0, sz.Length, null, 0);
                Seek(s, 0, 0 /* STREAM_SEEK_SET */);
                byte[] head = ReadUpTo(s, 256 * 1024);
                sha.TransformBlock(head, 0, head.Length, null, 0);
                if (size > 320 * 1024)
                {
                    Seek(s, -64 * 1024, 2 /* STREAM_SEEK_END */);
                    byte[] tail = ReadUpTo(s, 64 * 1024);
                    sha.TransformBlock(tail, 0, tail.Length, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                StringBuilder sb = new StringBuilder();
                foreach (byte b in sha.Hash) sb.Append(b.ToString("x2"));
                return sb.ToString().Substring(0, 20);
            }
        }

        static void Seek(IStream s, long offset, int origin)
        {
            s.Seek(offset, origin, IntPtr.Zero);
        }

        static byte[] ReadUpTo(IStream s, int count)
        {
            byte[] buf = new byte[count];
            int total = 0;
            IntPtr pRead = Marshal.AllocCoTaskMem(4);
            try
            {
                while (total < count)
                {
                    byte[] chunk = new byte[count - total];
                    s.Read(chunk, chunk.Length, pRead);
                    int n = Marshal.ReadInt32(pRead);
                    if (n <= 0) break;
                    Buffer.BlockCopy(chunk, 0, buf, total, n);
                    total += n;
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(pRead);
            }
            if (total == count) return buf;
            byte[] r = new byte[total];
            Buffer.BlockCopy(buf, 0, r, 0, total);
            return r;
        }

        // ---- 圖片 ----
        static Bitmap LoadBitmap(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            using (MemoryStream ms = new MemoryStream(data))
            using (Image img = Image.FromStream(ms))
            {
                return new Bitmap(img);  // 複製一份，不鎖住檔案
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);

        // 縮放到 cx×cx 以內，輸出 32 位元、預乘 alpha 的 DIB（檔案總管會自行加上透明背景）
        static IntPtr ToHBitmap(Bitmap src, int cx)
        {
            double scale = Math.Min((double)cx / src.Width, (double)cx / src.Height);
            int w = Math.Max(1, (int)Math.Round(src.Width * scale));
            int h = Math.Max(1, (int)Math.Round(src.Height * scale));
            using (Bitmap dst = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(dst))
                {
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY);  // 邊緣不要出現半透明框
                        g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                BITMAPINFOHEADER bi = new BITMAPINFOHEADER();
                bi.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bi.biWidth = w;
                bi.biHeight = -h;  // 由上而下
                bi.biPlanes = 1;
                bi.biBitCount = 32;
                IntPtr bits;
                IntPtr hbmp = CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
                if (hbmp == IntPtr.Zero) return IntPtr.Zero;
                BitmapData bd = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    byte[] row = new byte[w * 4];
                    for (int y = 0; y < h; y++)
                    {
                        Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), row, 0, row.Length);
                        Marshal.Copy(row, 0, new IntPtr(bits.ToInt64() + (long)y * w * 4), row.Length);
                    }
                }
                finally
                {
                    dst.UnlockBits(bd);
                }
                return hbmp;
            }
        }
    }

    // thumbs.tsv：特徵碼<TAB>縮圖完整路徑（UTF-8），檔案有變動才重新讀取
    static class Index
    {
        static readonly object Gate = new object();
        static Dictionary<string, string> map = new Dictionary<string, string>();
        static DateTime stamp = DateTime.MinValue;

        public static string Lookup(string key)
        {
            string path = Path.Combine(Path.GetDirectoryName(typeof(Index).Assembly.Location), "thumbs.tsv");
            lock (Gate)
            {
                DateTime t = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (t != stamp)
                {
                    Dictionary<string, string> m = new Dictionary<string, string>();
                    if (t != DateTime.MinValue)
                    {
                        foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                        {
                            int i = line.IndexOf('\t');
                            if (i > 0) m[line.Substring(0, i)] = line.Substring(i + 1);
                        }
                    }
                    map = m;
                    stamp = t;
                }
                string p;
                return map.TryGetValue(key, out p) && File.Exists(p) ? p : null;
            }
        }
    }
}
