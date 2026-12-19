using System.Buffers.Binary;

namespace BetterPetitPlanet.AutoInstrument.Skins;

internal readonly record struct InstrumentSkinImageHeader(int Width, int Height)
{
    // Read only encoded headers, never instantiate a WIC decoder before admission.
    public static InstrumentSkinImageHeader Read(Stream stream, string extension, InstrumentSkinResourceLimits limits)
    {
        stream.Position = 0;
        Span<byte> signature = stackalloc byte[8];
        stream.ReadExactly(signature);
        InstrumentSkinImageHeader header;
        if (extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
        {
            if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidImageHeader");
            Span<byte> ihdr = stackalloc byte[16];
            stream.ReadExactly(ihdr);
            if (BinaryPrimitives.ReadUInt32BigEndian(ihdr) != 13 || !ihdr.Slice(4, 4).SequenceEqual("IHDR"u8))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidImageHeader");
            header = CheckDimensions(BinaryPrimitives.ReadUInt32BigEndian(ihdr[8..]),
                BinaryPrimitives.ReadUInt32BigEndian(ihdr[12..]), limits);
            if (stream.Length < 33) throw new InvalidOperationException("AutoInstrument.Skin.InvalidImageHeader");
        }
        else if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            if (signature[0] != 0xff || signature[1] != 0xd8)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidImageHeader");
            stream.Position = 2;
            header = ReadJPEG(stream, limits);
        }
        else throw new InvalidOperationException("AutoInstrument.Skin.InvalidImageHeader");
        stream.Position = 0;
        return header;
    }

    private static InstrumentSkinImageHeader ReadJPEG(Stream stream, InstrumentSkinResourceLimits limits)
    {
        Span<byte> bytes = stackalloc byte[5];
        while (stream.Position < stream.Length)
        {
            if (stream.ReadByte() != 0xff) throw new InvalidOperationException("AutoInstrument.Skin.InvalidJPEGHeader");
            int marker;
            do { marker = stream.ReadByte(); } while (marker == 0xff);
            if (marker < 0 || marker == 0xda || marker == 0xd9) break;
            if (marker == 0x01 || marker is >= 0xd0 and <= 0xd7) continue;
            stream.ReadExactly(bytes[..2]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            if (length < 2) throw new InvalidOperationException("AutoInstrument.Skin.InvalidJPEGHeader");
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (length < 8) throw new InvalidOperationException("AutoInstrument.Skin.InvalidJPEGHeader");
                stream.ReadExactly(bytes);
                var header = CheckDimensions(BinaryPrimitives.ReadUInt16BigEndian(bytes[3..]),
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[1..]), limits);
                if (stream.Position + length - 7 > stream.Length) throw new InvalidOperationException("AutoInstrument.Skin.InvalidJPEGHeader");
                return header;
            }
            if (stream.Position + length - 2 > stream.Length) break;
            stream.Seek(length - 2, SeekOrigin.Current);
        }
        throw new InvalidOperationException("AutoInstrument.Skin.InvalidJPEGHeader");
    }

    private static InstrumentSkinImageHeader CheckDimensions(uint width, uint height, InstrumentSkinResourceLimits limits)
    {
        if (width == 0 || height == 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            throw new InvalidOperationException("AutoInstrument.Skin.ImageDimensionsExceeded");
        return new((int)width, (int)height);
    }
}
