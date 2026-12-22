using System.Runtime.InteropServices;

namespace MmdAvatar.Graphics;

public readonly record struct DecodedImage(int Width, int Height, byte[] RgbaPixels);

/// <summary>
/// Zero-dependency Windows texture decoder supporting PNG, JPG, BMP, GIF, TIFF (via GDI+),
/// TGA (uncompressed &amp; RLE 24/32-bit), DDS (uncompressed + DXT1/DXT3/DXT5),
/// and procedural MMD shared toon ramps (toon01..toon10).
/// </summary>
public static unsafe class TextureLoader
{
    private static readonly object GdiLock = new();
    private static nuint gdiToken;
    private static bool gdiInitialized;

    public static DecodedImage CreateSolid(byte r, byte g, byte b, byte a) =>
        new(1, 1, [r, g, b, a]);

    public static DecodedImage CreateSharedToon(int index)
    {
        // Generate authentic vertical 1x32 MMD toon ramp (top = lit, bottom = shadow)
        const int h = 32;
        var rgba = new byte[h * 4];
        // Slight tint variation across toon01..toon10
        (float sr, float sg, float sb, float threshold, float softness) = index switch
        {
            0 => (0.78f, 0.78f, 0.82f, 0.50f, 0.14f),
            1 => (0.86f, 0.76f, 0.74f, 0.48f, 0.12f), // warm skin toon
            2 => (0.70f, 0.72f, 0.80f, 0.52f, 0.10f),
            3 => (0.62f, 0.64f, 0.72f, 0.50f, 0.08f),
            4 => (0.80f, 0.72f, 0.76f, 0.45f, 0.15f),
            _ => (0.74f, 0.74f, 0.79f, 0.50f, 0.12f),
        };

        for (int y = 0; y < h; y++)
        {
            // y=0 is top (halfLambert=1.0 lit), y=h-1 is bottom (halfLambert=0.0 shadow)
            float lit = 1f - y / (float)(h - 1);
            float t = SmoothStep(threshold - softness, threshold + softness, lit);
            rgba[y * 4 + 0] = (byte)Math.Clamp((sr + (1f - sr) * t) * 255f, 0f, 255f);
            rgba[y * 4 + 1] = (byte)Math.Clamp((sg + (1f - sg) * t) * 255f, 0f, 255f);
            rgba[y * 4 + 2] = (byte)Math.Clamp((sb + (1f - sb) * t) * 255f, 0f, 255f);
            rgba[y * 4 + 3] = 255;
        }
        return new DecodedImage(1, h, rgba);
    }

    public static DecodedImage LoadFile(string path)
    {
        if (!File.Exists(path))
            return CreateSolid(255, 255, 255, 255);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".tga")
            return DecodeTga(File.ReadAllBytes(path));
        if (ext == ".dds")
            return DecodeDds(File.ReadAllBytes(path));

