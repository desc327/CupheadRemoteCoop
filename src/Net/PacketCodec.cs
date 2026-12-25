using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace CupheadRemoteCoop.Net
{
    /// <summary>
    /// Zero-allocation little-endian binary writer with optional GZip compression for large payloads (SaveSync).
    /// </summary>
    public sealed class PacketWriter
    {
        public const byte Magic0 = 0x43; // 'C'
        public const byte Magic1 = 0x52; // 'R'
        public const byte ProtocolVersion = 2;

        private byte[] _buffer;
        private int _pos;

        public PacketWriter(int initialCapacity = 1024)
        {
            _buffer = new byte[initialCapacity];
        }

        public byte[] Buffer { get { return _buffer; } }
        public int Length { get { return _pos; } }

        public void Begin(PacketType type)
        {
            _pos = 0;
            WriteByte(Magic0);
            WriteByte(Magic1);
            WriteByte(ProtocolVersion);
            WriteByte((byte)type);
        }

        private void Ensure(int extra)
        {
            int needed = _pos + extra;
            if (needed <= _buffer.Length) return;
            int newCap = _buffer.Length * 2;
            while (newCap < needed) newCap *= 2;
            byte[] next = new byte[newCap];
            System.Buffer.BlockCopy(_buffer, 0, next, 0, _pos);
            _buffer = next;
        }

        public void WriteByte(byte v)
        {
            Ensure(1);
            _buffer[_pos++] = v;
        }

        public void WriteSByte(sbyte v)
        {
            WriteByte((byte)v);
        }

        public void WriteBool(bool v)
        {
            WriteByte(v ? (byte)1 : (byte)0);
        }

        public void WriteUInt16(ushort v)
        {
            Ensure(2);
            _buffer[_pos++] = (byte)(v & 0xFF);
            _buffer[_pos++] = (byte)((v >> 8) & 0xFF);
        }

        public void WriteInt32(int v)
        {
            Ensure(4);
            _buffer[_pos++] = (byte)(v & 0xFF);
            _buffer[_pos++] = (byte)((v >> 8) & 0xFF);
            _buffer[_pos++] = (byte)((v >> 16) & 0xFF);
            _buffer[_pos++] = (byte)((v >> 24) & 0xFF);
        }

        public void WriteUInt32(uint v)
        {
            WriteInt32((int)v);
        }

        public void WriteInt64(long v)
        {
            Ensure(8);
            for (int i = 0; i < 8; i++)
            {
                _buffer[_pos++] = (byte)((v >> (i * 8)) & 0xFF);
            }
        }

        public void WriteSingle(float v)
        {
            byte[] bytes = BitConverter.GetBytes(v);
            Ensure(4);
            _buffer[_pos++] = bytes[0];
            _buffer[_pos++] = bytes[1];
            _buffer[_pos++] = bytes[2];
            _buffer[_pos++] = bytes[3];
        }

        public void WriteBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                WriteInt32(0);
                return;
            }
            WriteInt32(bytes.Length);
            Ensure(bytes.Length);
            System.Buffer.BlockCopy(bytes, 0, _buffer, _pos, bytes.Length);
            _pos += bytes.Length;
        }

        public void WriteString(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                WriteInt32(0);
                return;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            WriteBytes(utf8);
        }

        public void WriteCompressedString(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                WriteInt32(0);
                return;
            }
            byte[] raw = Encoding.UTF8.GetBytes(s);
            byte[] compressed = Compress(raw);
            WriteBytes(compressed);
        }

        public static byte[] Compress(byte[] raw)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(ms, CompressionMode.Compress, true))
                {
                    gz.Write(raw, 0, raw.Length);
                }
                return ms.ToArray();
            }
        }

        public static byte[] Decompress(byte[] data, int offset, int count)
        {
            using (MemoryStream src = new MemoryStream(data, offset, count))
            using (GZipStream gz = new GZipStream(src, CompressionMode.Decompress))
            using (MemoryStream dst = new MemoryStream())
            {
                byte[] buf = new byte[2048];
                int read;
                while ((read = gz.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, read);
                }
                return dst.ToArray();
            }
        }
    }

    public struct PacketReader
    {
        private readonly byte[] _buffer;
        private readonly int _length;
        private int _pos;

        public PacketReader(byte[] buffer, int length)
        {
            _buffer = buffer;
            _length = length;
            _pos = 0;
        }

        public int Remaining { get { return _length - _pos; } }

        public bool TryReadHeader(out PacketType type)
        {
            type = 0;
            if (_length < 4) return false;
            if (_buffer[0] != PacketWriter.Magic0 || _buffer[1] != PacketWriter.Magic1) return false;
            if (_buffer[2] != PacketWriter.ProtocolVersion) return false;
            type = (PacketType)_buffer[3];
            _pos = 4;
            return true;
        }

        public byte ReadByte()
        {
            if (_pos + 1 > _length) return 0;
            return _buffer[_pos++];
        }

        public sbyte ReadSByte()
        {
            return (sbyte)ReadByte();
        }

        public bool ReadBool()
        {
            return ReadByte() != 0;
        }

        public ushort ReadUInt16()
        {
            if (_pos + 2 > _length) return 0;
            ushort v = (ushort)(_buffer[_pos] | (_buffer[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public int ReadInt32()
        {
            if (_pos + 4 > _length) return 0;
            int v = _buffer[_pos]
                | (_buffer[_pos + 1] << 8)
                | (_buffer[_pos + 2] << 16)
                | (_buffer[_pos + 3] << 24);
            _pos += 4;
            return v;
        }

        public uint ReadUInt32()
        {
            return (uint)ReadInt32();
        }

        public long ReadInt64()
        {
            if (_pos + 8 > _length) return 0;
            long v = 0;
            for (int i = 0; i < 8; i++)
            {
                v |= ((long)_buffer[_pos + i]) << (i * 8);
            }
            _pos += 8;
            return v;
        }

        public float ReadSingle()
        {
            if (_pos + 4 > _length) return 0f;
            float v = BitConverter.ToSingle(_buffer, _pos);
            _pos += 4;
            return v;
        }

        public string ReadString()
        {
            int len = ReadInt32();
            if (len <= 0 || _pos + len > _length) return string.Empty;
            string s = Encoding.UTF8.GetString(_buffer, _pos, len);
            _pos += len;
            return s;
        }

        public string ReadCompressedString()
        {
            int len = ReadInt32();
            if (len <= 0 || _pos + len > _length) return string.Empty;
            try
            {
                byte[] raw = PacketWriter.Decompress(_buffer, _pos, len);
                _pos += len;
                return Encoding.UTF8.GetString(raw);
            }
            catch
            {
                _pos += len;
                return string.Empty;
            }
        }
    }
}
