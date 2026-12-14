using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.IL2CPP.CompilerServices;

namespace Novilune
{
    public enum TableNextResult : byte
    {
        Found = 0,
        End = 1,
        InvalidKey = 2,
    }

    /// <summary>
    /// Lua 5.5 のテーブル型（1-based 配列パート ＋ オープンアドレス型フラットハッシュパートのハイブリッド構造）。
    /// - Dictionary&lt;LuaValue, LuaValue&gt; および EqualityComparer 仮想ディスパッチを排除し、
    ///   2 の累乗サイズ配列 + キャッシュ済みハッシュコード + ReferenceEquals 優先一致で IL2CPP / AOT を高速化。
    /// - __index / __newindex のメタ値キャッシュにより、多段 OOP 継承チェーンと既存フィールド上書きを単一プローブで解決する。
    /// </summary>
    public sealed class LuaTable
    {
        static readonly LuaValue ModeMetaKey = new("__mode");
        const byte WeakKeysFlag = 1;
        const byte WeakValuesFlag = 2;
        const int MaxInlineMetaHops = 16;
        const int MaxArrayCapacity = 16 * 1024 * 1024;
        const int MaxHashCapacity = 16 * 1024 * 1024;

        struct HashEntry
        {
            public LuaValue Key;
            public LuaValue Value;
            public int HashCode; // 0 = 空スロット、!= 0 = 占有（Value.IsNil ならトゥームストーン）
        }

        sealed class WeakRefBox
        {
            readonly WeakReference<object> _weakRef;
            readonly int _hashCode;

            public WeakRefBox(object target)
            {
                _weakRef = new WeakReference<object>(target);
                _hashCode = RuntimeHelpers.GetHashCode(target);
            }

            public bool TryGetTarget(out object? target) => _weakRef.TryGetTarget(out target);

            public override int GetHashCode() => _hashCode;

            public override bool Equals(object? obj)
            {
                if (ReferenceEquals(this, obj)) { return true; }
                if (obj is WeakRefBox other)
                {
                    return _weakRef.TryGetTarget(out var a)
                        && other._weakRef.TryGetTarget(out var b)
                        && ReferenceEquals(a, b);
                }
                return false;
            }
        }

        LuaValue[] _array;
        HashEntry[]? _entries;
        Dictionary<WeakRefBox, LuaValue>? _weakKeyHash;
        LuaTable? _metatable;
        LuaValue _cachedIndexMeta;    // "__index" 値の高速キャッシュ（弱参照テーブル時は無効化）
        LuaValue _cachedNewIndexMeta; // "__newindex" 値の高速キャッシュ（弱参照テーブル時は無効化）
        int _entryCount;              // 占有スロット数（生存 + トゥームストーン）
        int _deadHashCount;           // トゥームストーン数
        int _lastNextIndex = -1;      // next() / pairs() 用の O(1) 前回カーソル
        byte _weakFlags;

        /// <summary>
        /// メタテーブル（通常の LuaTable の入れ子として保持）。
        /// __mode に 'k' / 'v' が含まれる場合は弱参照テーブルモードを有効化する。
        /// </summary>
        public LuaTable? Metatable
        {
            get => _metatable;
            set
            {
                _metatable = value;
                UpdateWeakMode(value);
            }
        }

        public int ArrayCapacity => _array.Length;
        public int HashCount => _entryCount - _deadHashCount;

        public LuaTable(int arrayCapacity = 0, int hashCapacity = 0)
        {
            _array = arrayCapacity > 0 ? new LuaValue[arrayCapacity] : Array.Empty<LuaValue>();
            if (hashCapacity > 0)
            {
                _entries = new HashEntry[ComputeHashCapacity(hashCapacity)];
            }
        }

        // ============================================================
        // 文字列フィールド専用高速パス（GetField / SetField / GetSelf / GetTableUpvalue / SetTableUpvalue）
        // ============================================================