        // PNG, JPG, BMP, GIF, TIFF, SPA/SPH (which are usually BMP/PNG/JPG in MMD!)
        try
        {
            return DecodeWithGdiPlus(path);
        }
        catch
        {
            // Some .spa/.sph files are actually TGA under a different extension
            var raw = File.ReadAllBytes(path);
            if (raw.Length >= 18)
            {
                try { return DecodeTga(raw); } catch { }
            }
            return CreateSolid(255, 255, 255, 255);
        }
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(1e-5f, e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // ---------------- GDI+ PNG/JPG/BMP/GIF/TIFF Decoder ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpRect { public int X, Y, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpBitmapData
    {
        public uint Width;
        public uint Height;
        public int Stride;
        public int PixelFormat;
        public nint Scan0;
        public nuint Reserved;
    }

    private const int PixelFormat32bppArgb = 0x26200A;

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out nuint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    private static extern int GdipCreateBitmapFromFile(string filename, out nint bitmap);
    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus.dll")]
    private static extern int GdipBitmapLockBits(nint bitmap, ref GpRect rect, uint flags, int format, out GpBitmapData lockedData);
    [DllImport("gdiplus.dll")]
    private static extern int GdipBitmapUnlockBits(nint bitmap, ref GpBitmapData lockedData);
    [DllImport("gdiplus.dll")]
    private static extern int GdipDisposeImage(nint image);

    private static void EnsureGdiPlus()
    {
        lock (GdiLock)
        {
            if (gdiInitialized) return;
            var input = new GdiplusStartupInput { GdiplusVersion = 1 };
            int st = GdiplusStartup(out gdiToken, ref input, 0);
            if (st != 0) throw new InvalidOperationException($"GdiplusStartup failed: {st}");
            gdiInitialized = true;
        }
    }

    private static DecodedImage DecodeWithGdiPlus(string path)
    {
        EnsureGdiPlus();
        nint bmp = 0;
        int st = GdipCreateBitmapFromFile(path, out bmp);
        if (st != 0 || bmp == 0)
            throw new InvalidDataException($"GDI+ failed to open image: {path} (status={st})");

        try
        {
            GdipGetImageWidth(bmp, out uint w);
            GdipGetImageHeight(bmp, out uint h);
            if (w == 0 || h == 0 || w > 8192 || h > 8192)
                throw new InvalidDataException($"Invalid image dimensions {w}x{h}");

            var rect = new GpRect { X = 0, Y = 0, Width = (int)w, Height = (int)h };
            st = GdipBitmapLockBits(bmp, ref rect, 1 /* Read */, PixelFormat32bppArgb, out var data);
            if (st != 0) throw new InvalidDataException($"GdipBitmapLockBits failed: {st}");

            try
            {
                var rgba = new byte[w * h * 4];
                byte* srcBase = (byte*)data.Scan0;
                for (int y = 0; y < (int)h; y++)
                {
                    byte* srcRow = srcBase + y * data.Stride;
                    int dstOff = y * (int)w * 4;
                    for (int x = 0; x < (int)w; x++)
                    {
                        // GDI+ 32bppARGB is BGRA in memory on little-endian
                        rgba[dstOff + x * 4 + 0] = srcRow[x * 4 + 2]; // R
                        rgba[dstOff + x * 4 + 1] = srcRow[x * 4 + 1]; // G
                        rgba[dstOff + x * 4 + 2] = srcRow[x * 4 + 0]; // B
                        rgba[dstOff + x * 4 + 3] = srcRow[x * 4 + 3]; // A
                    }
                }
                return new DecodedImage((int)w, (int)h, rgba);
            }
            finally
            {
                GdipBitmapUnlockBits(bmp, ref data);
            }
        }
        finally
        {
            GdipDisposeImage(bmp);
        }
    }

    // ---------------- Pure C# TGA Decoder (Uncompressed & RLE, 24/32-bit) ----------------

    public static DecodedImage DecodeTga(byte[] data)
    {
        if (data.Length < 18) throw new InvalidDataException("TGA too small.");
        byte idLen = data[0];
        byte imageType = data[2];
        int width = data[12] | (data[13] << 8);
        int height = data[14] | (data[15] << 8);
        byte bpp = data[16];
        byte desc = data[17];
        bool topDown = (desc & 0x20) != 0;

        if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || (bpp != 24 && bpp != 32 && bpp != 8))
            throw new InvalidDataException($"Unsupported TGA format: {width}x{height} {bpp}bpp type={imageType}");

        int bytesPerPixel = bpp / 8;
        int pos = 18 + idLen;
        int totalPixels = width * height;
        var rgba = new byte[totalPixels * 4];

        void WritePixel(int pixelIdx, int srcOffset)
        {
            int x = pixelIdx % width;
            int y = pixelIdx / width;
            int dy = topDown ? y : (height - 1 - y);
            int dst = (dy * width + x) * 4;
            if (bytesPerPixel == 1)
            {
                byte v = data[srcOffset];
                rgba[dst] = rgba[dst + 1] = rgba[dst + 2] = v;
                rgba[dst + 3] = 255;
            }
            else
            {
                rgba[dst + 0] = data[srcOffset + 2];
                rgba[dst + 1] = data[srcOffset + 1];
                rgba[dst + 2] = data[srcOffset + 0];
                rgba[dst + 3] = bytesPerPixel == 4 ? data[srcOffset + 3] : (byte)255;
            }
        }

        if (imageType is 2 or 3)
        {
            for (int p = 0; p < totalPixels && pos + bytesPerPixel <= data.Length; p++)
            {
                WritePixel(p, pos);
                pos += bytesPerPixel;
            }
        }
        else if (imageType is 10 or 11)
        {
            int p = 0;
            while (p < totalPixels && pos < data.Length)
            {
                byte header = data[pos++];
                int count = (header & 0x7F) + 1;
                if ((header & 0x80) != 0)
                {
                    if (pos + bytesPerPixel > data.Length) break;
                    for (int k = 0; k < count && p < totalPixels; k++)
                        WritePixel(p++, pos);
                    pos += bytesPerPixel;
                }
                else
                {
                    for (int k = 0; k < count && p < totalPixels && pos + bytesPerPixel <= data.Length; k++)
                    {
                        WritePixel(p++, pos);
                        pos += bytesPerPixel;
                    }
                }
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported TGA image type: {imageType}");
        }

        return new DecodedImage(width, height, rgba);
    }

    // ---------------- Pure C# DDS Decoder (RGBA8 / DXT1 / DXT3 / DXT5) ----------------

    public static DecodedImage DecodeDds(byte[] data)
    {
        if (data.Length < 128 || data[0] != 'D' || data[1] != 'D' || data[2] != 'S' || data[3] != ' ')
            throw new InvalidDataException("Invalid DDS header.");

        int height = BitConverter.ToInt32(data, 12);
        int width = BitConverter.ToInt32(data, 16);
        uint pfFlags = BitConverter.ToUInt32(data, 80);
        uint fourCc = BitConverter.ToUInt32(data, 84);
        int bitCount = BitConverter.ToInt32(data, 88);

        if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
            throw new InvalidDataException($"Invalid DDS size {width}x{height}");

        var rgba = new byte[width * height * 4];
        int src = 128;

        if ((pfFlags & 0x4) != 0) // DDPF_FOURCC
        {
            const uint dxt1 = 0x31545844;
            const uint dxt3 = 0x33545844;
            const uint dxt5 = 0x35545844;
            if (fourCc is dxt1 or dxt3 or dxt5)
            {
                DecodeBcn(data, src, width, height, fourCc == dxt1 ? 1 : fourCc == dxt3 ? 3 : 5, rgba);
                return new DecodedImage(width, height, rgba);
            }
            return CreateSolid(255, 255, 255, 255);
        }

        // Uncompressed 32-bit BGRA/RGBA
        if (bitCount == 32 && src + width * height * 4 <= data.Length)
        {
            uint rMask = BitConverter.ToUInt32(data, 92);
            bool bgra = rMask == 0x00FF0000;
            for (int i = 0; i < width * height; i++)
            {
                int o = src + i * 4;
                int d = i * 4;
                rgba[d + 0] = bgra ? data[o + 2] : data[o + 0];
                rgba[d + 1] = data[o + 1];
                rgba[d + 2] = bgra ? data[o + 0] : data[o + 2];
                rgba[d + 3] = data[o + 3];
            }
            return new DecodedImage(width, height, rgba);
        }

        return CreateSolid(255, 255, 255, 255);
    }

    private static void DecodeBcn(byte[] data, int offset, int width, int height, int mode, byte[] rgba)
    {
        int bw = (width + 3) / 4;
        int bh = (height + 3) / 4;
        int blockSize = mode == 1 ? 8 : 16;

        Span<byte> cR = stackalloc byte[4];
        Span<byte> cG = stackalloc byte[4];
        Span<byte> cB = stackalloc byte[4];
        Span<byte> cA = stackalloc byte[4];
        Span<byte> aLut = stackalloc byte[8];

        for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            int pos = offset + (by * bw + bx) * blockSize;
            if (pos + blockSize > data.Length) return;

            int colorPos = mode == 1 ? pos : pos + 8;
            ushort c0 = BitConverter.ToUInt16(data, colorPos);
            ushort c1 = BitConverter.ToUInt16(data, colorPos + 2);
            uint bits = BitConverter.ToUInt32(data, colorPos + 4);

            Rgb565(c0, out cR[0], out cG[0], out cB[0]);
            Rgb565(c1, out cR[1], out cG[1], out cB[1]);
            cA[0] = cA[1] = cA[2] = 255;

            if (c0 > c1 || mode != 1)
            {
                cR[2] = (byte)((2 * cR[0] + cR[1]) / 3);
                cG[2] = (byte)((2 * cG[0] + cG[1]) / 3);
                cB[2] = (byte)((2 * cB[0] + cB[1]) / 3);
                cR[3] = (byte)((cR[0] + 2 * cR[1]) / 3);
                cG[3] = (byte)((cG[0] + 2 * cG[1]) / 3);
                cB[3] = (byte)((cB[0] + 2 * cB[1]) / 3);
                cA[3] = 255;
            }
            else
            {
                cR[2] = (byte)((cR[0] + cR[1]) / 2);
                cG[2] = (byte)((cG[0] + cG[1]) / 2);
                cB[2] = (byte)((cB[0] + cB[1]) / 2);
                cR[3] = cG[3] = cB[3] = 0;
                cA[3] = 0;
            }

            ulong alphaBits = 0;
            if (mode == 5)
            {
                aLut[0] = data[pos];
                aLut[1] = data[pos + 1];
                if (aLut[0] > aLut[1])
                {
                    for (int k = 1; k <= 6; k++)
                        aLut[k + 1] = (byte)(((7 - k) * aLut[0] + k * aLut[1]) / 7);
                }
                else
                {
                    for (int k = 1; k <= 4; k++)
                        aLut[k + 1] = (byte)(((5 - k) * aLut[0] + k * aLut[1]) / 5);
                    aLut[6] = 0;
                    aLut[7] = 255;
                }
                for (int k = 0; k < 6; k++)
                    alphaBits |= (ulong)data[pos + 2 + k] << (8 * k);
            }

            for (int py = 0; py < 4; py++)
            for (int px = 0; px < 4; px++)
            {
                int x = bx * 4 + px;
                int y = by * 4 + py;
                if (x >= width || y >= height) continue;

                int pidx = py * 4 + px;
                int ci = (int)((bits >> (pidx * 2)) & 3);
                byte a = cA[ci];
                if (mode == 3)
                {
                    byte nib = data[pos + (pidx >> 1)];
                    int v4 = (pidx & 1) == 0 ? (nib & 0xF) : (nib >> 4);
                    a = (byte)(v4 * 17);
                }
                else if (mode == 5)
                {
                    int ai = (int)((alphaBits >> (pidx * 3)) & 7);
                    a = aLut[ai];
                }

                int dst = (y * width + x) * 4;
                rgba[dst + 0] = cR[ci];
                rgba[dst + 1] = cG[ci];
                rgba[dst + 2] = cB[ci];
                rgba[dst + 3] = a;
            }
        }
    }

    private static void Rgb565(ushort c, out byte r, out byte g, out byte b)
    {
        r = (byte)(((c >> 11) & 0x1F) * 255 / 31);
        g = (byte)(((c >> 5) & 0x3F) * 255 / 63);
        b = (byte)((c & 0x1F) * 255 / 31);
    }
}
