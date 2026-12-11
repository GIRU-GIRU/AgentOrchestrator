using System.Buffers.Binary;

namespace AgentManager.Core.Sfx;

public enum WavSampleFormat
{
    Pcm16,
    Pcm24,
    Float32,
}

public sealed record WavAudio(float[] Samples, int Rate);

/// <summary>
/// Mono WAV in and out. Writes are always mono: game sounds are placed in 3D and the spatializer downmixes anyway
/// (the common game-audio convention, mono 48 kHz 24-bit). Reads take any PCM or float file and mix its
/// channels down, so a take from another recorder loads too.
/// </summary>
public static class WavFile
{
    private const int HEADER_BYTES = 44;

    private const ushort FORMAT_PCM = 1;

    private const ushort FORMAT_FLOAT = 3;

    private const ushort FORMAT_EXTENSIBLE = 0xFFFE;

    private const float PCM16_SCALE = 32767f;

    private const float PCM24_SCALE = 8388607f;

    public static byte[] Encode(ReadOnlySpan<float> samples, int rate, WavSampleFormat format = WavSampleFormat.Pcm24)
    {
        var bytesPerSample = format switch
        {
            WavSampleFormat.Pcm16 => 2,
            WavSampleFormat.Pcm24 => 3,
            _ => 4,
        };
        var dataBytes = samples.Length * bytesPerSample;
        var bytes = new byte[HEADER_BYTES + dataBytes];
        var span = bytes.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], HEADER_BYTES - 8 + dataBytes);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], format == WavSampleFormat.Float32 ? FORMAT_FLOAT : FORMAT_PCM);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], rate * bytesPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], (ushort)bytesPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], (ushort)(bytesPerSample * 8));
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataBytes);

        var data = span[HEADER_BYTES..];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = samples[i];
            if (float.IsNaN(value))
            {
                value = 0;
            }

            switch (format)
            {
                case WavSampleFormat.Pcm16:
                    BinaryPrimitives.WriteInt16LittleEndian(data[(i * 2)..], (short)MathF.Round(Math.Clamp(value, -1f, 1f) * PCM16_SCALE));
                    break;
                case WavSampleFormat.Pcm24:
                    var pcm = (int)MathF.Round(Math.Clamp(value, -1f, 1f) * PCM24_SCALE);
                    data[i * 3] = (byte)pcm;
                    data[(i * 3) + 1] = (byte)(pcm >> 8);
                    data[(i * 3) + 2] = (byte)(pcm >> 16);
                    break;
                default:
                    BinaryPrimitives.WriteSingleLittleEndian(data[(i * 4)..], value);
                    break;
            }
        }

        return bytes;
    }

    public static WavAudio Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes[8..12].SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("not a RIFF/WAVE file");
        }

        ushort format = 0;
        var channels = 0;
        var rate = 0;
        var bits = 0;
        var position = 12;
        while (position + 8 <= bytes.Length)
        {
            var id = bytes.Slice(position, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes[(position + 4)..]);
            var body = position + 8;
            if (size < 0 || (long)body + size > bytes.Length)
            {
                // A recorder killed mid-take leaves the data size unwritten or too large: read what is there.
                size = bytes.Length - body;
            }

            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(bytes[body..]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(body + 2)..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(bytes[(body + 4)..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(body + 14)..]);
                if (format == FORMAT_EXTENSIBLE && size >= 26)
                {
                    format = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(body + 24)..]);
                }
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (channels <= 0 || rate <= 0)
                {
                    throw new InvalidDataException("data chunk before a usable fmt chunk");
                }

                return new WavAudio(Samples(bytes.Slice(body, size), format, channels, bits), rate);
            }

            position = body + size + (size & 1);
        }

        throw new InvalidDataException("no data chunk");
    }

    private static float[] Samples(ReadOnlySpan<byte> data, ushort format, int channels, int bits)
    {
        var bytesPerSample = bits / 8;
        if ((format != FORMAT_PCM && format != FORMAT_FLOAT) || bytesPerSample is < 2 or > 4 || (format == FORMAT_FLOAT && bytesPerSample != 4))
        {
            throw new InvalidDataException($"unsupported WAV format {format} with {bits} bits");
        }

        var frame = bytesPerSample * channels;
        var frames = data.Length / frame;
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            var sum = 0f;
            for (var channel = 0; channel < channels; channel++)
            {
                var at = data[((i * frame) + (channel * bytesPerSample))..];
                sum += format == FORMAT_FLOAT ? BinaryPrimitives.ReadSingleLittleEndian(at) : bytesPerSample switch
                {
                    2 => BinaryPrimitives.ReadInt16LittleEndian(at) / 32768f,
                    3 => ((at[0] | (at[1] << 8) | (at[2] << 16)) << 8 >> 8) / 8388608f,
                    _ => BinaryPrimitives.ReadInt32LittleEndian(at) / 2147483648f,
                };
            }

            samples[i] = sum / channels;
        }

        return samples;
    }
}
