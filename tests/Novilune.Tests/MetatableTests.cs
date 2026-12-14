using System;
using System.Collections.Generic;
using Novilune;
using Novilune.Compiler;
using Xunit;

namespace Novilune.Tests
{
    public sealed class MetatableTests
    {
        static (VmResult Result, NoviluneVM Vm) RunLua(string source, Action<string>? outputHandler = null)
        {
            var proto = LuaCompiler.Compile(source, "metatable_test.lua");
            NoviluneVM vm = new(outputHandler: outputHandler);
            NoviluneStdLib.Register(vm);
            var res = vm.Execute(proto);
            return (res, vm);
        }

        [Fact]
        public void IndexTableChainAndFunctionSupportOopInheritance()
        {
            const string src = @"
                local Animal = {}
                Animal.__index = Animal
                function Animal:speak()
                    return self.name .. ':' .. self.sound
                end

                local Dog = setmetatable({ sound = 'woof' }, Animal)
                Dog.__index = Dog
                function Dog.new(name)
                    return setmetatable({ name = name }, Dog)
                end

                local d = Dog.new('Pochi')

                -- 関数 __index（動的デフォルト値）
                local defaults = setmetatable({ a = 10 }, {
                    __index = function(t, k)
                        return 'default_' .. tostring(k)
                    end
                })

                return d:speak(), defaults.a, defaults.missing
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("Pochi:woof", vm.GetResult(0).AsObject);
            Assert.Equal(10L, vm.GetResult(1).AsInteger);
            Assert.Equal("default_missing", vm.GetResult(2).AsObject);
        }

