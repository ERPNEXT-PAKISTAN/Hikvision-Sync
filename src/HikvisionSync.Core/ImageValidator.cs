namespace HikvisionSync.Core;

using StbImageSharp;

public static class ImageValidator
{
    public const int MaximumBytes = 10 * 1024 * 1024;

    public static bool Validate(byte[] bytes, out string mimeType)
    {
        mimeType = "";
        if (bytes.Length is < 12 or > MaximumBytes) return false;
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.AsSpan().StartsWith(png))
        {
            if (bytes.Length < 45 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return false;
            var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
            var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
            if (width == 0 || height == 0 || width > 8000 || height > 8000 || (ulong)width * height > 20_000_000) return false;
            if (!bytes.AsSpan().EndsWith(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 })) return false;
            try
            {
                var decoded = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
                if (decoded.Width != width || decoded.Height != height) return false;
                mimeType = "image/png";
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { return false; }
        }
        if (bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[^2] == 0xff && bytes[^1] == 0xd9)
        {
            if (!TryReadJpegDimensions(bytes, out var frameWidth, out var frameHeight) ||
                frameWidth > 8000 || frameHeight > 8000 || (long)frameWidth * frameHeight > 20_000_000)
                return false;
            try
            {
                var decoded = ImageResult.FromMemory(bytes, ColorComponents.RedGreenBlueAlpha);
                if (decoded.Width != frameWidth || decoded.Height != frameHeight) return false;
                mimeType = "image/jpeg";
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { return false; }
        }
        return false;
    }

    private static bool TryReadJpegDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        var offset = 2;
        while (offset + 4 <= bytes.Length)
        {
            if (bytes[offset++] != 0xff) return false;
            while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
            if (offset >= bytes.Length) return false;
            var marker = bytes[offset++];
            if (marker is 0xd8 or 0x01 or >= 0xd0 and <= 0xd7) continue;
            if (marker is 0xd9 or 0xda || offset + 2 > bytes.Length) return false;
            var segmentLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
            if (segmentLength < 2 || offset + segmentLength > bytes.Length) return false;
            if (marker is >= 0xc0 and <= 0xc3 or >= 0xc5 and <= 0xc7 or >= 0xc9 and <= 0xcb or >= 0xcd and <= 0xcf)
            {
                if (segmentLength < 7) return false;
                height = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 3, 2));
                width = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2));
                return width > 0 && height > 0;
            }
            offset += segmentLength;
        }
        return false;
    }
}
