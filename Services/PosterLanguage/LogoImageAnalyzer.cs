using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using MediaBrowser.Model.Entities;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     Logo 前景文字色调。数值越大越亮，用于同语言优先级下的亮色优先比较。
    /// </summary>
    internal enum LogoTextTone {
        Unknown = 0,
        Dark = 1,
        Neutral = 2,
        Light = 3
    }

    internal sealed class LogoImageAnalysis {
        public static readonly LogoImageAnalysis None =
            new LogoImageAnalysis(LogoTextTone.Unknown, 0, null);

        public LogoImageAnalysis(LogoTextTone tone, double luminance, byte[] ocrBytes) {
            Tone = tone;
            Luminance = luminance;
            OcrBytes = ocrBytes;
        }

        /// <summary>前景文字的明暗归类。</summary>
        public LogoTextTone Tone { get; }

        /// <summary>前景文字的平均亮度（0 黑 ~ 1 白），未知时为 0。</summary>
        public double Luminance { get; }

        /// <summary>供 OCR 使用的图（透明底 Logo 会按文字明暗合成到黑/白对比底上）；不需要时为空。</summary>
        public byte[] OcrBytes { get; }
    }

    /// <summary>
    ///     解析 PNG Logo，估算前景文字是亮色（白色）还是深色（黑色），并为透明底 Logo 生成对比底 OCR 图。
    ///     不依赖 SkiaSharp；只支持标准 8 位非隔行 PNG（TMDB/TVDB/Emby 的 Logo 均为这种格式），其它格式返回 Unknown 并原样交给 OCR。
    /// </summary>
    internal static class LogoImageAnalyzer {
        private const int MaxPixels = 4_000_000;

        private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static bool IsLogoImageType(ImageType type) {
            return type == ImageType.Logo || type == ImageType.LogoLight || type == ImageType.LogoLightColor;
        }

        public static int ToneScore(LogoTextTone tone) {
            switch (tone) {
                case LogoTextTone.Light: return 3;
                case LogoTextTone.Neutral: return 2;
                case LogoTextTone.Dark: return 1;
                default: return 0;
            }
        }

        /// <summary>只把“明显更亮”视为升级：深色→中/亮、未知→亮、中→亮。</summary>
        public static bool IsBrighterTone(LogoTextTone candidate, LogoTextTone original) {
            if (candidate == original) return false;
            if (candidate == LogoTextTone.Light) return original != LogoTextTone.Light;
            if (candidate == LogoTextTone.Neutral)
                return original == LogoTextTone.Dark;
            return false;
        }

        public static LogoImageAnalysis Analyze(byte[] bytes, bool prepareOcrBytes) {
            if (bytes == null || bytes.Length < 8) return LogoImageAnalysis.None;
            try {
                if (!IsPng(bytes, out var width, out var height, out var colorType, out var rgba))
                    return LogoImageAnalysis.None;

                var totalPixels = width * height;
                if (totalPixels <= 0) return LogoImageAnalysis.None;

                var hasTransparency = colorType == 6 || colorType == 4 || colorType == 3;
                var transparentSamples = 0;
                var opaqueSamples = 0;
                double luminanceSum = 0;
                double weightSum = 0;
                var step = Math.Max(1, totalPixels / 200_000);

                if (hasTransparency) {
                    // 统计透明像素里实际可见的前景像素亮度（按 alpha 加权，避免边缘半透明阴影干扰）。
                    var sampled = 0;
                    for (var pixel = 0; pixel < totalPixels; pixel += step) {
                        sampled++;
                        var offset = pixel * 4;
                        var alpha = rgba[offset + 3];
                        if (alpha < 16) {
                            transparentSamples++;
                            continue;
                        }
                        if (alpha < 48) continue;
                        opaqueSamples++;
                        var lum = Luminance(rgba[offset], rgba[offset + 1], rgba[offset + 2]);
                        var weight = alpha / 255.0;
                        luminanceSum += lum * weight;
                        weightSum += weight;
                    }

                    var transparentRatio = sampled > 0 ? (double)transparentSamples / sampled : 0;
                    if (transparentRatio < 0.03 || opaqueSamples < Math.Max(8, sampled / 500))
                        return AnalyzeOpaque(rgba, width, height, step);
                }
                else {
                    return AnalyzeOpaque(rgba, width, height, step);
                }

                if (weightSum <= 0) return LogoImageAnalysis.None;
                var meanLuminance = luminanceSum / weightSum;
                var tone = ToneOf(meanLuminance);
                byte[] ocrBytes = null;
                if (prepareOcrBytes) {
                    // 透明底 Logo 在 sidecar 里默认会被合成到白底：
                    // 白色文字合成白底后就“消失”了（OCR 返回 unknown），因此这里按前景明暗换对比底。
                    var background = meanLuminance >= 0.5 ? (byte)0 : (byte)255;
                    ocrBytes = EncodeOpaquePng(rgba, width, height, background);
                }
                return new LogoImageAnalysis(tone, meanLuminance, ocrBytes);
            }
            catch {
                return LogoImageAnalysis.None;
            }
        }

        private static LogoImageAnalysis AnalyzeOpaque(byte[] rgba, int width, int height, int step) {
            var totalPixels = width * height;
            // 不透明图：用四周边缘估算底色，再把与底色差异明显的像素视为文字前景。
            double borderSum = 0;
            var borderCount = 0;
            var borderStepX = Math.Max(1, width / 128);
            var borderStepY = Math.Max(1, height / 64);
            for (var x = 0; x < width; x += borderStepX) {
                borderSum += PixelLuminance(rgba, x);
                borderSum += PixelLuminance(rgba, (height - 1) * width + x);
                borderCount += 2;
            }
            for (var y = 0; y < height; y += borderStepY) {
                borderSum += PixelLuminance(rgba, y * width);
                borderSum += PixelLuminance(rgba, y * width + width - 1);
                borderCount += 2;
            }
            if (borderCount == 0) return LogoImageAnalysis.None;
            var backgroundLuminance = borderSum / borderCount;

            var sampled = 0;
            var contrastSamples = 0;
            double contrastSum = 0;
            for (var pixel = 0; pixel < totalPixels; pixel += step) {
                sampled++;
                var offset = pixel * 4;
                if (rgba[offset + 3] < 64) continue;
                var lum = Luminance(rgba[offset], rgba[offset + 1], rgba[offset + 2]);
                if (Math.Abs(lum - backgroundLuminance) < 0.25) continue;
                contrastSum += lum;
                contrastSamples++;
            }

            if (contrastSamples < Math.Max(8, sampled / 500)) return LogoImageAnalysis.None;
            var mean = contrastSum / contrastSamples;
            return new LogoImageAnalysis(ToneOf(mean), mean, null);
        }

        private static LogoTextTone ToneOf(double luminance) {
            if (luminance >= 0.62) return LogoTextTone.Light;
            if (luminance <= 0.38) return LogoTextTone.Dark;
            return LogoTextTone.Neutral;
        }

        private static double PixelLuminance(byte[] rgba, int pixel) {
            var offset = pixel * 4;
            return Luminance(rgba[offset], rgba[offset + 1], rgba[offset + 2]);
        }

        private static double Luminance(byte r, byte g, byte b) {
            return (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        }

        private static bool IsPng(byte[] bytes, out int width, out int height, out int colorType,
            out byte[] rgba) {
            width = height = colorType = 0;
            rgba = null;
            for (var i = 0; i < PngSignature.Length; i++) {
                if (bytes[i] != PngSignature[i]) return false;
            }

            var pos = 8;
            var idat = new MemoryStream();
            byte[] palette = null;
            byte[] paletteAlpha = null;
            var bitDepth = 0;
            var interlace = 0;

            try {
                while (pos + 12 <= bytes.Length) {
                    var length = (int)ReadUInt32Be(bytes, pos);
                    if (length < 0 || pos + 12 + length > bytes.Length) return false;
                    var type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
                    var data = pos + 8;
                    switch (type) {
                        case "IHDR":
                            if (length < 13) return false;
                            width = (int)ReadUInt32Be(bytes, data);
                            height = (int)ReadUInt32Be(bytes, data + 4);
                            bitDepth = bytes[data + 8];
                            colorType = bytes[data + 9];
                            var compression = bytes[data + 10];
                            var filter = bytes[data + 11];
                            interlace = bytes[data + 12];
                            if (width <= 0 || height <= 0 || (long)width * height > MaxPixels ||
                                bitDepth != 8 || compression != 0 || filter != 0 || interlace != 0)
                                return false;
                            if (colorType != 0 && colorType != 2 && colorType != 3 && colorType != 4 &&
                                colorType != 6)
                                return false;
                            break;
                        case "PLTE":
                            palette = new byte[length];
                            Buffer.BlockCopy(bytes, data, palette, 0, length);
                            break;
                        case "tRNS":
                            paletteAlpha = new byte[length];
                            Buffer.BlockCopy(bytes, data, paletteAlpha, 0, length);
                            break;
                        case "IDAT":
                            idat.Write(bytes, data, length);
                            break;
                        case "IEND":
                            pos = bytes.Length;
                            break;
                    }

                    pos += 12 + length;
                    if (type == "IEND") break;
                }

                if (width <= 0 || height <= 0 || idat.Length == 0) return false;
                if (colorType == 3 && (palette == null || palette.Length < 3)) return false;

                var channels = colorType switch {
                    0 => 1,
                    2 => 3,
                    3 => 1,
                    4 => 2,
                    _ => 4
                };
                var rowBytes = width * channels;
                var expected = (long)(rowBytes + 1) * height;
                if (expected > 64L * 1024 * 1024) return false;

                idat.Position = 0;
                using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
                var raw = new byte[expected];
                var read = 0;
                while (read < raw.Length) {
                    var n = zlib.Read(raw, read, raw.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < expected) return false;

                rgba = new byte[width * height * 4];
                var previous = new byte[rowBytes];
                var current = new byte[rowBytes];
                var rawPos = 0;
                for (var y = 0; y < height; y++) {
                    var filterType = raw[rawPos++];
                    for (var x = 0; x < rowBytes; x++) {
                        var value = raw[rawPos++];
                        var left = x >= channels ? current[x - channels] : (byte)0;
                        var up = previous[x];
                        var upLeft = x >= channels ? previous[x - channels] : (byte)0;
                        switch (filterType) {
                            case 0:
                                current[x] = value;
                                break;
                            case 1:
                                current[x] = (byte)(value + left);
                                break;
                            case 2:
                                current[x] = (byte)(value + up);
                                break;
                            case 3:
                                current[x] = (byte)(value + ((left + up) >> 1));
                                break;
                            case 4:
                                current[x] = (byte)(value + Paeth(left, up, upLeft));
                                break;
                            default:
                                return false;
                        }
                    }

                    var rowBase = y * width * 4;
                    for (var x = 0; x < width; x++) {
                        var dst = rowBase + x * 4;
                        var src = x * channels;
                        switch (colorType) {
                            case 0:
                                rgba[dst] = rgba[dst + 1] = rgba[dst + 2] = current[src];
                                rgba[dst + 3] = 255;
                                break;
                            case 2:
                                rgba[dst] = current[src];
                                rgba[dst + 1] = current[src + 1];
                                rgba[dst + 2] = current[src + 2];
                                rgba[dst + 3] = 255;
                                break;
                            case 3: {
                                var index = current[src];
                                var p = index * 3;
                                rgba[dst] = palette[p];
                                rgba[dst + 1] = palette[p + 1];
                                rgba[dst + 2] = palette[p + 2];
                                rgba[dst + 3] = paletteAlpha != null && index < paletteAlpha.Length
                                    ? paletteAlpha[index]
                                    : (byte)255;
                                break;
                            }
                            case 4:
                                rgba[dst] = rgba[dst + 1] = rgba[dst + 2] = current[src];
                                rgba[dst + 3] = current[src + 1];
                                break;
                            default:
                                rgba[dst] = current[src];
                                rgba[dst + 1] = current[src + 1];
                                rgba[dst + 2] = current[src + 2];
                                rgba[dst + 3] = current[src + 3];
                                break;
                        }
                    }

                    var temp = previous;
                    previous = current;
                    current = temp;
                }
                return true;
            }
            finally {
                idat.Dispose();
            }
        }

        private static byte Paeth(byte a, byte b, byte c) {
            var p = a + b - c;
            var pa = Math.Abs(p - a);
            var pb = Math.Abs(p - b);
            var pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            if (pb <= pc) return b;
            return c;
        }

        private static byte[] EncodeOpaquePng(byte[] rgba, int width, int height, byte background) {
            var stride = width * 3;
            var raw = new byte[(stride + 1) * height];
            var rawPos = 0;
            for (var y = 0; y < height; y++) {
                raw[rawPos++] = 0;
                var rowBase = y * width * 4;
                for (var x = 0; x < width; x++) {
                    var src = rowBase + x * 4;
                    var alpha = rgba[src + 3];
                    var inv = 255 - alpha;
                    raw[rawPos++] = (byte)((rgba[src] * alpha + background * inv + 127) / 255);
                    raw[rawPos++] = (byte)((rgba[src + 1] * alpha + background * inv + 127) / 255);
                    raw[rawPos++] = (byte)((rgba[src + 2] * alpha + background * inv + 127) / 255);
                }
            }

            byte[] compressed;
            using (var output = new MemoryStream()) {
                using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) {
                    zlib.Write(raw, 0, raw.Length);
                }
                compressed = output.ToArray();
            }

            using var png = new MemoryStream();
            png.Write(PngSignature, 0, PngSignature.Length);
            var ihdr = new byte[13];
            WriteUInt32Be(ihdr, 0, (uint)width);
            WriteUInt32Be(ihdr, 4, (uint)height);
            ihdr[8] = 8;
            ihdr[9] = 2;
            ihdr[10] = 0;
            ihdr[11] = 0;
            ihdr[12] = 0;
            WriteChunk(png, "IHDR", ihdr, ihdr.Length);
            WriteChunk(png, "IDAT", compressed, compressed.Length);
            WriteChunk(png, "IEND", Array.Empty<byte>(), 0);
            return png.ToArray();
        }

        private static void WriteChunk(Stream stream, string type, byte[] data, int length) {
            var typeBytes = Encoding.ASCII.GetBytes(type);
            Span<byte> lengthBytes = stackalloc byte[4];
            WriteUInt32Be(lengthBytes, 0, (uint)length);
            stream.Write(lengthBytes);
            stream.Write(typeBytes, 0, 4);
            if (length > 0) stream.Write(data, 0, length);
            var crc = 0xFFFFFFFFu;
            crc = UpdateCrc(crc, typeBytes);
            if (length > 0) crc = UpdateCrc(crc, data, length);
            Span<byte> crcBytes = stackalloc byte[4];
            WriteUInt32Be(crcBytes, 0, crc ^ 0xFFFFFFFFu);
            stream.Write(crcBytes);
        }

        private static uint UpdateCrc(uint crc, byte[] data, int length = -1) {
            var count = length < 0 ? data.Length : length;
            for (var i = 0; i < count; i++)
                crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        private static uint[] BuildCrcTable() {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++) {
                var c = n;
                for (var k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static uint ReadUInt32Be(byte[] bytes, int offset) {
            return ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) |
                   ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
        }

        private static void WriteUInt32Be(byte[] bytes, int offset, uint value) {
            bytes[offset] = (byte)(value >> 24);
            bytes[offset + 1] = (byte)(value >> 16);
            bytes[offset + 2] = (byte)(value >> 8);
            bytes[offset + 3] = (byte)value;
        }

        private static void WriteUInt32Be(Span<byte> bytes, int offset, uint value) {
            bytes[offset] = (byte)(value >> 24);
            bytes[offset + 1] = (byte)(value >> 16);
            bytes[offset + 2] = (byte)(value >> 8);
            bytes[offset + 3] = (byte)value;
        }
    }
}