        /// <summary>
        /// 定数文字列キー専用の超高速取得（ハッシュ計算済み・多段 __index 継承チェーンをインライン解決）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        internal bool TryGetStringFieldInto(string key, int nonZeroHash, ref LuaValue destination)
        {
            if (_weakFlags != 0)
            {
                return TryRawGetWeakInto(new LuaValue(key), ref destination);
            }

            var entries = _entries;
            if (entries is not null)
            {
                var mask = entries.Length - 1;
                var idx = nonZeroHash & mask;
                while (true)
                {
                    ref var e = ref entries[idx];
                    var eh = e.HashCode;
                    if (eh == 0) { break; }
                    if (eh == nonZeroHash)
                    {
                        var kObj = e.Key.AsObject;
                        if (ReferenceEquals(kObj, key) || (kObj is string ks && string.Equals(ks, key, StringComparison.Ordinal)))
                        {
                            if (!e.Value.IsNil)
                            {
                                destination = e.Value;
                                return true;
                            }
                            break;
                        }
                    }
                    idx = (idx + 1) & mask;
                }
            }

            var mt = _metatable;
            if (mt is null)
            {
                destination = LuaValue.Nil;
                return true;
            }

            return TryGetStringFieldFromMetaChain(mt, key, nonZeroHash, ref destination);
        }

        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        static bool TryGetStringFieldFromMetaChain(LuaTable mt, string key, int nonZeroHash, ref LuaValue destination)
        {
            // 最大 16 段までの純テーブル __index 継承チェーン（Entity -> Actor -> Player 等）をゼロフォールバック解決
            for (var hop = 0; hop < MaxInlineMetaHops; hop++)
            {
                if (mt._weakFlags != 0)
                {
                    return false;
                }

                var idxMeta = mt._cachedIndexMeta;
                if (idxMeta.IsNil)
                {
                    destination = LuaValue.Nil;
                    return true;
                }

                if (idxMeta.AsObject is not LuaTable idxTbl || idxTbl._weakFlags != 0)
                {
                    return false;
                }

                var entries = idxTbl._entries;
                if (entries is not null)
                {
                    var mask = entries.Length - 1;
                    var idx = nonZeroHash & mask;
                    while (true)
                    {
                        ref var e = ref entries[idx];
                        var eh = e.HashCode;
                        if (eh == 0) { break; }
                        if (eh == nonZeroHash)
                        {
                            var kObj = e.Key.AsObject;
                            if (ReferenceEquals(kObj, key) || (kObj is string ks && string.Equals(ks, key, StringComparison.Ordinal)))
                            {
                                if (!e.Value.IsNil)
                                {
                                    destination = e.Value;
                                    return true;
                                }
                                break;
                            }
                        }
                        idx = (idx + 1) & mask;
                    }
                }

                mt = idxTbl._metatable!;
                if (mt is null)
                {
                    destination = LuaValue.Nil;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 定数文字列キー専用の単一プローブ書き込み（SetField / SetTableUpvalue 向け）。
        /// 既存非 nil エントリはその場で即上書き（__newindex 不要）、未登録でも __newindex 無しならそのまま挿入。
        /// __newindex メタメソッドを起動すべき場合のみ false を返す。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        internal bool TrySetStringField(string key, int nonZeroHash, in LuaValue value)
        {
            if (_weakFlags != 0)
            {
                return TrySetStringFieldSlow(key, nonZeroHash, in value);
            }

            var entries = _entries;
            if (entries is not null)
            {
                var mask = entries.Length - 1;
                var idx = nonZeroHash & mask;
                var firstTombstone = -1;

                while (true)
                {
                    ref var e = ref entries[idx];
                    var eh = e.HashCode;
                    if (eh == 0)
                    {
                        // 未登録キー: __newindex の有無を確認
                        var mt = _metatable;
                        if (mt is not null && (mt._weakFlags != 0 || !mt._cachedNewIndexMeta.IsNil))
                        {
                            return false;
                        }

                        if (value.IsNil)
                        {
                            return true;
                        }

                        if (firstTombstone >= 0)
                        {
                            ref var tomb = ref entries[firstTombstone];
                            tomb.Key = new LuaValue(key);
                            tomb.Value = value;
                            tomb.HashCode = nonZeroHash;
                            _deadHashCount--;
                            UpdateMetaFieldCacheIfNeeded(key, value);
                            return true;
                        }

                        if ((_entryCount + 1) * 4 > entries.Length * 3)
                        {
                            RehashForInsert();
                            InsertNewStringEntry(key, nonZeroHash, value);
                            return true;
                        }

                        e.Key = new LuaValue(key);
                        e.Value = value;
                        e.HashCode = nonZeroHash;
                        _entryCount++;
                        UpdateMetaFieldCacheIfNeeded(key, value);
                        return true;
                    }

                    if (eh == nonZeroHash)
                    {
                        var kObj = e.Key.AsObject;
                        if (ReferenceEquals(kObj, key) || (kObj is string ks && string.Equals(ks, key, StringComparison.Ordinal)))
                        {
                            if (e.Value.IsNil)
                            {
                                // トゥームストーン（実質未登録）: __newindex を確認
                                var mt = _metatable;
                                if (mt is not null && (mt._weakFlags != 0 || !mt._cachedNewIndexMeta.IsNil))
                                {
                                    return false;
                                }
                                if (!value.IsNil)
                                {
                                    e.Value = value;
                                    _deadHashCount--;
                                    UpdateMetaFieldCacheIfNeeded(key, value);
                                }
                                return true;
                            }

                            // 既存キーの上書き（Lua 仕様: メタテーブルがあっても __newindex は呼ばない）
                            e.Value = value;
                            if (value.IsNil)
                            {
                                _deadHashCount++;
                                ClearMetaFieldCacheIfNeeded(key);
                            }
                            else
                            {
                                UpdateMetaFieldCacheIfNeeded(key, value);
                            }
                            return true;
                        }
                    }
                    else if (firstTombstone < 0 && e.Value.IsNil)
                    {
                        firstTombstone = idx;
                    }

                    idx = (idx + 1) & mask;
                }
            }

            // ハッシュパート未確保時
            var meta = _metatable;
            if (meta is not null && (meta._weakFlags != 0 || !meta._cachedNewIndexMeta.IsNil))
            {
                return false;
            }
            if (value.IsNil)
            {
                return true;
            }
            _entries = new HashEntry[4];
            InsertNewStringEntry(key, nonZeroHash, value);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        bool TrySetStringFieldSlow(string key, int nonZeroHash, in LuaValue value)
        {
            var lvKey = new LuaValue(key);
            if (_metatable is not null && RawGet(lvKey).IsNil)
            {
                if (_metatable._weakFlags != 0 || !_metatable._cachedNewIndexMeta.IsNil)
                {
                    return false;
                }
            }
            TryRawSet(lvKey, value);
            return true;
        }

        // ============================================================
        // 汎用 VM 命令向け高速パス（GetTable / SetTable）
        // ============================================================

        /// <summary>
        /// VM 命令向け高速取得。
        /// 通常テーブルは 0 オーバーヘッド、多段 __index テーブル継承はキャッシュ経由で即解決し、
        /// 弱参照テーブルでは呼び出し元（RunLoopCore）スタックに LuaValue 一時変数を残さないよう NoInlining 経由で書き込む。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        public bool TryRawGetInto(in LuaValue key, ref LuaValue destination)
        {
            if (_weakFlags != 0)
            {
                return TryRawGetWeakInto(in key, ref destination);
            }

            if (key.AsObject is string sKey)
            {
                return TryGetStringFieldInto(sKey, NonZeroHash(sKey.GetHashCode()), ref destination);
            }

            var v = RawGet(key);
            if (!v.IsNil)
            {
                destination = v;
                return true;
            }

            var mt = _metatable;
            if (mt is null)
            {
                destination = LuaValue.Nil;
                return true;
            }

            // 多段 __index 高速パス（OOP メソッドディスパッチ・__index 無しメタテーブルのフォールバック回避）
            for (var hop = 0; hop < MaxInlineMetaHops; hop++)
            {
                if (mt._weakFlags != 0) { return false; }

                var idxMeta = mt._cachedIndexMeta;
                if (idxMeta.IsNil)
                {
                    destination = LuaValue.Nil;
                    return true;
                }

                if (idxMeta.AsObject is not LuaTable idxTbl || idxTbl._weakFlags != 0)
                {
                    return false;
                }

                var inherited = idxTbl.RawGet(key);
                if (!inherited.IsNil)
                {
                    destination = inherited;
                    return true;
                }

                mt = idxTbl._metatable!;
                if (mt is null)
                {
                    destination = LuaValue.Nil;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// SetTable 向けの単一プローブ書き込み（__newindex メタメソッドが必要なら false、キー不正時は invalidKey = true）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        internal bool TrySetWithMetaCheck(in LuaValue key, in LuaValue value, out bool invalidKey)
        {
            invalidKey = false;
            if (_weakFlags == 0)
            {
                // 配列パート高速パス（`arr[i] = v`）
                if (key.IsInteger)
                {
                    var i = key.AsInteger;
                    if (i >= 1 && i <= _array.Length)
                    {
                        var idx = (int)(i - 1);
                        if (!_array[idx].IsNil || _metatable is null || (_metatable._weakFlags == 0 && _metatable._cachedNewIndexMeta.IsNil))
                        {
                            _array[idx] = value;
                            return true;
                        }
                        return false;
                    }
                    if (i == (long)_array.Length + 1L && !value.IsNil)
                    {
                        if (_metatable is null || (_metatable._weakFlags == 0 && _metatable._cachedNewIndexMeta.IsNil))
                        {
                            GrowArray((int)i);
                            _array[(int)(i - 1)] = value;
                            return true;
                        }
                        return false;
                    }
                }
                else if (key.AsObject is string sKey)
                {
                    return TrySetStringField(sKey, NonZeroHash(sKey.GetHashCode()), in value);
                }
            }

            if (_metatable is null || (_metatable._weakFlags == 0 && _metatable._cachedNewIndexMeta.IsNil) || !RawGet(key).IsNil)
            {
                if (!TryRawSet(key, value))
                {
                    invalidKey = true;
                }
                return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        bool TryRawGetWeakInto(in LuaValue key, ref LuaValue destination)
        {
            var v = RawGet(key);
            if (!v.IsNil || _metatable is null)
            {
                destination = v;
                return true;
            }
            return false;
        }

        /// <summary>
        /// rawget(t, key)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        public LuaValue RawGet(LuaValue key)
        {
            if (key.IsNil) { return LuaValue.Nil; }

            if (TryGetArrayIndex(key, out var idx) && (uint)idx < (uint)_array.Length)
            {
                var v = _array[idx];
                if (_weakFlags == 0) { return v; }
                return UnwrapArraySlot(idx, v);
            }

            if ((_weakFlags & WeakKeysFlag) != 0 && IsWeakCollectible(key))
            {
                if (_weakKeyHash is not null)
                {
                    var probe = new WeakRefBox(key.AsObject!);
                    if (_weakKeyHash.TryGetValue(probe, out var wv))
                    {
                        var unwrapped = UnwrapValue(wv);
                        if (unwrapped.IsNil) { _weakKeyHash.Remove(probe); }
                        return unwrapped;
                    }
                }
                return LuaValue.Nil;
            }

            var entries = _entries;
            if (entries is not null)
            {
                var hash = NonZeroHash(key.GetHashCode());
                var mask = entries.Length - 1;
                var slot = hash & mask;
                while (true)
                {
                    ref var e = ref entries[slot];
                    var eh = e.HashCode;
                    if (eh == 0) { break; }
                    if (eh == hash && e.Key.LuaEquals(key))
                    {
                        if (_weakFlags == 0 || e.Value.IsNil) { return e.Value; }
                        var unwrapped = UnwrapValue(e.Value);
                        if (unwrapped.IsNil)
                        {
                            e.Value = LuaValue.Nil;
                            _deadHashCount++;
                        }
                        return unwrapped;
                    }
                    slot = (slot + 1) & mask;
                }
            }

            return LuaValue.Nil;
        }

        /// <summary>
        /// 1-based 整数キー向けの高速パス（配列パートを直接参照）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        public LuaValue RawGetInt(long index)
        {
            if (index >= 1 && index <= _array.Length)
            {
                var v = _array[(int)(index - 1)];
                return _weakFlags == 0 ? v : UnwrapArraySlot((int)(index - 1), v);
            }

            var entries = _entries;
            if (entries is not null)
            {
                var key = new LuaValue(index);
                var hash = NonZeroHash(key.GetHashCode());
                var mask = entries.Length - 1;
                var slot = hash & mask;
                while (true)
                {
                    ref var e = ref entries[slot];
                    var eh = e.HashCode;
                    if (eh == 0) { break; }
                    if (eh == hash && e.Key.IsInteger && e.Key.AsInteger == index)
                    {
                        if (_weakFlags == 0 || e.Value.IsNil) { return e.Value; }
                        var unwrapped = UnwrapValue(e.Value);
                        if (unwrapped.IsNil)
                        {
                            e.Value = LuaValue.Nil;
                            _deadHashCount++;
                        }
                        return unwrapped;
                    }
                    slot = (slot + 1) & mask;
                }
            }

            return LuaValue.Nil;
        }

        /// <summary>
        /// rawset(t, key, value)。キーが nil または NaN の場合は false を返す。
        /// </summary>
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        public bool TryRawSet(LuaValue key, LuaValue value)
        {
            if (key.IsNil || (key.IsNumber && double.IsNaN(key.AsNumber)))
            {
                return false;
            }

            var storedVal = (_weakFlags & WeakValuesFlag) != 0 && !value.IsNil
                ? WrapValue(value)
                : value;

            if (TryGetArrayIndex(key, out var idx))
            {
                if ((uint)idx < (uint)_array.Length)
                {
                    _array[idx] = storedVal;
                    return true;
                }

                if (idx == _array.Length && !value.IsNil)
                {
                    GrowArray(idx + 1);
                    _array[idx] = storedVal;
                    return true;
                }
            }

            if ((_weakFlags & WeakKeysFlag) != 0 && IsWeakCollectible(key))
            {
                var box = new WeakRefBox(key.AsObject!);
                if (value.IsNil)
                {
                    _weakKeyHash?.Remove(box);
                    return true;
                }
                _weakKeyHash ??= new Dictionary<WeakRefBox, LuaValue>();
                _weakKeyHash[box] = storedVal;
                return true;
            }

            var hashKey = NormalizeHashKey(key);
            if (value.IsNil)
            {
                DeleteHashKey(hashKey);
                return true;
            }

            SetHashKey(hashKey, storedVal);
            return true;
        }

        /// <summary>
        /// 1-based 整数キー向けの高速書き込みパス。
        /// </summary>
        public void RawSetInt(long index, LuaValue value)
        {
            var storedVal = (_weakFlags & WeakValuesFlag) != 0 && !value.IsNil
                ? WrapValue(value)
                : value;

            if (index >= 1 && index <= int.MaxValue)
            {
                var idx = (int)(index - 1);
                if ((uint)idx < (uint)_array.Length)
                {
                    _array[idx] = storedVal;
                    return;
                }

                if (idx == _array.Length && !value.IsNil)
                {
                    GrowArray(idx + 1);
                    _array[idx] = storedVal;
                    return;
                }
            }

            LuaValue key = new(index);
            if (value.IsNil)
            {
                DeleteHashKey(key);
                return;
            }

            SetHashKey(key, storedVal);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        void DeleteHashKey(LuaValue hashKey)
        {
            var entries = _entries;
            if (entries is null) { return; }

            var hash = NonZeroHash(hashKey.GetHashCode());
            var mask = entries.Length - 1;
            var slot = hash & mask;
            while (true)
            {
                ref var e = ref entries[slot];
                var eh = e.HashCode;
                if (eh == 0) { return; }
                if (eh == hash && e.Key.LuaEquals(hashKey))
                {
                    if (!e.Value.IsNil)
                    {
                        // pairs / next 走査中の削除を壊さないよう既存キーのみ nil トゥームストーン化（Lua 5.3 準拠）
                        e.Value = LuaValue.Nil;
                        _deadHashCount++;
                        if (hashKey.AsObject is string s)
                        {
                            ClearMetaFieldCacheIfNeeded(s);
                        }
                    }
                    return;
                }
                slot = (slot + 1) & mask;
            }
        }

        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        void SetHashKey(LuaValue hashKey, LuaValue storedVal)
        {
            if (_weakFlags == 0 && hashKey.AsObject is string s)
            {
                UpdateMetaFieldCacheIfNeeded(s, storedVal);
            }

            var hash = NonZeroHash(hashKey.GetHashCode());
            var entries = _entries;
            if (entries is null)
            {
                entries = new HashEntry[4];
                _entries = entries;
                var initSlot = hash & 3;
                entries[initSlot].Key = hashKey;
                entries[initSlot].Value = storedVal;
                entries[initSlot].HashCode = hash;
                _entryCount = 1;
                return;
            }

            var mask = entries.Length - 1;
            var slot = hash & mask;
            var firstTombstone = -1;

            while (true)
            {
                ref var e = ref entries[slot];
                var eh = e.HashCode;
                if (eh == 0)
                {
                    if (firstTombstone >= 0)
                    {
                        ref var tomb = ref entries[firstTombstone];
                        tomb.Key = hashKey;
                        tomb.Value = storedVal;
                        tomb.HashCode = hash;
                        _deadHashCount--;
                        return;
                    }

                    if ((_entryCount + 1) * 4 > entries.Length * 3)
                    {
                        RehashForInsert();
                        InsertNewHashEntry(hashKey, hash, storedVal);
                        return;
                    }

                    e.Key = hashKey;
                    e.Value = storedVal;
                    e.HashCode = hash;
                    _entryCount++;
                    return;
                }

                if (eh == hash && e.Key.LuaEquals(hashKey))
                {
                    if (e.Value.IsNil) { _deadHashCount--; }
                    e.Value = storedVal;
                    return;
                }

                if (firstTombstone < 0 && e.Value.IsNil)
                {
                    firstTombstone = slot;
                }

                slot = (slot + 1) & mask;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        void RehashForInsert()
        {
            var oldEntries = _entries!;
            var liveCount = _entryCount - _deadHashCount;
            // トゥームストーンが大半を占める場合はサイズ据え置きでコンパクションのみ行う
            var newSize = liveCount * 2 < oldEntries.Length
                ? oldEntries.Length
                : (oldEntries.Length < MaxHashCapacity ? oldEntries.Length * 2 : throw new InvalidOperationException("Table hash capacity limit exceeded."));

            var newEntries = new HashEntry[newSize];
            var newMask = newSize - 1;
            var newCount = 0;

            for (var i = 0; i < oldEntries.Length; i++)
            {
                ref var old = ref oldEntries[i];
                if (old.HashCode == 0 || old.Value.IsNil) { continue; }
                if (_weakFlags != 0 && UnwrapValue(old.Value).IsNil) { continue; }

                var slot = old.HashCode & newMask;
                while (newEntries[slot].HashCode != 0)
                {
                    slot = (slot + 1) & newMask;
                }
                newEntries[slot] = old;
                newCount++;
            }

            _entries = newEntries;
            _entryCount = newCount;
            _deadHashCount = 0;
            _lastNextIndex = -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        void InsertNewStringEntry(string key, int nonZeroHash, LuaValue value)
        {
            var entries = _entries!;
            var mask = entries.Length - 1;
            var slot = nonZeroHash & mask;
            while (entries[slot].HashCode != 0)
            {
                slot = (slot + 1) & mask;
            }
            entries[slot].Key = new LuaValue(key);
            entries[slot].Value = value;
            entries[slot].HashCode = nonZeroHash;
            _entryCount++;
            UpdateMetaFieldCacheIfNeeded(key, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        void InsertNewHashEntry(LuaValue hashKey, int nonZeroHash, LuaValue storedVal)
        {
            var entries = _entries!;
            var mask = entries.Length - 1;
            var slot = nonZeroHash & mask;
            while (entries[slot].HashCode != 0)
            {
                slot = (slot + 1) & mask;
            }
            entries[slot].Key = hashKey;
            entries[slot].Value = storedVal;
            entries[slot].HashCode = nonZeroHash;
            _entryCount++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void UpdateMetaFieldCacheIfNeeded(string key, LuaValue value)
        {
            if (key.Length == 7 && key == "__index")
            {
                _cachedIndexMeta = value;
            }
            else if (key.Length == 10 && key == "__newindex")
            {
                _cachedNewIndexMeta = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void ClearMetaFieldCacheIfNeeded(string key)
        {
            if (key.Length == 7 && key == "__index")
            {
                _cachedIndexMeta = LuaValue.Nil;
            }
            else if (key.Length == 10 && key == "__newindex")
            {
                _cachedNewIndexMeta = LuaValue.Nil;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int NonZeroHash(int hash) => hash == 0 ? 1 : hash;

        static int ComputeHashCapacity(int requested)
        {
            long target = ((long)requested * 4L + 2L) / 3L;
            if (target < 4L) { return 4; }
            if (target > MaxHashCapacity) { return MaxHashCapacity; }
            long size = 4L;
            while (size < target) { size <<= 1; }
            return (int)size;
        }

        /// <summary>
        /// Lua 5.5 準拠の長さ演算子 #t（rawlen）。
        /// t[n] ~= nil かつ t[n + 1] == nil となる境界 n を二分探索で返す。
        /// </summary>
        [Il2CppSetOption(Option.NullChecks, false)]
        [Il2CppSetOption(Option.ArrayBoundsChecks, false)]
        public long RawLength()
        {
            var arrayLen = _array.Length;

            if (arrayLen > 0)
            {
                // 配列末尾が nil なら、配列パート内で境界を二分探索 O(log N)
                if (_array[arrayLen - 1].IsNil)
                {
                    var lo = 0;
                    var hi = arrayLen;
                    while (hi - lo > 1)
                    {
                        var mid = lo + ((hi - lo) >> 1);
                        if (_array[mid - 1].IsNil)
                        {
                            hi = mid;
                        }
                        else
                        {
                            lo = mid;
                        }
                    }

                    return lo;
                }

                // 配列が末尾まで埋まっていてハッシュ側に続きが無ければ O(1) で返却
                if (_entryCount - _deadHashCount == 0 || RawGetInt(arrayLen + 1L).IsNil)
                {
                    return arrayLen;
                }
            }
            else if (_entryCount - _deadHashCount == 0 || RawGetInt(1L).IsNil)
            {
                return 0;
            }

            // ハッシュパートに連続する整数キーがある場合は倍々探索 ＋ 二分探索
            var hLo = arrayLen + 1L;
            var hHi = hLo;
            while (!RawGetInt(hHi).IsNil)
            {
                hLo = hHi;
                if (hHi > long.MaxValue / 2)
                {
                    while (hLo < long.MaxValue && !RawGetInt(hLo + 1).IsNil)
                    {
                        hLo++;
                    }
                    return hLo;
                }

                hHi *= 2;
            }

            while (hHi - hLo > 1)
            {
                var mid = hLo + ((hHi - hLo) >> 1);
                if (RawGetInt(mid).IsNil)
                {
                    hHi = mid;
                }
                else
                {
                    hLo = mid;
                }
            }

            return hLo;
        }

        /// <summary>
        /// table.unpack(t, i, j) 向けの Zero-Allocation 範囲コピーヘルパ。
        /// 1-based の startIndex から count 個を destination へ直接書き込む。
        /// </summary>
        public void CopyRangeTo(long startIndex, int count, Span<LuaValue> destination)
        {
            if (count <= 0) { return; }

            if (destination.Length < count)
            {
                throw new ArgumentException("Destination span is shorter than count.", nameof(destination));
            }

            if (_weakFlags == 0 && startIndex >= 1 && startIndex - 1 + count <= _array.Length)
            {
                new ReadOnlySpan<LuaValue>(_array, (int)(startIndex - 1), count).CopyTo(destination);
                return;
            }

            for (var i = 0; i < count; i++)
            {
                destination[i] = RawGetInt(startIndex + i);
            }
        }

        /// <summary>
        /// next(t, prevKey) / pairs(t) 用の次要素取得（ゼロアロケーション・フラット配列直接走査）。
        /// 配列パート [1..Length] を順に走査した後、ハッシュパートを列挙する。
        /// </summary>
        public TableNextResult TryGetNext(LuaValue prevKey, out LuaValue nextKey, out LuaValue nextValue)
        {
            var arrayStart = 0;

            if (!prevKey.IsNil)
            {
                if (TryGetArrayIndex(prevKey, out var arrIdx) && (uint)arrIdx < (uint)_array.Length)
                {
                    arrayStart = arrIdx + 1;
                }
                else if ((_weakFlags & WeakKeysFlag) != 0 && IsWeakCollectible(prevKey))
                {
                    if (_weakKeyHash is null || _weakKeyHash.Count == 0)
                    {
                        nextKey = LuaValue.Nil;
                        nextValue = LuaValue.Nil;
                        return TableNextResult.InvalidKey;
                    }

                    var targetObj = prevKey.AsObject!;
                    var foundWeak = false;
                    foreach (var kv in _weakKeyHash)
                    {
                        if (!kv.Key.TryGetTarget(out var kObj) || kObj is null) { continue; }
                        if (foundWeak)
                        {
                            var v = UnwrapValue(kv.Value);
                            if (v.IsNil) { continue; }
                            nextKey = new LuaValue(kObj);
                            nextValue = v;
                            return TableNextResult.Found;
                        }

                        if (ReferenceEquals(kObj, targetObj))
                        {
                            foundWeak = true;
                        }
                    }

                    nextKey = LuaValue.Nil;
                    nextValue = LuaValue.Nil;
                    return foundWeak ? TableNextResult.End : TableNextResult.InvalidKey;
                }
                else
                {
                    // フラットハッシュ配列から prevKey のスロット位置を O(1) 特定（トゥームストーンも通過可）
                    var entries = _entries;
                    if (entries is null || _entryCount == 0)
                    {
                        nextKey = LuaValue.Nil;
                        nextValue = LuaValue.Nil;
                        return TableNextResult.InvalidKey;
                    }

                    var normalized = NormalizeHashKey(prevKey);
                    var prevIdx = -1;
                    if ((uint)_lastNextIndex < (uint)entries.Length
                        && entries[_lastNextIndex].HashCode != 0
                        && entries[_lastNextIndex].Key.LuaEquals(normalized))
                    {
                        prevIdx = _lastNextIndex;
                    }
                    else
                    {
                        var hash = NonZeroHash(normalized.GetHashCode());
                        var mask = entries.Length - 1;
                        var slot = hash & mask;
                        while (true)
                        {
                            ref var e = ref entries[slot];
                            if (e.HashCode == 0) { break; }
                            if (e.HashCode == hash && e.Key.LuaEquals(normalized))
                            {
                                prevIdx = slot;
                                break;
                            }
                            slot = (slot + 1) & mask;
                        }
                    }

                    if (prevIdx < 0)
                    {
                        nextKey = LuaValue.Nil;
                        nextValue = LuaValue.Nil;
                        return TableNextResult.InvalidKey;
                    }

                    for (var i = prevIdx + 1; i < entries.Length; i++)
                    {
                        ref var e = ref entries[i];
                        if (e.HashCode == 0 || e.Value.IsNil) { continue; }
                        var v = _weakFlags == 0 ? e.Value : UnwrapValue(e.Value);
                        if (v.IsNil) { continue; }
                        _lastNextIndex = i;
                        nextKey = e.Key;
                        nextValue = v;
                        return TableNextResult.Found;
                    }

                    if (_weakKeyHash is not null && _weakKeyHash.Count > 0)
                    {
                        foreach (var kv in _weakKeyHash)
                        {
                            if (!kv.Key.TryGetTarget(out var kObj) || kObj is null) { continue; }
                            var v = UnwrapValue(kv.Value);
                            if (v.IsNil) { continue; }
                            nextKey = new LuaValue(kObj);
                            nextValue = v;
                            return TableNextResult.Found;
                        }
                    }

                    nextKey = LuaValue.Nil;
                    nextValue = LuaValue.Nil;
                    return TableNextResult.End;
                }
            }

            // 配列パートの非 nil 要素を探す
            for (var i = arrayStart; i < _array.Length; i++)
            {
                var v = _weakFlags == 0 ? _array[i] : UnwrapArraySlot(i, _array[i]);
                if (!v.IsNil)
                {
                    nextKey = new LuaValue(i + 1);
                    nextValue = v;
                    return TableNextResult.Found;
                }
            }

            // 配列パート末尾に到達したらフラットハッシュパートの先頭非 nil 要素を返す
            var hashEntries = _entries;
            if (hashEntries is not null && _entryCount > _deadHashCount)
            {
                for (var i = 0; i < hashEntries.Length; i++)
                {
                    ref var e = ref hashEntries[i];
                    if (e.HashCode == 0 || e.Value.IsNil) { continue; }
                    var v = _weakFlags == 0 ? e.Value : UnwrapValue(e.Value);
                    if (v.IsNil) { continue; }
                    _lastNextIndex = i;
                    nextKey = e.Key;
                    nextValue = v;
                    return TableNextResult.Found;
                }
            }

            if (_weakKeyHash is not null && _weakKeyHash.Count > 0)
            {
                foreach (var kv in _weakKeyHash)
                {
                    if (!kv.Key.TryGetTarget(out var kObj) || kObj is null) { continue; }
                    var v = UnwrapValue(kv.Value);
                    if (v.IsNil) { continue; }
                    nextKey = new LuaValue(kObj);
                    nextValue = v;
                    return TableNextResult.Found;
                }
            }

            nextKey = LuaValue.Nil;
            nextValue = LuaValue.Nil;
            return TableNextResult.End;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsWeakCollectible(LuaValue val)
            => val.AsObject is object obj
            && obj is not string
            && !val.IsNumeric
            && !val.IsBoolean;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static LuaValue WrapValue(LuaValue val)
            => IsWeakCollectible(val) ? new LuaValue(new WeakRefBox(val.AsObject!)) : val;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static LuaValue UnwrapValue(LuaValue stored)
        {
            if (stored.AsObject is WeakRefBox box)
            {
                return box.TryGetTarget(out var target) && target is not null
                    ? new LuaValue(target)
                    : LuaValue.Nil;
            }
            return stored;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        LuaValue UnwrapArraySlot(int idx, LuaValue stored)
        {
            if (stored.AsObject is WeakRefBox box)
            {
                if (box.TryGetTarget(out var target) && target is not null)
                {
                    return new LuaValue(target);
                }
                _array[idx] = LuaValue.Nil;
                return LuaValue.Nil;
            }
            return stored;
        }

        void UpdateWeakMode(LuaTable? mt)
        {
            byte newFlags = 0;
            if (mt is not null && mt.RawGet(ModeMetaKey).AsObject is string modeStr)
            {
                if (modeStr.IndexOf('k') >= 0) { newFlags |= WeakKeysFlag; }
                if (modeStr.IndexOf('v') >= 0) { newFlags |= WeakValuesFlag; }
            }

            if (newFlags == _weakFlags) { return; }

            var wasWeakValues = (_weakFlags & WeakValuesFlag) != 0;
            var isWeakValues = (newFlags & WeakValuesFlag) != 0;
            var isWeakKeys = (newFlags & WeakKeysFlag) != 0;
            _weakFlags = newFlags;
            if (newFlags != 0)
            {
                _cachedIndexMeta = LuaValue.Nil;
                _cachedNewIndexMeta = LuaValue.Nil;
            }

            if (wasWeakValues != isWeakValues)
            {
                for (var i = 0; i < _array.Length; i++)
                {
                    if (_array[i].IsNil) { continue; }
                    _array[i] = isWeakValues ? WrapValue(_array[i]) : UnwrapValue(_array[i]);
                }
            }

            if (_entries is not null && _entryCount > 0 && (wasWeakValues != isWeakValues || isWeakKeys))
            {
                var oldEntries = _entries;
                _entries = new HashEntry[oldEntries.Length];
                _entryCount = 0;
                _deadHashCount = 0;
                _lastNextIndex = -1;

                for (var i = 0; i < oldEntries.Length; i++)
                {
                    ref var old = ref oldEntries[i];
                    if (old.HashCode == 0 || old.Value.IsNil) { continue; }
                    var val = UnwrapValue(old.Value);
                    if (val.IsNil) { continue; }
                    var finalVal = isWeakValues ? WrapValue(val) : val;
                    if (isWeakKeys && IsWeakCollectible(old.Key))
                    {
                        _weakKeyHash ??= new Dictionary<WeakRefBox, LuaValue>();
                        _weakKeyHash[new WeakRefBox(old.Key.AsObject!)] = finalVal;
                    }
                    else
                    {
                        InsertNewHashEntry(old.Key, old.HashCode, finalVal);
                    }
                }
            }

            if (newFlags == 0)
            {
                _cachedIndexMeta = RawGet(new LuaValue("__index"));
                _cachedNewIndexMeta = RawGet(new LuaValue("__newindex"));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryGetArrayIndex(LuaValue key, out int index)
        {
            if (key.IsInteger)
            {
                var i = key.AsInteger;
                if (i >= 1 && i <= int.MaxValue)
                {
                    index = (int)(i - 1);
                    return true;
                }
            }
            else if (key.IsNumber)
            {
                var d = key.AsNumber;
                if (d >= 1.0 && d <= int.MaxValue && Math.Truncate(d) == d)
                {
                    index = (int)d - 1;
                    return true;
                }
            }

            index = -1;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static LuaValue NormalizeHashKey(LuaValue key)
        {
            if (key.IsNumber)
            {
                var d = key.AsNumber;
                if (d >= -9223372036854775808.0 && d < 9223372036854775808.0 && Math.Truncate(d) == d)
                {
                    return new LuaValue((long)d);
                }
            }

            return key;
        }

        void GrowArray(int required)
        {
            if (required > MaxArrayCapacity)
            {
                throw new InvalidOperationException("Table array capacity limit exceeded.");
            }

            long newSizeLong = _array.Length == 0 ? 4L : (long)_array.Length * 2L;
            while (newSizeLong < required) { newSizeLong *= 2L; }
            if (newSizeLong > MaxArrayCapacity) { newSizeLong = MaxArrayCapacity; }
            var newSize = (int)newSizeLong;

            var oldSize = _array.Length;
            Array.Resize(ref _array, newSize);

            var entries = _entries;
            if (entries is not null && _entryCount > _deadHashCount)
            {
                var mask = entries.Length - 1;
                for (var i = oldSize; i < newSize; i++)
                {
                    var keyInt = (long)(i + 1);
                    var keyVal = new LuaValue(keyInt);
                    var hash = NonZeroHash(keyVal.GetHashCode());
                    var slot = hash & mask;
                    while (true)
                    {
                        ref var e = ref entries[slot];
                        var eh = e.HashCode;
                        if (eh == 0) { break; }
                        if (eh == hash && e.Key.IsInteger && e.Key.AsInteger == keyInt)
                        {
                            if (!e.Value.IsNil)
                            {
                                _array[i] = e.Value;
                                e.Value = LuaValue.Nil;
                                _deadHashCount++;
                            }
                            break;
                        }
                        slot = (slot + 1) & mask;
                    }
                }
            }
        }
    }
}