        [Fact]
        public void NewIndexSupportsFunctionForwardTableAndExistingKeyBypass()
        {
            const string src = @"
                local backing = {}
                local log = {}
                local proxy = setmetatable({ existing = 1 }, {
                    __index = backing,
                    __newindex = function(t, k, v)
                        log[#log + 1] = k
                        backing[k] = v
                    end
                })

                -- 既存キーの更新は __newindex を呼ばない
                proxy.existing = 99
                -- 新規キーは __newindex 経由で backing へ
                proxy.hp = 100
                proxy.mp = 50

                -- テーブル連鎖 __newindex
                local sink = {}
                local forwarder = setmetatable({}, { __newindex = sink })
                forwarder.x = 42

                return proxy.existing, proxy.hp, proxy.mp, #log, log[1], log[2], sink.x
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(99L, vm.GetResult(0).AsInteger);
            Assert.Equal(100L, vm.GetResult(1).AsInteger);
            Assert.Equal(50L, vm.GetResult(2).AsInteger);
            Assert.Equal(2L, vm.GetResult(3).AsInteger);
            Assert.Equal("hp", vm.GetResult(4).AsObject);
            Assert.Equal("mp", vm.GetResult(5).AsObject);
            Assert.Equal(42L, vm.GetResult(6).AsInteger);
        }

        [Fact]
        public void CallMetamethodWorksForDirectChainedAndTailCalls()
        {
            const string src = @"
                local Adder = setmetatable({ bias = 10 }, {
                    __call = function(self, x, y)
                        return self.bias + x + y
                    end
                })

                -- 連鎖 __call（テーブルの __call がさらに呼び出し可能テーブル）
                local Inner = setmetatable({ tag = 'inner' }, {
                    __call = function(self, caller, x)
                        return self.tag .. ':' .. caller.id .. ':' .. x
                    end
                })
                local Wrapper = setmetatable({ id = 'wrap' }, { __call = Inner })

                -- 末尾呼び出し + __call
                local function invokeTail(fn, a, b)
                    return fn(a, b)
                end

                return Adder(3, 4), Wrapper(5), invokeTail(Adder, 20, 30)
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(17L, vm.GetResult(0).AsInteger);
            Assert.Equal("inner:wrap:5", vm.GetResult(1).AsObject);
            Assert.Equal(60L, vm.GetResult(2).AsInteger);
        }

        [Fact]
        public void ArithmeticUnaryConcatLenAndComparisonMetamethodsWork()
        {
            const string src = @"
                local Vec2 = {}
                Vec2.__index = Vec2
                local function vec(x, y)
                    return setmetatable({ x = x, y = y }, Vec2)
                end

                Vec2.__add = function(a, b) return vec(a.x + b.x, a.y + b.y) end
                Vec2.__sub = function(a, b) return vec(a.x - b.x, a.y - b.y) end
                Vec2.__mul = function(a, k) return vec(a.x * k, a.y * k) end
                Vec2.__div = function(a, k) return vec(a.x / k, a.y / k) end
                Vec2.__idiv = function(a, k) return vec(a.x // k, a.y // k) end
                Vec2.__mod = function(a, k) return vec(a.x % k, a.y % k) end
                Vec2.__pow = function(a, k) return vec(a.x ^ k, a.y ^ k) end
                Vec2.__unm = function(a) return vec(-a.x, -a.y) end
                Vec2.__len = function(a) return a.x * a.x + a.y * a.y end
                Vec2.__tostring = function(a) return '(' .. a.x .. ',' .. a.y .. ')' end
                Vec2.__concat = function(a, b) return tostring(a) .. tostring(b) end
                Vec2.__eq = function(a, b) return a.x == b.x and a.y == b.y end
                -- __le を省略して __lt からのフォールバック (not (b < a)) も検証
                Vec2.__lt = function(a, b) return #a < #b end

                local v1 = vec(3, 4)
                local v2 = vec(1, 2)
                local sum = v1 + v2
                local diff = v1 - v2
                local scaled = v1 * 2
                local divd = vec(6, 8) / 2
                local idivd = vec(7, 9) // 2
                local modd = vec(7, 9) % 4
                local powd = vec(2, 3) ^ 2
                local neg = -v2
                local cat = 'V=' .. v1 .. '!'

                return sum.x, sum.y, diff.x, diff.y, scaled.x, divd.y, idivd.x, modd.x, powd.y,
                       neg.x, #v1, cat,
                       v1 == vec(3, 4), v1 ~= v2, v2 < v1, v2 <= v1, v1 <= vec(3, 4), v1 <= v2
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(4L, vm.GetResult(0).AsInteger);
            Assert.Equal(6L, vm.GetResult(1).AsInteger);
            Assert.Equal(2L, vm.GetResult(2).AsInteger);
            Assert.Equal(2L, vm.GetResult(3).AsInteger);
            Assert.Equal(6L, vm.GetResult(4).AsInteger);
            Assert.Equal(4.0, vm.GetResult(5).AsNumber, 6);
            Assert.Equal(3L, vm.GetResult(6).AsInteger);
            Assert.Equal(3L, vm.GetResult(7).AsInteger);
            Assert.Equal(9.0, vm.GetResult(8).AsNumber, 6);
            Assert.Equal(-1L, vm.GetResult(9).AsInteger);
            Assert.Equal(25L, vm.GetResult(10).AsInteger);
            Assert.Equal("V=(3,4)!", vm.GetResult(11).AsObject);
            Assert.True(vm.GetResult(12).AsBoolean);
            Assert.True(vm.GetResult(13).AsBoolean);
            Assert.True(vm.GetResult(14).AsBoolean);
            Assert.True(vm.GetResult(15).AsBoolean);
            Assert.True(vm.GetResult(16).AsBoolean);
            Assert.False(vm.GetResult(17).AsBoolean);
        }

        [Fact]
        public void BitwiseMetamethodsWork()
        {
            const string src = @"
                local Box = {}
                local function box(v) return setmetatable({ v = v }, Box) end
                Box.__band = function(a, b) return a.v & b.v end
                Box.__bor  = function(a, b) return a.v | b.v end
                Box.__bxor = function(a, b) return a.v ~ b.v end
                Box.__bnot = function(a)    return ~a.v end
                Box.__shl  = function(a, n) return a.v << n end
                Box.__shr  = function(a, n) return a.v >> n end

                local a = box(0xF0)
                local b = box(0x3C)
                return a & b, a | b, a ~ b, ~box(0), a << 2, a >> 4
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal(0x30L, vm.GetResult(0).AsInteger);
            Assert.Equal(0xFCL, vm.GetResult(1).AsInteger);
            Assert.Equal(0xCCL, vm.GetResult(2).AsInteger);
            Assert.Equal(-1L, vm.GetResult(3).AsInteger);
            Assert.Equal(0x3C0L, vm.GetResult(4).AsInteger);
            Assert.Equal(0x0FL, vm.GetResult(5).AsInteger);
        }

        [Fact]
        public void ToStringPrintPairsAndProtectedMetatableWork()
        {
            List<string> printed = new();
            const string src = @"
                local obj = setmetatable({ items = { 10, 20, 30 } }, {
                    __tostring = function(self) return 'CustomObj(' .. #self.items .. ')' end,
                    __pairs = function(self)
                        local i = 0
                        return function(s)
                            i = i + 1
                            if i <= #s.items then return i, s.items[i] end
                        end, self, nil
                    end,
                    __metatable = 'protected!'
                })

                print(obj)
                local sum = 0
                for k, v in pairs(obj) do
                    sum = sum + k * v
                end
                return tostring(obj), sum, getmetatable(obj)
            ";

            var (res, vm) = RunLua(src, line => printed.Add(line));
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("CustomObj(3)", vm.GetResult(0).AsObject);
            Assert.Equal(140L, vm.GetResult(1).AsInteger);
            Assert.Equal("protected!", vm.GetResult(2).AsObject);
            Assert.Equal(new[] { "CustomObj(3)" }, printed);

            // __metatable 保護されたテーブルの setmetatable はエラーになる
            var (errRes, _) = RunLua(@"
                local t = setmetatable({}, { __metatable = false })
                setmetatable(t, {})
            ");
            Assert.False(errRes.IsSuccess);
            Assert.Contains("protected metatable", errRes.ErrorMessage);
        }

        [Fact]
        public void StringMetatableEnablesMethodCallSyntaxOnStrings()
        {
            const string src = @"
                local s = 'hello world'
                local a = s:upper()
                local b = ('  foo=42  '):match('(%a+)=(%d+)')
                local c = ('HP:%03d'):format(7)
                local d = s:sub(1, 5):reverse()
                local mtOk = getmetatable('abc').__index == string
                return a, b, c, d, mtOk
            ";

            var (res, vm) = RunLua(src);
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.Equal("HELLO WORLD", vm.GetResult(0).AsObject);
            Assert.Equal("foo", vm.GetResult(1).AsObject);
            Assert.Equal("HP:007", vm.GetResult(2).AsObject);
            Assert.Equal("olleh", vm.GetResult(3).AsObject);
            Assert.True(vm.GetResult(4).AsBoolean);
        }

        [Fact]
        public void CyclicMetatableChainsFaultCleanly()
        {
            var (r1, _) = RunLua(@"
                local t = {}
                setmetatable(t, { __index = t })
                return t.x
            ");
            Assert.False(r1.IsSuccess);
            Assert.Contains("chain too long", r1.ErrorMessage);

            var (r2, _) = RunLua(@"
                local t = {}
                setmetatable(t, { __newindex = t })
                t.x = 1
            ");
            Assert.False(r2.IsSuccess);
            Assert.Contains("chain too long", r2.ErrorMessage);

            var (r3, _) = RunLua(@"
                local t = {}
                setmetatable(t, { __call = t })
                return t()
            ");
            Assert.False(r3.IsSuccess);
            Assert.Contains("chain too long", r3.ErrorMessage);
        }
    }
}
