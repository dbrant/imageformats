using System;
using System.IO;

/*

Decoder for Sun Raster (.RAS, .SUN) images.
Supports the full Sun Raster specification (1, 8, 24, and 32-bit depths,
raw and RLE-compressed, with or without colormaps), as well as several
nonstandard variants found in the wild:
- 4-bit images.
- 16-bit images (RGB565, little-endian).
- Rows that are not padded to a multiple of 16 bits.
- 32-bit images with the pad byte after the color bytes instead of before.
- Images with a depth of 0, which are 8-bit images with a colormap that
  the header does not declare.
If you find an image that it fails to decode, let me know!

Copyright 2013+ Dmitry Brant
https://dmitrybrant.com

License: MIT
*/

namespace DmitryBrant.ImageFormats
{
    /// <summary>
    /// Handles reading Sun Raster (.RAS) images
    /// </summary>
    public static class RasReader
    {
        private const int HEADER_SIZE = 32;

        private const int RAS_TYPE_OLD = 0;
        private const int RAS_TYPE_STD = 1;
        private const int RAS_TYPE_RLE = 2;
        private const int RAS_TYPE_RGB = 3;

        private const int RAS_MAP_RGB = 1;

        // Colormap size of the undeclared colormap in a depth-0 image.
        private const int IMPLICIT_MAP_LENGTH = 768;

        /// <summary>
        /// Reads a Sun Raster (.RAS) image from a file.
        /// </summary>
        /// <param name="fileName">Name of the file to read.</param>
        /// <returns>ImageData that contains the image that was read.</returns>
        public static ImageData Load(string fileName){
            using var f = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Load(f);
        }

        /// <summary>
        /// Reads a Sun Raster (.RAS) image from a stream.
        /// </summary>
        /// <param name="stream">Stream from which to read the image.</param>
        /// <returns>ImageData that contains the image that was read.</returns>
        public static ImageData Load(Stream stream)
        {
            long startPos = stream.CanSeek ? stream.Position : 0;
            var reader = new BinaryReader(stream);
            uint tempDword = Util.BigEndian(reader.ReadUInt32());
            if (tempDword != 0x59a66a95)
                throw new ImageDecodeException("This is not a valid RAS file.");

            int imgWidth = (int)Util.BigEndian(reader.ReadUInt32());
            int imgHeight = (int)Util.BigEndian(reader.ReadUInt32());
            int imgBpp = (int)Util.BigEndian(reader.ReadUInt32());
            Util.BigEndian(reader.ReadUInt32()); // data length, which is unreliable
            uint rasType = Util.BigEndian(reader.ReadUInt32());
            uint mapType = Util.BigEndian(reader.ReadUInt32());
            int mapLength = (int)Util.BigEndian(reader.ReadUInt32());

            if ((imgWidth < 1) || (imgHeight < 1) || (imgWidth > 32767) || (imgHeight > 32767) || (mapLength < 0) || (mapLength > 32767))
                throw new ImageDecodeException("This RAS file appears to have invalid dimensions.");

            long remaining = stream.CanSeek ? stream.Length - (startPos + HEADER_SIZE) : -1;

            if (imgBpp == 0)
            {
                imgBpp = 8;
                if (mapLength == 0 && remaining >= IMPLICIT_MAP_LENGTH + (long)PaddedRowBytes(imgWidth, imgBpp) * imgHeight)
                {
                    mapType = RAS_MAP_RGB;
                    mapLength = IMPLICIT_MAP_LENGTH;
                }
            }

            if ((imgBpp != 32) && (imgBpp != 24) && (imgBpp != 16) && (imgBpp != 8) && (imgBpp != 4) && (imgBpp != 1))
                throw new ImageDecodeException("Only 1, 4, 8, 16, 24, and 32 bit images are supported.");

            if ((long)imgWidth * imgHeight * 4 > int.MaxValue)
                throw new ImageDecodeException("This RAS file is too large to decode.");

            byte[] colorMap = new byte[mapLength];
            if (mapLength > 0)
                stream.ReadExactly(colorMap, 0, mapLength);
            if (remaining >= 0)
                remaining -= mapLength;

            // Palette entries as BGRA, or null if the image has no usable RGB colormap.
            byte[]? palette = null;
            if (mapType == RAS_MAP_RGB && mapLength >= 3)
            {
                int numColors = mapLength / 3;
                palette = new byte[256 * 4];
                for (int i = 0; i < Math.Min(numColors, 256); i++)
                {
                    palette[i * 4] = colorMap[numColors * 2 + i];
                    palette[i * 4 + 1] = colorMap[numColors + i];
                    palette[i * 4 + 2] = colorMap[i];
                }
            }

            // Rows are supposed to be padded to a multiple of 16 bits, but some writers don't do it.
            int rowBytes = (imgWidth * imgBpp + 7) / 8;
            int paddedRowBytes = PaddedRowBytes(imgWidth, imgBpp);
            long paddedSize = (long)paddedRowBytes * imgHeight;
            if (paddedSize > int.MaxValue)
                throw new ImageDecodeException("This RAS file is too large to decode.");

            byte[] data = new byte[paddedSize];
            int dataSize = (rasType == RAS_TYPE_RLE) ? ReadRle(stream, data) : ReadFully(stream, data);
            if (dataSize < paddedSize && dataSize >= (long)rowBytes * imgHeight)
                paddedRowBytes = rowBytes;
            else if (dataSize < paddedSize)
                Util.log("RAS file appears to be truncated.");

            byte[] bmpData = new byte[imgWidth * 4 * imgHeight];
            bool isRgbOrder = rasType == RAS_TYPE_RGB;
            int padIndex = 0;
            if (imgBpp == 32)
                padIndex = FindPadIndex(data, imgWidth, imgHeight, paddedRowBytes);

            int bytePtr = 0;
            for (int y = 0; y < imgHeight; y++)
            {
                int rowPtr = y * paddedRowBytes;
                for (int x = 0; x < imgWidth; x++)
                {
                    switch (imgBpp)
                    {
                        case 1:
                        {
                            int index = (data[rowPtr + (x >> 3)] >> (7 - (x & 7))) & 1;
                            if (palette != null)
                            {
                                CopyPaletteEntry(palette, index, bmpData, bytePtr);
                            }
                            else
                            {
                                byte val = (byte)(index != 0 ? 0 : 255);
                                bmpData[bytePtr] = val;
                                bmpData[bytePtr + 1] = val;
                                bmpData[bytePtr + 2] = val;
                            }
                            break;
                        }
                        case 4:
                        {
                            int b = data[rowPtr + (x >> 1)];
                            int index = (x & 1) == 0 ? (b >> 4) : (b & 0xF);
                            if (palette != null)
                            {
                                CopyPaletteEntry(palette, index, bmpData, bytePtr);
                            }
                            else
                            {
                                byte val = (byte)(index * 17);
                                bmpData[bytePtr] = val;
                                bmpData[bytePtr + 1] = val;
                                bmpData[bytePtr + 2] = val;
                            }
                            break;
                        }
                        case 8:
                        {
                            int index = data[rowPtr + x];
                            if (palette != null)
                            {
                                CopyPaletteEntry(palette, index, bmpData, bytePtr);
                            }
                            else
                            {
                                bmpData[bytePtr] = (byte)index;
                                bmpData[bytePtr + 1] = (byte)index;
                                bmpData[bytePtr + 2] = (byte)index;
                            }
                            break;
                        }
                        case 16:
                        {
                            int p = rowPtr + x * 2;
                            int val = data[p] | (data[p + 1] << 8);
                            int r = (val >> 11) & 0x1F, g = (val >> 5) & 0x3F, b = val & 0x1F;
                            bmpData[bytePtr] = (byte)((b << 3) | (b >> 2));
                            bmpData[bytePtr + 1] = (byte)((g << 2) | (g >> 4));
                            bmpData[bytePtr + 2] = (byte)((r << 3) | (r >> 2));
                            break;
                        }
                        case 24:
                        case 32:
                        {
                            int p = rowPtr + x * (imgBpp / 8);
                            if (imgBpp == 32 && padIndex == 0)
                                p++;
                            if (isRgbOrder)
                            {
                                bmpData[bytePtr] = data[p + 2];
                                bmpData[bytePtr + 1] = data[p + 1];
                                bmpData[bytePtr + 2] = data[p];
                            }
                            else
                            {
                                bmpData[bytePtr] = data[p];
                                bmpData[bytePtr + 1] = data[p + 1];
                                bmpData[bytePtr + 2] = data[p + 2];
                            }
                            break;
                        }
                    }
                    bytePtr += 4;
                }
            }

            return Util.LoadRgb(imgWidth, imgHeight, bmpData);
        }

