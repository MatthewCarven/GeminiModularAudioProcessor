using System.Buffers.Binary;
using System.Text;

namespace ModularAudioRouter.Core.Network;

/// <summary>
/// Decoded OSC 1.0 message carrying an address pattern and primary/secondary numeric values
/// (supporting TouchOSC faders, toggles, 2D XY pads, and string tags).
/// </summary>
public readonly record struct OscMessage(string Address, float Value, float? Value2 = null, string? StringValue = null);

/// <summary>
/// Pure-C# RFC-compliant Open Sound Control (OSC 1.0) binary packet encoder and decoder.
/// Supports standard OSC messages (,f ,i ,d ,h ,T ,F ,s) and recursive #bundle unpacking
/// for TouchOSC, Lemur, Open Stage Control, TouchDesigner, Resolume, Max/MSP, and SuperCollider.
/// </summary>
public static class OscPacketCodec
{
    private static readonly byte[] BundleHeader = "#bundle\0"u8.ToArray();

    /// <summary>
    /// Encodes a single float OSC message into <paramref name="destination"/> with zero heap allocations.
    /// Returns the number of bytes written, or 0 if the destination buffer is too small.
    /// </summary>
    public static int EncodeFloat(string address, float value, Span<byte> destination)
    {
        if (string.IsNullOrEmpty(address)) return 0;

        int addrByteCount = Encoding.UTF8.GetByteCount(address);
        int paddedAddr = Align4(addrByteCount + 1);
        int totalSize = paddedAddr + 4 + 4; // address + ",f\0\0" + big-endian float32
        if (destination.Length < totalSize) return 0;

        destination.Slice(0, totalSize).Clear();
        Encoding.UTF8.GetBytes(address, destination.Slice(0, addrByteCount));

        int offset = paddedAddr;
        destination[offset] = (byte)',';
        destination[offset + 1] = (byte)'f';
        offset += 4;

        BinaryPrimitives.WriteSingleBigEndian(destination.Slice(offset, 4), value);
        return totalSize;
    }

    public static byte[] EncodeFloat(string address, float value)
    {
        int addrByteCount = Encoding.UTF8.GetByteCount(address);
        int total = Align4(addrByteCount + 1) + 8;
        byte[] buf = new byte[total];
        EncodeFloat(address, value, buf);
        return buf;
    }

    /// <summary>
    /// Encodes multiple float OSC messages into a single atomic OSC 1.0 #bundle packet.
    /// </summary>
    public static byte[] EncodeBundle(ReadOnlySpan<(string Address, float Value)> messages)
    {
        int totalLen = 16; // "#bundle\0" (8) + 64-bit NTP timetag (8)
        for (int i = 0; i < messages.Length; i++)
        {
            int msgLen = Align4(Encoding.UTF8.GetByteCount(messages[i].Address) + 1) + 8;
            totalLen += 4 + msgLen;
        }

        byte[] buf = new byte[totalLen];
        BundleHeader.CopyTo(buf, 0);
        // NTP timetag = 1 ("immediately")
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(8, 8), 1UL);

