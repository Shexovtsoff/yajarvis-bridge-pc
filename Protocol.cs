using System.Buffers.Binary;

namespace YajarvisHub;

public readonly record struct AudioFrame(byte Kind, byte Flags, byte Channels, ushort Rate, ushort Seq, long AtUs, byte[] Pcm);

public static class Protocol
{
    public const int HeaderLen = 8;
    public const int TsHeaderLen = 16;
    public const int MaxPayload = 32768;

    public const byte KindVoice = 0x01;
    public const byte KindMusic = 0x02;
    public const byte KindCue = 0x03;
    public const byte KindMic = 0x10;
    public const byte KindMediaIn = 0x11;
    public const byte FlagTimestamped = 0x02;

    public static bool IsValidRate(ushort rate) =>
        rate is 8000 or 16000 or 22050 or 24000 or 32000 or 44100 or 48000;

    public static byte RouteFlag(string route) => route switch
    {
        "config" => 0x00,
        "self" => 0x01,
        "station" => 0x02,
        "both" => 0x03,
        "all" => 0x04,
        _ => 0x01
    };

    public static byte[]? PackFrame(byte kind, byte flags, byte channels, ushort rate, ushort seq, ReadOnlySpan<byte> pcm, long atUs = 0)
    {
        if (channels is not (1 or 2) || !IsValidRate(rate)) return null;
        int align = channels * 2;
        if (pcm.IsEmpty || pcm.Length > MaxPayload || pcm.Length % align != 0) return null;

        byte outFlags = atUs > 0
            ? (byte)(flags | FlagTimestamped)
            : (kind == KindMusic ? (byte)(flags & ~FlagTimestamped) : flags);
        int hdrLen = atUs > 0 ? TsHeaderLen : HeaderLen;
        var buf = new byte[hdrLen + pcm.Length];
        buf[0] = kind;
        buf[1] = outFlags;
        buf[2] = channels;
        buf[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), rate);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), seq);
        if (atUs > 0) BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), atUs);
        pcm.CopyTo(buf.AsSpan(hdrLen));
        return buf;
    }

    public static AudioFrame? UnpackFrame(ReadOnlySpan<byte> raw)
    {
        if (raw.Length <= HeaderLen) return null;
        byte kind = raw[0];
        byte flags = raw[1];
        byte ch = raw[2];
        ushort rate = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(4, 2));
        ushort seq = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(6, 2));
        if (ch is not (1 or 2) || !IsValidRate(rate)) return null;

        long atUs = 0;
        int offset = HeaderLen;
        if (kind != KindMic && kind != KindMediaIn && (flags & FlagTimestamped) != 0)
        {
            if (raw.Length <= TsHeaderLen) return null;
            atUs = BinaryPrimitives.ReadInt64LittleEndian(raw.Slice(8, 8));
            offset = TsHeaderLen;
        }
        var pcm = raw.Slice(offset);
        int align = ch * 2;
        if (pcm.IsEmpty || pcm.Length > MaxPayload || pcm.Length % align != 0) return null;
        return new AudioFrame(kind, flags, ch, rate, seq, atUs, pcm.ToArray());
    }
}