        private static int PaddedRowBytes(int width, int bpp)
        {
            return ((width * bpp + 15) / 16) * 2;
        }

        private static void CopyPaletteEntry(byte[] palette, int index, byte[] dest, int destPtr)
        {
            dest[destPtr] = palette[index * 4];
            dest[destPtr + 1] = palette[index * 4 + 1];
            dest[destPtr + 2] = palette[index * 4 + 2];
        }

        /// <summary>
        /// The standard layout of a 32-bit pixel puts the pad byte first, but some writers
        /// put it last. Returns the position (0 or 3) of the pad byte within each pixel.
        /// </summary>
        private static int FindPadIndex(byte[] data, int width, int height, int rowBytes)
        {
            bool firstAllZero = true, lastAllZero = true;
            for (int y = 0; y < height && (firstAllZero || lastAllZero); y++)
            {
                int p = y * rowBytes;
                for (int x = 0; x < width; x++, p += 4)
                {
                    if (data[p] != 0) firstAllZero = false;
                    if (data[p + 3] != 0) lastAllZero = false;
                }
            }
            return (lastAllZero && !firstAllZero) ? 3 : 0;
        }

        private static int ReadFully(Stream stream, byte[] dest)
        {
            int total = 0;
            while (total < dest.Length)
            {
                int n = stream.Read(dest, total, dest.Length - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        /// <summary>
        /// Decodes run-length encoded data into the given buffer, until the buffer is full
        /// or the stream ends. Returns the number of bytes decoded.
        /// </summary>
        private static int ReadRle(Stream stream, byte[] dest)
        {
            var input = new BufferedStream(stream);
            int ptr = 0;
            while (ptr < dest.Length)
            {
                int b = input.ReadByte();
                if (b < 0) break;
                if (b != 0x80)
                {
                    dest[ptr++] = (byte)b;
                    continue;
                }
                int count = input.ReadByte();
                if (count < 0) break;
                if (count == 0)
                {
                    dest[ptr++] = 0x80;
                    continue;
                }
                int val = input.ReadByte();
                if (val < 0) break;
                int end = Math.Min(ptr + count + 1, dest.Length);
                while (ptr < end)
                    dest[ptr++] = (byte)val;
            }
            return ptr;
        }
    }
}