        int offset = 16;
        for (int i = 0; i < messages.Length; i++)
        {
            int msgLen = Align4(Encoding.UTF8.GetByteCount(messages[i].Address) + 1) + 8;
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset, 4), msgLen);
            offset += 4;
            EncodeFloat(messages[i].Address, messages[i].Value, buf.AsSpan(offset, msgLen));
            offset += msgLen;
        }

        return buf;
    }

    /// <summary>
    /// Decodes an OSC 1.0 message or recursive #bundle packet into <paramref name="results"/>.
    /// </summary>
    public static void DecodePacket(ReadOnlySpan<byte> packet, List<OscMessage> results)
    {
        DecodePacketInternal(packet, results, depth: 0);
    }

    private static void DecodePacketInternal(ReadOnlySpan<byte> packet, List<OscMessage> results, int depth)
    {
        if (packet.Length < 4 || depth > 8) return;

        // Check for OSC #bundle
        if (packet.Length >= 16 && packet.Slice(0, 8).SequenceEqual(BundleHeader))
        {
            int pos = 16;
            while (pos + 4 <= packet.Length)
            {
                int elemSize = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(pos, 4));
                pos += 4;
                if (elemSize <= 0 || pos + elemSize > packet.Length) break;
                DecodePacketInternal(packet.Slice(pos, elemSize), results, depth + 1);
                pos += elemSize;
            }
            return;
        }

        // Standard OSC message: address string (null-terminated, 4-byte aligned)
        if (!TryReadPaddedString(packet, 0, out string address, out int offset)) return;
        if (string.IsNullOrEmpty(address) || address[0] != '/') return;

        // Type tag string (starts with ',')
        if (offset >= packet.Length || packet[offset] != (byte)',')
        {
            // Tagless trigger message
            results.Add(new OscMessage(address, 1f));
            return;
        }

        if (!TryReadPaddedString(packet, offset, out string tags, out offset)) return;

        float val1 = 0f;
        bool hasVal1 = false;
        float? val2 = null;
        string? strVal = null;

        for (int t = 1; t < tags.Length; t++)
        {
            char tag = tags[t];
            switch (tag)
            {
                case 'f':
                    if (offset + 4 > packet.Length) return;
                    float f = BinaryPrimitives.ReadSingleBigEndian(packet.Slice(offset, 4));
                    offset += 4;
                    if (!float.IsFinite(f)) f = 0f;
                    AssignNumeric(f, ref val1, ref hasVal1, ref val2);
                    break;

                case 'i':
                    if (offset + 4 > packet.Length) return;
                    int iv = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
                    offset += 4;
                    AssignNumeric(iv, ref val1, ref hasVal1, ref val2);
                    break;

                case 'd':
                    if (offset + 8 > packet.Length) return;
                    double dv = BinaryPrimitives.ReadDoubleBigEndian(packet.Slice(offset, 8));
                    offset += 8;
                    AssignNumeric(double.IsFinite(dv) ? (float)dv : 0f, ref val1, ref hasVal1, ref val2);
                    break;

                case 'h':
                    if (offset + 8 > packet.Length) return;
                    long lv = BinaryPrimitives.ReadInt64BigEndian(packet.Slice(offset, 8));
                    offset += 8;
                    AssignNumeric(lv, ref val1, ref hasVal1, ref val2);
                    break;

                case 'T':
                    AssignNumeric(1f, ref val1, ref hasVal1, ref val2);
                    break;

                case 'F':
                case 'N':
                    AssignNumeric(0f, ref val1, ref hasVal1, ref val2);
                    break;

                case 'I':
                    AssignNumeric(1f, ref val1, ref hasVal1, ref val2);
                    break;

                case 's':
                case 'S':
                    if (!TryReadPaddedString(packet, offset, out string s, out offset)) return;
                    strVal ??= s;
                    break;

                case 'b':
                    if (offset + 4 > packet.Length) return;
                    int blobLen = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(offset, 4));
                    offset += 4;
                    if (blobLen < 0) return;
                    int paddedBlob = Align4(blobLen);
                    if (offset + paddedBlob > packet.Length) return;
                    offset += paddedBlob;
                    break;

                case 't':
                    if (offset + 8 > packet.Length) return;
                    offset += 8;
                    break;

                case 'r':
                case 'm':
                case 'c':
                    if (offset + 4 > packet.Length) return;
                    offset += 4;
                    break;
            }
        }

        results.Add(new OscMessage(address, hasVal1 ? val1 : 1f, val2, strVal));
    }

    private static void AssignNumeric(float v, ref float val1, ref bool hasVal1, ref float? val2)
    {
        if (!hasVal1)
        {
            val1 = v;
            hasVal1 = true;
        }
        else if (!val2.HasValue)
        {
            val2 = v;
        }
    }

    private static bool TryReadPaddedString(ReadOnlySpan<byte> data, int start, out string result, out int nextOffset)
    {
        result = string.Empty;
        nextOffset = start;
        if (start >= data.Length) return false;

        int nullPos = data.Slice(start).IndexOf((byte)0);
        if (nullPos < 0) return false;

        result = Encoding.UTF8.GetString(data.Slice(start, nullPos));
        nextOffset = start + Align4(nullPos + 1);
        return nextOffset <= data.Length;
    }

    private static int Align4(int n) => (n + 3) & ~3;
}
