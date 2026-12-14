--- @class Vector2
--- @field x number
--- @field y number
--- @operator add(Vector2):Vector2
--- @operator sub(Vector2):Vector2
--- @operator mul(number):Vector2
--- @operator div(number):Vector2
--- @overload fun(x: number, y: number): Vector2
local Vector2 = {}
Vector2.__index = Vector2
Vector2.__name = "Vector2"

setmetatable(Vector2 --[[@as Vector2]], {
    __call = function (cls, x, y)
        local instance = setmetatable({}, cls)
        instance:Init(x, y)
        return instance
    end
})



-- ====================
-- ファクトリ
-- ====================

--- @return Vector2
function Vector2.Zero()
    return Vector2(0, 0)
end

--- @return Vector2
function Vector2.One()
    return Vector2(1, 1)
end


-- ====================
-- コンストラクタ
-- ====================

--- @param x number
--- @param y number
function Vector2:Init(x, y)
    self.x = x or 0
    self.y = y or 0
end

-- ====================
-- ユーティリティ メソッド
-- ====================

-- ===== Static =====

--- 2点間のユークリッド距離を求める
--- @param v1 Vector2
--- @param v2 Vector2
--- @return number
function Vector2.Distance(v1, v2)
    local dx = v1.x - v2.x
    local dy = v1.y - v2.y
    return math.sqrt(dx * dx + dy * dy)
end

--- 2つのベクトルの内積を求める
--- @param v1 Vector2
--- @param v2 Vector2
--- @return number
function Vector2.Dot(v1, v2)
    return v1.x * v2.x + v1.y * v2.y
end

--- 2つのベクトルの間を線形補間
--- @param v1 Vector2
--- @param v2 Vector2
--- @param t number
--- @return Vector2
function Vector2.Lerp(v1, v2, t)
    if t < 0 then t = 0 end
    if t > 1 then t = 1 end
    local x = v1.x + (v2.x - v1.x) * t
    local y = v1.y + (v2.y - v1.y) * t
    return Vector2(x, y)
end

--- 2つのベクトルの各成分を掛け合わせる
--- @param v1 Vector2
--- @param v2 Vector2
--- @return Vector2
function Vector2.Scale(v1, v2)
    return Vector2(v1.x * v2.x, v1.y * v2.y)
end

--- 2つのベクトルの各成分の最大値を新しいベクトルとして返す
--- @param v1 Vector2
--- @param v2 Vector2
--- @return Vector2
function Vector2.Max(v1, v2)
    return Vector2(math.max(v1.x, v2.x), math.max(v1.y, v2.y))
end

--- 2つのベクトルの各成分の最小値を新しいベクトルとして返す
--- @param v1 Vector2
--- @param v2 Vector2
--- @return Vector2
function Vector2.Min(v1, v2)
    return Vector2(math.min(v1.x, v2.x), math.min(v1.y, v2.y))
end

--- 2つのベクトルのなす角を求める（ラジアン）
--- @param v1 Vector2
--- @param v2 Vector2
--- @return number
function Vector2.Angle(v1, v2)
    return math.acos(Vector2.Dot(v1, v2) / (v1:Length() * v2:Length()))
end

--- ベクトルを正規化する
--- @param v1 Vector2
--- @return Vector2
function Vector2.Normalize(v1)
    return Vector2(v1.x / v1:Length(), v1.y / v1:Length())
end

--- ベクトルの長さを求める
--- @param v1 Vector2
--- @return number
function Vector2.Length(v1)
    return math.sqrt(v1.x * v1.x + v1.y * v1.y)
end


-- ====================
-- メタメソッド
-- ====================

--- @param self Vector2
--- @return Vector2
function Vector2:__add(v2)
    return Vector2(self.x + v2.x, self.y + v2.y)
end

--- @param v2 Vector2
--- @return Vector2
function Vector2:__sub(v2)
    return Vector2(self.x - v2.x, self.y - v2.y)
end

--- @param multiplier number
--- @return Vector2
function Vector2:__mul(multiplier)
    return Vector2(self.x * multiplier, self.y * multiplier)
end

--- @param divisor number
--- @return Vector2
function Vector2:__div(divisor)
    if divisor == 0 then
        error("Division by zero")
    end
    return Vector2(self.x / divisor, self.y / divisor)
end

--- @param v2 Vector2
--- @return boolean
function Vector2:__eq(v2)
    return self.x == v2.x and self.y == v2.y
end

--- @return string
function Vector2:__tostring()
    return string.format("Vector2(%.5f, %.5f)", self.x, self.y)
end


return Vector2