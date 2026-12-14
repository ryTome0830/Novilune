using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Novilune
{
    /// <summary>
    /// 8-bit OpCode の 1 対 1 シャッフル（スクランブル）変換表。
    /// ビルドごとのシード値から全単射（256 要素）を決定論的に生成し、.nlc バイナリの難読化・改ざん防止に使う。
    /// </summary>
    public sealed class OpCodeScrambler
    {
        readonly byte[] _encodeMap;
        readonly byte[] _decodeMap;

        public ulong Seed { get; }
        public uint Fingerprint { get; }
        public bool IsIdentity { get; }

        public static OpCodeScrambler Identity { get; } = CreateIdentity();

        OpCodeScrambler(byte[] encodeMap, byte[] decodeMap, ulong seed, bool isIdentity)
        {
            _encodeMap = encodeMap;
            _decodeMap = decodeMap;
            Seed = seed;
            IsIdentity = isIdentity;
            Fingerprint = ComputeFingerprint(encodeMap);
        }

        static OpCodeScrambler CreateIdentity()
        {
            var map = new byte[256];
            for (var i = 0; i < 256; i++) { map[i] = (byte)i; }
            return new OpCodeScrambler(map, map, 0UL, isIdentity: true);
        }

        /// <summary>
        /// 64-bit シードから決定論的な 256 要素 Fisher-Yates シャッフル表を生成する。
        /// </summary>
        public static OpCodeScrambler FromSeed(ulong seed)
        {
            var encode = new byte[256];
            for (var i = 0; i < 256; i++) { encode[i] = (byte)i; }

            var state = seed ^ 0x9E3779B97F4A7C15UL;
            for (var i = 255; i > 0; i--)
            {
                var j = (int)(SplitMix64(ref state) % (ulong)(i + 1));
                (encode[i], encode[j]) = (encode[j], encode[i]);
            }

            var decode = new byte[256];
            for (var i = 0; i < 256; i++)
            {
                decode[encode[i]] = (byte)i;
            }

            return new OpCodeScrambler(encode, decode, seed, isIdentity: false);
        }

        public byte EncodeOp(byte rawOp) => _encodeMap[rawOp];
        public byte DecodeOp(byte scrambledOp) => _decodeMap[scrambledOp];

        public uint EncodeInstruction(Instruction instruction)
        {
            var raw = instruction.Raw;
            var op = _encodeMap[raw & 0xFFu];
            return (raw & 0xFFFF_FF00u) | op;
        }

        public Instruction DecodeInstruction(uint encoded)
        {
            var op = _decodeMap[encoded & 0xFFu];
            return new Instruction((encoded & 0xFFFF_FF00u) | op);
        }

        static ulong SplitMix64(ref ulong x)
        {
            var z = unchecked(x += 0x9E3779B97F4A7C15UL);
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
            return z ^ (z >> 31);
        }

        static uint ComputeFingerprint(byte[] map)
        {
            // FNV-1a 32-bit
            var hash = 2166136261u;
            for (var i = 0; i < map.Length; i++)
            {
                hash ^= map[i];
                hash = unchecked(hash * 16777619u);
            }
            return hash;
        }
    }

    /// <summary>
    /// Novilune バイトコードバイナリ（<c>.nlc</c>）のシリアライザ／デシリアライザ。
    /// すべてのマルチバイト値は Little-Endian 固定（x64 / ARM64 / WebGL 互換）。
    /// </summary>
    public static class NoviluneBinary
    {
        public const byte FormatVersion = 1;
        const int MaxNestingDepth = 128;

        const byte Magic0 = 0x1B;
        const byte Magic1 = (byte)'N';
        const byte Magic2 = (byte)'L';
        const byte Magic3 = (byte)'C';

        const byte FlagEmbeddedSeed = 1 << 0; // ヘッダに 8-byte シードを埋め込み（単体ロード可能）
        const byte FlagExternalKey = 1 << 1;  // ヘッダに 4-byte フィンガープリントのみ（ビルド秘密鍵必須）
        const byte FlagStripped = 1 << 2;     // ソース名等のデバッグ情報を除去済み

        const byte ConstNil = 0;
        const byte ConstBool = 1;
        const byte ConstInt = 2;
        const byte ConstNumber = 3;
        const byte ConstString = 4;

        /// <summary>
        /// <see cref="LuaPrototype"/> を .nlc バイト配列へシリアライズする。
        /// </summary>
        /// <param name="prototype">書き出すルートプロトタイプ。</param>
        /// <param name="scrambler">OpCode シャッフル変換表（null ならシャッフルなし）。</param>
        /// <param name="embedSeed">true ならヘッダにシードを埋め込み、false なら外部鍵方式（フィンガープリントのみ）にする。</param>
        /// <param name="stripDebugInfo">true ならソース名などのデバッグ情報を除去する。</param>
        public static byte[] Save(
            LuaPrototype prototype,
            OpCodeScrambler? scrambler = null,
            bool embedSeed = true,
            bool stripDebugInfo = false)
        {
            using MemoryStream ms = new();
            Save(ms, prototype, scrambler, embedSeed, stripDebugInfo);
            return ms.ToArray();
        }

        /// <summary>
        /// <see cref="LuaPrototype"/> をストリームへ .nlc 形式で書き出す。
        /// </summary>
        public static void Save(
            Stream destination,
            LuaPrototype prototype,
            OpCodeScrambler? scrambler = null,
            bool embedSeed = true,
            bool stripDebugInfo = false)
        {
            if (destination is null) { throw new ArgumentNullException(nameof(destination)); }
            if (prototype is null) { throw new ArgumentNullException(nameof(prototype)); }

            var activeScrambler = scrambler ?? OpCodeScrambler.Identity;
            byte flags = 0;
            if (!activeScrambler.IsIdentity)
            {
                flags |= embedSeed ? FlagEmbeddedSeed : FlagExternalKey;
            }
            if (stripDebugInfo)
            {
                flags |= FlagStripped;
            }

            // ヘッダ: Magic(4) + Version(1) + Flags(1) + [Seed(8) | Fingerprint(4)]
            Span<byte> header = stackalloc byte[6];
            header[0] = Magic0;
            header[1] = Magic1;
            header[2] = Magic2;
            header[3] = Magic3;
            header[4] = FormatVersion;
            header[5] = flags;
            destination.Write(header);

            if ((flags & FlagEmbeddedSeed) != 0)
            {
                WriteUInt64(destination, activeScrambler.Seed);
            }
            else if ((flags & FlagExternalKey) != 0)
            {
                WriteUInt32(destination, activeScrambler.Fingerprint);
            }

            WritePrototype(destination, prototype, activeScrambler, stripDebugInfo, depth: 0);
        }

        /// <summary>
        /// .nlc バイト配列を 1 byte = 1 char (Latin-1) の無損失な Lua 文字列へ変換する（load(..., "b") 用ヘルパ）。
        /// </summary>
        public static string ToBinaryLuaString(byte[] nlcBytes)
        {
            if (nlcBytes is null) { throw new ArgumentNullException(nameof(nlcBytes)); }
            return LuaUtf8Bytes.FromBytes(nlcBytes);
        }

        /// <summary>
        /// バイナリ Lua 文字列が 0x1B (ESC) バイナリ署名で始まるかを判定する（Lua 5.3 準拠）。
        /// </summary>
        internal static bool HasBinaryHeader(string chunk)
            => chunk.Length >= 1 && chunk[0] == (char)Magic0;

        /// <summary>
        /// バイナリ Lua 文字列（PEP-383 バイト列）から元のバイト配列を復元する。
        /// </summary>
        internal static bool TryExtractBinaryBytes(string chunk, out byte[] bytes)
        {
            bytes = LuaUtf8Bytes.GetBytes(chunk);
            return true;
        }

        /// <summary>
        /// .nlc バイト列から <see cref="LuaPrototype"/> を復元する。
        /// </summary>
        public static LuaPrototype Load(byte[] data, OpCodeScrambler? scrambler = null)
        {
            if (data is null) { throw new ArgumentNullException(nameof(data)); }
            return Load(new ReadOnlySpan<byte>(data), scrambler);
        }

        /// <summary>
        /// ストリームから .nlc バイナリを読み込んで <see cref="LuaPrototype"/> を復元する。
        /// </summary>
        public static LuaPrototype Load(Stream source, OpCodeScrambler? scrambler = null)
        {
            if (source is null) { throw new ArgumentNullException(nameof(source)); }
            using MemoryStream ms = new();
            source.CopyTo(ms);
            return Load(new ReadOnlySpan<byte>(ms.GetBuffer(), 0, (int)ms.Length), scrambler);
        }

        /// <summary>
        /// ゼロコピーの <see cref="ReadOnlySpan{T}"/> から .nlc バイナリをデシリアライズする。
        /// </summary>
        public static LuaPrototype Load(ReadOnlySpan<byte> data, OpCodeScrambler? scrambler = null)
        {
            var reader = new BinaryReaderSpan(data);

            if (reader.Remaining < 6)
            {
                throw new InvalidDataException("Invalid .nlc binary: truncated header.");
            }

            if (reader.ReadByte() != Magic0
                || reader.ReadByte() != Magic1
                || reader.ReadByte() != Magic2
                || reader.ReadByte() != Magic3)
            {
                throw new InvalidDataException("Invalid .nlc binary: bad magic header.");
            }

            var version = reader.ReadByte();
            if (version != FormatVersion)
            {
                throw new InvalidDataException($"Unsupported .nlc format version: {version} (expected {FormatVersion}).");
            }

            var flags = reader.ReadByte();
            OpCodeScrambler activeScrambler;

            if ((flags & FlagEmbeddedSeed) != 0)
            {
                var seed = reader.ReadUInt64();
                activeScrambler = OpCodeScrambler.FromSeed(seed);
            }
            else if ((flags & FlagExternalKey) != 0)
            {
                var expectedFp = reader.ReadUInt32();
                if (scrambler is null || scrambler.IsIdentity)
                {
                    throw new InvalidDataException("This .nlc binary requires an external OpCodeScrambler key.");
                }
                if (scrambler.Fingerprint != expectedFp)
                {
                    throw new InvalidDataException("OpCodeScrambler key mismatch (fingerprint verification failed).");
                }
                activeScrambler = scrambler;
            }
            else
            {
                activeScrambler = OpCodeScrambler.Identity;
            }

            var stripped = (flags & FlagStripped) != 0;
            var stringPool = new Dictionary<string, string>(StringComparer.Ordinal);
            var proto = ReadPrototype(ref reader, activeScrambler, stripped, stringPool, depth: 0);
            if (reader.Remaining != 0)
            {
                throw new InvalidDataException($"Invalid .nlc binary: {reader.Remaining} unexpected trailing byte(s).");
            }

            BytecodeVerifier.Verify(proto);
            return proto;
        }

        static void WritePrototype(Stream dst, LuaPrototype proto, OpCodeScrambler scrambler, bool stripDebugInfo, int depth)
        {
            if (depth > MaxNestingDepth)
            {
                throw new InvalidDataException("Prototype nesting depth exceeds limit.");
            }

            WriteString(dst, stripDebugInfo ? string.Empty : proto.SourceName);
            dst.WriteByte(proto.NumParams);
            dst.WriteByte(proto.MaxStackSize);
            dst.WriteByte(proto.IsVararg ? (byte)1 : (byte)0);

            // 命令列
            WriteInt32(dst, proto.Code.Length);
            for (var i = 0; i < proto.Code.Length; i++)
            {
                var raw = scrambler.IsIdentity ? proto.Code[i].Raw : scrambler.EncodeInstruction(proto.Code[i]);
                WriteUInt32(dst, raw);
            }

            // 定数プール
            WriteInt32(dst, proto.Constants.Length);
            for (var i = 0; i < proto.Constants.Length; i++)
            {
                var c = proto.Constants[i];
                switch (c.Type)
                {
                    case LuaType.Nil:
                        dst.WriteByte(ConstNil);
                        break;
                    case LuaType.Boolean:
                        dst.WriteByte(ConstBool);
                        dst.WriteByte(c.AsBoolean ? (byte)1 : (byte)0);
                        break;
                    case LuaType.Integer:
                        dst.WriteByte(ConstInt);
                        WriteInt64(dst, c.AsInteger);
                        break;
                    case LuaType.Number:
                        dst.WriteByte(ConstNumber);
                        WriteInt64(dst, BitConverter.DoubleToInt64Bits(c.AsNumber));
                        break;
                    case LuaType.String:
                        dst.WriteByte(ConstString);
                        WriteString(dst, (string)c.AsObject!);
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported constant type in prototype: {c.Type}");
                }
            }

            // Upvalue 記述子
            WriteInt32(dst, proto.Upvalues.Length);
            for (var i = 0; i < proto.Upvalues.Length; i++)
            {
                dst.WriteByte(proto.Upvalues[i].InStack ? (byte)1 : (byte)0);
                dst.WriteByte(proto.Upvalues[i].Index);
            }

            // 子プロトタイプ
            WriteInt32(dst, proto.ChildPrototypes.Length);
            for (var i = 0; i < proto.ChildPrototypes.Length; i++)
            {
                WritePrototype(dst, proto.ChildPrototypes[i], scrambler, stripDebugInfo, depth + 1);
            }

            // 行番号・Upvalue 名デバッグ情報（strip 時は 0 バイト）
            if (!stripDebugInfo)
            {
                WriteInt32(dst, proto.LineDefined);
                WriteInt32(dst, proto.LineInfo.Length);
                for (var i = 0; i < proto.LineInfo.Length; i++)
                {
                    WriteInt32(dst, proto.LineInfo[i]);
                }

                WriteInt32(dst, proto.UpvalueNames.Length);
                for (var i = 0; i < proto.UpvalueNames.Length; i++)
                {
                    WriteString(dst, proto.UpvalueNames[i]);
                }
            }
        }

        static LuaPrototype ReadPrototype(ref BinaryReaderSpan reader, OpCodeScrambler scrambler, bool stripped, Dictionary<string, string> stringPool, int depth)
        {
            if (depth > MaxNestingDepth)
            {
                throw new InvalidDataException("Prototype nesting depth exceeds limit.");
            }

            var sourceName = reader.ReadString();
            if (sourceName.Length == 0) { sourceName = "<binary>"; }

            var numParams = reader.ReadByte();
            var maxStackSize = reader.ReadByte();
            var isVararg = reader.ReadByte() != 0;

            // 命令列
            var codeCount = reader.ReadNonNegativeCount(bytesPerItem: 4);
            var code = codeCount == 0 ? Array.Empty<Instruction>() : new Instruction[codeCount];
            for (var i = 0; i < codeCount; i++)
            {
                var raw = reader.ReadUInt32();
                code[i] = scrambler.IsIdentity ? new Instruction(raw) : scrambler.DecodeInstruction(raw);
            }

            // 定数プール
            var constCount = reader.ReadNonNegativeCount(bytesPerItem: 1);
            var constants = constCount == 0 ? Array.Empty<LuaValue>() : new LuaValue[constCount];
            for (var i = 0; i < constCount; i++)
            {
                var tag = reader.ReadByte();
                constants[i] = tag switch
                {
                    ConstNil => LuaValue.Nil,
                    ConstBool => LuaValue.FromBoolean(reader.ReadByte() != 0),
                    ConstInt => new LuaValue(reader.ReadInt64()),
                    ConstNumber => new LuaValue(BitConverter.Int64BitsToDouble(reader.ReadInt64())),
                    ConstString => new LuaValue(DeduplicateString(reader.ReadString(), stringPool)),
                    _ => throw new InvalidDataException($"Unknown constant tag in .nlc binary: {tag}"),
                };
            }

            // Upvalue 記述子
            var upvalCount = reader.ReadNonNegativeCount(bytesPerItem: 2);
            var upvalues = upvalCount == 0 ? Array.Empty<UpvalueDesc>() : new UpvalueDesc[upvalCount];
            for (var i = 0; i < upvalCount; i++)
            {
                var inStack = reader.ReadByte() != 0;
                var idx = reader.ReadByte();
                upvalues[i] = new UpvalueDesc(inStack, idx);
            }

            // 子プロトタイプ
            var childCount = reader.ReadNonNegativeCount(bytesPerItem: 1);
            var children = childCount == 0 ? Array.Empty<LuaPrototype>() : new LuaPrototype[childCount];
            for (var i = 0; i < childCount; i++)
            {
                children[i] = ReadPrototype(ref reader, scrambler, stripped, stringPool, depth + 1);
            }

            var lineDefined = 0;
            var lineInfo = Array.Empty<int>();
            var upvalueNames = Array.Empty<string>();
            if (!stripped)
            {
                lineDefined = reader.ReadInt32();
                var lineCount = reader.ReadNonNegativeCount(bytesPerItem: 4);
                lineInfo = lineCount == 0 ? Array.Empty<int>() : new int[lineCount];
                for (var i = 0; i < lineCount; i++)
                {
                    lineInfo[i] = reader.ReadInt32();
                }

                var upvalNameCount = reader.ReadNonNegativeCount(bytesPerItem: 4);
                upvalueNames = upvalNameCount == 0 ? Array.Empty<string>() : new string[upvalNameCount];
                for (var i = 0; i < upvalNameCount; i++)
                {
                    upvalueNames[i] = reader.ReadString();
                }
            }

            return new LuaPrototype(
                code: code,
                constants: constants,
                childPrototypes: children,
                numParams: numParams,
                maxStackSize: maxStackSize,
                sourceName: sourceName,
                upvalues: upvalues,
                isVararg: isVararg,
                lineDefined: lineDefined,
                lineInfo: lineInfo,
                upvalueNames: upvalueNames);
        }

        static string DeduplicateString(string s, Dictionary<string, string> pool)
        {
            if (pool.TryGetValue(s, out var existing))
            {
                return existing;
            }
            pool[s] = s;
            return s;
        }

        static void WriteInt32(Stream dst, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            dst.Write(buf);
        }

        static void WriteUInt32(Stream dst, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            dst.Write(buf);
        }

        static void WriteInt64(Stream dst, long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buf, value);
            dst.Write(buf);
        }

        static void WriteUInt64(Stream dst, ulong value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
            dst.Write(buf);
        }

        static void WriteString(Stream dst, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteInt32(dst, 0);
                return;
            }

            var bytes = LuaUtf8Bytes.GetBytes(value);
            WriteInt32(dst, bytes.Length);
            dst.Write(bytes, 0, bytes.Length);
        }

        ref struct BinaryReaderSpan
        {
            readonly ReadOnlySpan<byte> _data;
            int _pos;

            public BinaryReaderSpan(ReadOnlySpan<byte> data)
            {
                _data = data;
                _pos = 0;
            }

            public readonly int Remaining => _data.Length - _pos;

            public byte ReadByte()
            {
                if (_pos >= _data.Length) { throw new InvalidDataException("truncated .nlc binary."); }
                return _data[_pos++];
            }

            public int ReadInt32()
            {
                if (Remaining < 4) { throw new InvalidDataException("truncated .nlc binary."); }
                var v = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_pos, 4));
                _pos += 4;
                return v;
            }

            public uint ReadUInt32()
            {
                if (Remaining < 4) { throw new InvalidDataException("truncated .nlc binary."); }
                var v = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_pos, 4));
                _pos += 4;
                return v;
            }

            public long ReadInt64()
            {
                if (Remaining < 8) { throw new InvalidDataException("truncated .nlc binary."); }
                var v = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_pos, 8));
                _pos += 8;
                return v;
            }

            public ulong ReadUInt64()
            {
                if (Remaining < 8) { throw new InvalidDataException("truncated .nlc binary."); }
                var v = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(_pos, 8));
                _pos += 8;
                return v;
            }

            public int ReadNonNegativeCount(int bytesPerItem)
            {
                var count = ReadInt32();
                if (count < 0 || (long)count * bytesPerItem > Remaining)
                {
                    throw new InvalidDataException($"truncated or corrupted element count in .nlc binary: {count}.");
                }
                return count;
            }

            public string ReadString()
            {
                var byteLen = ReadNonNegativeCount(bytesPerItem: 1);
                if (byteLen == 0) { return string.Empty; }
                var slice = _data.Slice(_pos, byteLen);
                _pos += byteLen;
                return LuaUtf8Bytes.FromBytes(slice);
            }
        }
    }
}
