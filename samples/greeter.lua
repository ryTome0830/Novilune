-- Linux ファイルモジュールローダ経由で require("greeter") されるテスト用モジュール
local Greeter = {}
Greeter.__index = Greeter

function Greeter.new(prefix)
    return setmetatable({ prefix = prefix }, Greeter)
end

function Greeter:__tostring()
    return string.format("Greeter<%s>", self.prefix)
end

function Greeter:greet(name, ...tags)
    local tagStr = ""
    if tags.n > 0 then
        tagStr = " [" .. table.concat(tags, ", ") .. "]"
    end
    return string.format("%s, %s!%s", self.prefix, name:upper(), tagStr)
end

return Greeter
