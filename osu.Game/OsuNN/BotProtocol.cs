// osu-nn fork: side channel protocol v1 (see docs/technical/side-channel.md in the osu-nn-v2 repo).
// One-way: the game publishes state; nothing is ever read back.

using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace osu.Game.OsuNN
{
    public enum BotMessageType : byte
    {
        Hello = 1,
        MapStart = 2,
        Clock = 3,
        Cursor = 4,
        Judgement = 5,
        State = 6,
        Layout = 7,
    }

    public enum BotGameState : byte
    {
        Idle = 0,
        Loading = 1,
        Playing = 2,
        Paused = 3,
        Failed = 4,
        Completed = 5,
        Restart = 6,
        Seek = 7,
        Exited = 8,
    }

    public static class BotProtocol
    {
        public const ushort MAGIC = 0x4E4F;
        public const ushort PROTOCOL_VERSION = 1;
        public const int HEADER_SIZE = 12;

        private static readonly double ns_per_tick = 1e9 / Stopwatch.Frequency;

        /// <summary>
        /// CLOCK_MONOTONIC in nanoseconds (on Linux, <see cref="Stopwatch"/> reads CLOCK_MONOTONIC).
        /// </summary>
        public static long MonotonicNs()
        {
            long ticks = Stopwatch.GetTimestamp();
            return Stopwatch.Frequency == 1_000_000_000 ? ticks : (long)(ticks * ns_per_tick);
        }

        public static void WriteHeader(Span<byte> dest, BotMessage message, uint seq)
        {
            BitConverter.TryWriteBytes(dest[..2], MAGIC);
            dest[2] = (byte)message.Type;
            dest[3] = message.Version;
            BitConverter.TryWriteBytes(dest.Slice(4, 4), (uint)message.Payload.Length);
            BitConverter.TryWriteBytes(dest.Slice(8, 4), seq);
        }
    }

    /// <summary>
    /// A message ready to send: type, per-type format version and the encoded payload.
    /// </summary>
    public sealed class BotMessage
    {
        public readonly BotMessageType Type;
        public readonly byte Version;
        public readonly byte[] Payload;

        public BotMessage(BotMessageType type, byte[] payload, byte version = 1)
        {
            Type = type;
            Payload = payload;
            Version = version;
        }
    }

    /// <summary>
    /// Little-endian payload builder.
    /// </summary>
    public sealed class BotPayloadWriter
    {
        private readonly MemoryStream stream = new MemoryStream(64);
        private readonly BinaryWriter writer;

        public BotPayloadWriter()
        {
            if (!BitConverter.IsLittleEndian)
                throw new PlatformNotSupportedException("The bot side channel assumes a little-endian machine.");

            writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        }

        public BotPayloadWriter U8(byte v) { writer.Write(v); return this; }
        public BotPayloadWriter U16(ushort v) { writer.Write(v); return this; }
        public BotPayloadWriter I32(int v) { writer.Write(v); return this; }
        public BotPayloadWriter I64(long v) { writer.Write(v); return this; }
        public BotPayloadWriter F32(float v) { writer.Write(v); return this; }
        public BotPayloadWriter F64(double v) { writer.Write(v); return this; }

        public BotPayloadWriter Bytes(ReadOnlySpan<byte> v)
        {
            writer.Write(v);
            return this;
        }

        /// <summary>u16 byte length + UTF-8 bytes (truncated to 65535 bytes).</summary>
        public BotPayloadWriter Str(string? v)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(v ?? string.Empty);
            int n = Math.Min(bytes.Length, ushort.MaxValue);
            writer.Write((ushort)n);
            writer.Write(bytes, 0, n);
            return this;
        }

        public BotMessage Build(BotMessageType type, byte version = 1)
        {
            writer.Flush();
            return new BotMessage(type, stream.ToArray(), version);
        }
    }
}
