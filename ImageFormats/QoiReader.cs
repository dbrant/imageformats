using System;
using System.IO;

/*

Decoder for QOI (Quite OK Image) images.
Supports the full specification:
https://qoiformat.org/qoi-specification.pdf

Copyright 2013+ Dmitry Brant
https://dmitrybrant.com

License: MIT
*/

namespace DmitryBrant.ImageFormats
{
    /// <summary>
    /// Handles reading QOI (Quite OK Image) images
    /// </summary>
    public static class QoiReader
    {
        private const int HEADER_SIZE = 14;

        // Chunk tags. The first two are full bytes, and take precedence over
        // the others, which occupy only the top two bits.
        private const int OP_RGB = 0xFE;
        private const int OP_RGBA = 0xFF;
        private const int OP_INDEX = 0x00;
        private const int OP_DIFF = 0x40;
        private const int OP_LUMA = 0x80;
        private const int TAG_MASK = 0xC0;

        internal static bool HasSignature(byte[] header)
        {
            return header.Length >= HEADER_SIZE && header[0] == 'q' && header[1] == 'o' && header[2] == 'i' && header[3] == 'f';
        }

        /// <summary>
        /// Reads a QOI image from a file.
        /// </summary>
        /// <param name="fileName">Name of the file to read.</param>
        /// <returns>ImageData that contains the image that was read.</returns>
        public static ImageData Load(string fileName)
        {
            using var f = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Load(f);
        }

        /// <summary>
        /// Reads a QOI image from a stream.
        /// </summary>
        /// <param name="stream">Stream from which to read the image.</param>
        /// <returns>ImageData that contains the image that was read.</returns>
        public static ImageData Load(Stream stream)
        {
            byte[] data;
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                data = ms.ToArray();
            }

            if (!HasSignature(data))
                throw new ImageDecodeException("This is not a valid QOI file.");

            uint width = Util.BigEndian(BitConverter.ToUInt32(data, 4));
            uint height = Util.BigEndian(BitConverter.ToUInt32(data, 8));
            int channels = data[12];
            // The last header byte is the color space, which doesn't affect decoding.

            if (width == 0 || height == 0)
                throw new ImageDecodeException("This QOI file appears to have invalid dimensions.");
            if ((ulong)width * height > (ulong)(Array.MaxLength / ImageData.BytesPerPixel))
                throw new ImageDecodeException("This QOI file is too large to decode.");

            byte[] bmpData = new byte[(int)width * (int)height * ImageData.BytesPerPixel];
            if (!Decode(data, HEADER_SIZE, bmpData))
                Util.log("QOI file appears to be truncated.");

            return channels == 3
                ? Util.LoadRgb((int)width, (int)height, bmpData)
                : Util.LoadRgba((int)width, (int)height, bmpData);
        }

        /// <summary>
        /// Decodes chunks into BGRA pixels until the destination is full.
        /// Returns false if the source ran out first.
        /// </summary>
        private static bool Decode(byte[] src, int srcPtr, byte[] dest)
        {
            // Recently seen pixels, as BGRA.
            byte[] seen = new byte[64 * 4];
            byte r = 0, g = 0, b = 0, a = 255;

            int destPtr = 0;
            while (destPtr < dest.Length)
            {
                if (srcPtr >= src.Length)
                    return false;

                int op = src[srcPtr++];
                int extraBytes = op == OP_RGBA ? 4 : op == OP_RGB ? 3 : (op & TAG_MASK) == OP_LUMA ? 1 : 0;
                if (extraBytes > src.Length - srcPtr)
                    return false;

                int count = 1;
                if (op == OP_RGB || op == OP_RGBA)
                {
                    r = src[srcPtr];
                    g = src[srcPtr + 1];
                    b = src[srcPtr + 2];
                    if (op == OP_RGBA)
                        a = src[srcPtr + 3];
                }
                else if ((op & TAG_MASK) == OP_INDEX)
                {
                    int p = op * 4;
                    b = seen[p];
                    g = seen[p + 1];
                    r = seen[p + 2];
                    a = seen[p + 3];
                }
                else if ((op & TAG_MASK) == OP_DIFF)
                {
                    r = (byte)(r + ((op >> 4) & 3) - 2);
                    g = (byte)(g + ((op >> 2) & 3) - 2);
                    b = (byte)(b + (op & 3) - 2);
                }
                else if ((op & TAG_MASK) == OP_LUMA)
                {
                    int diffs = src[srcPtr];
                    int dg = (op & 0x3F) - 32;
                    r = (byte)(r + dg + (diffs >> 4) - 8);
                    g = (byte)(g + dg);
                    b = (byte)(b + dg + (diffs & 0xF) - 8);
                }
                else
                {
                    // A run of the previous pixel.
                    count = (op & 0x3F) + 1;
                }
                srcPtr += extraBytes;

                // This applies to runs too: if the image starts with a run, the
                // initial pixel hasn't been stored yet.
                int hash = ((r * 3 + g * 5 + b * 7 + a * 11) & 63) * 4;
                seen[hash] = b;
                seen[hash + 1] = g;
                seen[hash + 2] = r;
                seen[hash + 3] = a;

                for (; count > 0 && destPtr < dest.Length; count--)
                {
                    dest[destPtr++] = b;
                    dest[destPtr++] = g;
                    dest[destPtr++] = r;
                    dest[destPtr++] = a;
                }
            }
            return true;
        }
    }
}
