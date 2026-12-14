-- Novilune CLI (Linux OS 境界) 動作確認用テストスクリプト
local Greeter <const> = require("greeter")

local target, year = ...
target = target or "Novilune"
year = tonumber(year) or 2026

print("=== Novilune CLI Smoke Test ===")
print("Version:", _VERSION)

local g = Greeter.new("Hello")
print("Object :", g)
print("Message:", g:greet(target, "Lua5.5", "Linux", tostring(year)))

-- table.sort カスタム比較 & string.gsub 関数置換 & math
local scores = { 42, 99, 15, 73, 88 }
table.sort(scores, function(a, b) return a > b end)
print("Top3   :", scores[1], scores[2], scores[3])

local formatted = string.gsub("hp=120 mp=45", "(%a+)=(%d+)", function(k, v)
    return string.format("%s[%03d]", k:upper(), tonumber(v))
end)
print("GSub   :", formatted)
print("Sqrt   :", string.format("sqrt(2)=%.6f", math.sqrt(2)))

-- pcall 保護呼び出し確認
local ok, err = pcall(function() error("expected test error") end)
print("PCall  :", ok, err)

return "OK", scores[1]
